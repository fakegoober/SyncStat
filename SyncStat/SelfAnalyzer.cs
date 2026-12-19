using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Lumina.Data.Files;
using Newtonsoft.Json.Linq;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using CSObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace SyncStat;

/// <summary>One file loaded on your character.</summary>
public sealed class SelfFile
{
    public required string ActualPath { get; init; }
    public required string GamePath { get; init; }
    public required string Ext { get; init; }           // tex / mdl / mtrl / ...
    public required bool Modded { get; init; }          // replaced by a mod (what sync plugins send and count)
    public required string Mod { get; init; }           // mod display name, "vanilla", or "outside mod folder"
    public long VramBytes { get; set; } = -1;           // tex: data size (≈ GPU memory)
    public string Format { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public long SaveAsBc7 { get; set; }                 // bytes saved if this uncompressed 32-bit texture were BC7
    public long TrisAll { get; set; } = -1;             // mdl: every triangle in LoD0 (PlayerSync's count)
    public long TrisDrawn { get; set; } = -1;           // mdl: triangles of parts actually shown (Lightless's count)
    public string? Error { get; set; }
}

/// <summary>One top-level node of Penumbra's resource tree: an equipment slot, the body, hair, a weapon…</summary>
public sealed class SelfSlot
{
    public required string Owner { get; init; }         // "You", or the minion/mount/pet name
    public required string Name { get; init; }
    public required List<SelfFile> Files { get; init; }
    public long Vram => Files.Where(f => f.Modded && f.VramBytes > 0).Sum(f => f.VramBytes);
    public long TrisAll => Files.Where(f => f.Modded && f.TrisAll > 0).Sum(f => f.TrisAll);
    public long TrisDrawn => Files.Where(f => f.Modded && f.TrisDrawn > 0).Sum(f => f.TrisDrawn);
    public long VanillaTris => Files.Where(f => !f.Modded && f.TrisAll > 0).Sum(f => f.TrisAll);
    public IEnumerable<string> Mods => Files.Where(f => f.Modded).Select(f => f.Mod).Distinct();
}

public sealed record SelfModTotal(string Mod, long Vram, long TrisAll, long TrisDrawn, int Textures, int Models, long SaveAsBc7);

public sealed class SelfReport
{
    public required DateTime At { get; init; }
    public required List<SelfSlot> Slots { get; init; }
    public required List<SelfFile> Files { get; init; }  // unique by actual path
    public required List<SelfModTotal> Mods { get; init; }
    public long Vram => Files.Where(f => f.Modded && f.VramBytes > 0).Sum(f => f.VramBytes);
    public long TrisAll => Files.Where(f => f.Modded && f.TrisAll > 0).Sum(f => f.TrisAll);
    public long TrisDrawn => Files.Where(f => f.Modded && f.TrisDrawn > 0).Sum(f => f.TrisDrawn);
    public long VanillaTris => Files.Where(f => !f.Modded && f.TrisAll > 0).Sum(f => f.TrisAll);
    public long SaveAsBc7 => Files.Sum(f => f.SaveAsBc7);
    public int Errors => Files.Count(f => f.Error != null);
    public required Thresholds PlayerSync { get; init; }
    public required Thresholds Lightless { get; init; }
}

/// <summary>Your own warn / auto-pause caps from a sync plugin's playerperformance.json (-1 = unknown).</summary>
public sealed record Thresholds(bool Found, int WarnMiB, int WarnKTris, int PauseMiB, int PauseKTris, bool AutoPause)
{
    public static Thresholds Load(string pluginConfigFolder)
    {
        try
        {
            var dir = Plugin.PluginInterface.ConfigDirectory.Parent!.FullName;
            var path = Path.Combine(dir, pluginConfigFolder, "playerperformance.json");
            if (!File.Exists(path)) return new Thresholds(false, -1, -1, -1, -1, false);
            var j = JObject.Parse(File.ReadAllText(path));
            int I(string k) => j.Value<int?>(k) ?? -1;
            return new Thresholds(true, I("VRAMSizeWarningThresholdMiB"), I("TrisWarningThresholdThousands"),
                I("VRAMSizeAutoPauseThresholdMiB"), I("TrisAutoPauseThresholdThousands"),
                j.Value<bool?>("AutoPausePlayersExceedingThresholds") ?? false);
        }
        catch
        {
            return new Thresholds(false, -1, -1, -1, -1, false);
        }
    }
}

/// <summary>
/// Breaks down your own character: which items and mods cost how much VRAM and how many
/// triangles, counted the way the sync plugins count them (modded files only; PlayerSync
/// counts every triangle in a model, Lightless only the parts that are shown).
/// Gathering runs on the framework thread (Penumbra IPC, live model masks); file parsing on a worker.
/// </summary>
public sealed class SelfAnalyzer
{
    private readonly PenumbraIpc penumbra;
    private readonly Dictionary<string, (long Len, DateTime Mtime, SelfFile Info)> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Len, DateTime Mtime, List<(uint Mask, long Tris)> Parts)> modelCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object cacheLock = new();
    private bool requested;
    private DateTime nextAuto = DateTime.MinValue;

    public SelfReport? Last { get; private set; }
    public string? Error { get; private set; }
    public bool Busy { get; private set; }

    /// <summary>Set by the window while the "Me" tab is visible.</summary>
    public bool AutoRefresh { get; set; }

    public event Action<SelfReport>? Completed;

    public SelfAnalyzer(PenumbraIpc penumbra) => this.penumbra = penumbra;

    public void Request() => requested = true;

    private sealed record Gathered(string Owner, JObject Tree, Dictionary<long, uint> Masks);

    /// <summary>Framework thread.</summary>
    public void Tick(DateTime now)
    {
        if (Busy) return;
        if (!requested && !(AutoRefresh && now >= nextAuto)) return;
        requested = false;
        nextAuto = now + TimeSpan.FromSeconds(15);

        var me = Plugin.ObjectTable[0];
        if (me == null || !Plugin.ClientState.IsLoggedIn)
        {
            Error = "not logged in";
            return;
        }

        // You plus what you own (minion, mount, pet, chocobo).
        var objects = new List<IGameObject> { me };
        foreach (var o in Plugin.ObjectTable)
        {
            if (o.ObjectIndex != 0 && o.OwnerId == me.EntityId && objects.Count < 8) objects.Add(o);
        }

        var trees = penumbra.ResourceTrees(objects.Select(o => o.ObjectIndex).ToArray());
        if (trees == null)
        {
            Error = $"Penumbra resource tree unavailable ({penumbra.LastError ?? "no answer"})";
            return;
        }
        var modDir = penumbra.ModDirectory() ?? "";
        var modList = penumbra.ModList() ?? new Dictionary<string, string>();

        var gathered = new List<Gathered>();
        for (var i = 0; i < objects.Count && i < trees.Length; i++)
        {
            if (trees[i] is not { } tree) continue;
            var masks = new Dictionary<long, uint>();
            ReadMasks(objects[i].Address, masks);
            gathered.Add(new Gathered(i == 0 ? "You" : $"{objects[i].ObjectKind}: {objects[i].Name.TextValue}", tree, masks));
        }

        Busy = true;
        Task.Run(() => Build(gathered, modDir, modList)).ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                Error = t.Exception?.GetBaseException().Message ?? "analysis failed";
            }
            else
            {
                Error = null;
                Last = t.Result;
                Completed?.Invoke(t.Result);
            }
            Busy = false;
        });
    }

    private SelfReport Build(List<Gathered> gathered, string modDir, Dictionary<string, string> modList)
    {
        var files = new Dictionary<string, SelfFile>(StringComparer.OrdinalIgnoreCase);
        var slots = new List<SelfSlot>();
        var normModDir = Norm(modDir).TrimEnd('/');

        foreach (var g in gathered)
        {
            if (Get(g.Tree, "Nodes") is not JArray nodes) continue;
            foreach (var top in nodes.OfType<JObject>())
            {
                var slotFiles = new Dictionary<string, SelfFile>(StringComparer.OrdinalIgnoreCase);
                Walk(top, n =>
                {
                    var actual = StripPrefix(Get(n, "ActualPath")?.ToString() ?? "");
                    var gamePath = Get(n, "GamePath")?.ToString() ?? "";
                    if (actual.Length == 0) return;
                    if (!files.TryGetValue(actual, out var f))
                    {
                        f = Describe(actual, gamePath, normModDir, modList);
                        files[actual] = f;
                    }
                    if (f.Ext == "mdl" && f.TrisAll < 0)
                    {
                        var handle = (long?)Get(n, "ResourceHandle") ?? 0;
                        uint? mask = g.Masks.TryGetValue(handle, out var m) ? m : null;
                        Measure(f, mask);
                    }
                    else if (f.Ext == "tex" && f.VramBytes < 0)
                    {
                        Measure(f, null);
                    }
                    slotFiles[actual] = f;
                });

                var name = Get(top, "Name")?.ToString();
                if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(Get(top, "GamePath")?.ToString() ?? "?");
                slots.Add(new SelfSlot { Owner = g.Owner, Name = name!, Files = slotFiles.Values.ToList() });
            }
        }

        var all = files.Values.ToList();
        var mods = all.Where(f => f.Modded)
            .GroupBy(f => f.Mod)
            .Select(grp => new SelfModTotal(grp.Key,
                grp.Where(f => f.VramBytes > 0).Sum(f => f.VramBytes),
                grp.Where(f => f.TrisAll > 0).Sum(f => f.TrisAll),
                grp.Where(f => f.TrisDrawn > 0).Sum(f => f.TrisDrawn),
                grp.Count(f => f.Ext == "tex"),
                grp.Count(f => f.Ext == "mdl"),
                grp.Sum(f => f.SaveAsBc7)))
            .OrderByDescending(m => m.Vram)
            .ToList();

        return new SelfReport
        {
            At = DateTime.UtcNow,
            Slots = slots.OrderByDescending(s => s.Vram).ThenByDescending(s => s.TrisAll).ToList(),
            Files = all,
            Mods = mods,
            PlayerSync = Thresholds.Load("MareSempiterne"),
            Lightless = Thresholds.Load("LightlessSync"),
        };
    }

    private static SelfFile Describe(string actual, string gamePath, string normModDir, Dictionary<string, string> modList)
    {
        var ext = Path.GetExtension(actual).TrimStart('.').ToLowerInvariant();
        var modded = IsDiskPath(actual);
        string mod;
        if (!modded) mod = "vanilla";
        else
        {
            var n = Norm(actual);
            if (normModDir.Length > 0 && n.StartsWith(normModDir + "/", StringComparison.OrdinalIgnoreCase))
            {
                var folder = n[(normModDir.Length + 1)..].Split('/')[0];
                mod = modList.TryGetValue(folder, out var display) && !string.IsNullOrWhiteSpace(display) ? display : folder;
            }
            else mod = $"outside mod folder ({Path.GetFileName(Path.GetDirectoryName(actual))})";
        }
        return new SelfFile { ActualPath = actual, GamePath = gamePath.Length > 0 ? gamePath : actual, Ext = ext, Modded = modded, Mod = mod };
    }

    private void Measure(SelfFile f, uint? mask)
    {
        try
        {
            if (f.Ext == "tex")
            {
                if (!f.Modded) return; // vanilla textures are shared game data; sync plugins don't count them
                var fi = new FileInfo(f.ActualPath);
                var cached = FromCache(fi);
                if (cached != null)
                {
                    (f.VramBytes, f.Format, f.Width, f.Height, f.SaveAsBc7) = (cached.VramBytes, cached.Format, cached.Width, cached.Height, cached.SaveAsBc7);
                    return;
                }
                ReadTexHeader(f, fi);
                ToCache(fi, f);
            }
            else if (f.Ext == "mdl")
            {
                var parts = ModelParts(f);
                if (parts == null) return;
                f.TrisAll = parts.Sum(p => p.Tris);
                f.TrisDrawn = mask == null ? f.TrisAll : parts.Where(p => (p.Mask & mask.Value) == p.Mask).Sum(p => p.Tris);
            }
        }
        catch (Exception ex)
        {
            f.Error = ex.Message;
        }
    }

    private static void ReadTexHeader(SelfFile f, FileInfo fi)
    {
        Span<byte> h = stackalloc byte[80];
        using (var s = fi.OpenRead())
        {
            if (s.Read(h) < 80) throw new InvalidDataException("tex shorter than its header");
        }
        var format = BitConverter.ToUInt32(h[4..8]);
        f.Width = BitConverter.ToUInt16(h[8..10]);
        f.Height = BitConverter.ToUInt16(h[10..12]);
        f.Format = Enum.GetName(typeof(TexFile.TextureFormat), format) ?? $"0x{format:X}";
        // Loose .tex files store the texture data raw, so data size ≈ what the GPU holds.
        f.VramBytes = Math.Max(0, fi.Length - 80);
        if (f.Format is "B8G8R8A8" or "B8G8R8X8" or "A8R8G8B8")
            f.SaveAsBc7 = f.VramBytes * 3 / 4; // 4 bytes/pixel → 1 byte/pixel
    }

    /// <summary>
    /// LoD0 triangles as (attribute mask, triangles) parts. Summing every part is PlayerSync's
    /// count; summing only parts whose attributes are all enabled on the live model is Lightless's.
    /// </summary>
    private List<(uint Mask, long Tris)>? ModelParts(SelfFile f)
    {
        var key = f.ActualPath;
        long len = 0;
        var mtime = DateTime.MinValue;
        if (f.Modded)
        {
            var fi = new FileInfo(f.ActualPath);
            len = fi.Length;
            mtime = fi.LastWriteTimeUtc;
        }
        lock (cacheLock)
        {
            if (modelCache.TryGetValue(key, out var c) && c.Len == len && c.Mtime == mtime) return c.Parts;
        }

        MdlFile? mdl = f.Modded
            ? Plugin.DataManager.GameData.GetFileFromDisk<MdlFile>(f.ActualPath)
            : Plugin.DataManager.GetFile<MdlFile>(f.ActualPath);
        if (mdl == null)
        {
            f.Error = "model not readable";
            return null;
        }

        var parts = new List<(uint, long)>();
        if (mdl.FileHeader.LodCount > 0 && mdl.Lods.Length > 0)
        {
            var lod = mdl.Lods.FirstOrDefault(l => l.MeshCount > 0);
            for (var mi = (int)lod.MeshIndex; mi < lod.MeshIndex + lod.MeshCount && mi < mdl.Meshes.Length; mi++)
            {
                var mesh = mdl.Meshes[mi];
                long inSubs = 0;
                for (var si = (int)mesh.SubMeshIndex; si < mesh.SubMeshIndex + mesh.SubMeshCount && si < mdl.Submeshes.Length; si++)
                {
                    var sub = mdl.Submeshes[si];
                    parts.Add((sub.AttributeIndexMask, sub.IndexCount / 3));
                    inSubs += sub.IndexCount / 3;
                }
                // Mesh triangles not covered by any submesh are always drawn.
                var rest = mesh.IndexCount / 3 - inSubs;
                if (rest > 0) parts.Add((0u, rest));
            }
        }
        lock (cacheLock)
        {
            modelCache[key] = (len, mtime, parts);
        }
        return parts;
    }

    private SelfFile? FromCache(FileInfo fi)
    {
        lock (cacheLock)
        {
            return cache.TryGetValue(fi.FullName, out var c) && c.Len == fi.Length && c.Mtime == fi.LastWriteTimeUtc ? c.Info : null;
        }
    }

    private void ToCache(FileInfo fi, SelfFile f)
    {
        lock (cacheLock)
        {
            cache[fi.FullName] = (fi.Length, fi.LastWriteTimeUtc, f);
        }
    }

    /// <summary>Live per-model attribute masks: model resource handle address → enabled attribute bits.</summary>
    private static unsafe void ReadMasks(nint address, Dictionary<long, uint> into)
    {
        var go = (CSGameObject*)address;
        if (go == null || go->DrawObject == null) return;
        var root = (CSObject*)go->DrawObject;
        AddModels(root, into);
        var first = root->ChildObject;
        var c = first;
        for (var guard = 0; c != null && guard < 32; guard++)
        {
            AddModels(c, into); // weapons and other attached character bases
            c = c->NextSiblingObject;
            if (c == first) break;
        }
    }

    private static unsafe void AddModels(CSObject* o, Dictionary<long, uint> into)
    {
        if (o->GetObjectType() != ObjectType.CharacterBase) return;
        var cb = (CharacterBase*)o;
        if (cb->Models == null) return;
        for (var i = 0; i < cb->SlotCount; i++)
        {
            var m = cb->Models[i];
            if (m == null || m->ModelResourceHandle == null) continue;
            into[(long)m->ModelResourceHandle] = m->EnabledAttributeIndexMask;
        }
    }

    private static void Walk(JObject node, Action<JObject> visit)
    {
        visit(node);
        if (Get(node, "Children") is JArray kids)
        {
            foreach (var k in kids.OfType<JObject>()) Walk(k, visit);
        }
    }

    private static JToken? Get(JObject o, string name) => o.GetValue(name, StringComparison.OrdinalIgnoreCase);

    private static string Norm(string p) => p.Replace('\\', '/');

    /// <summary>Penumbra may prefix resolved paths with "|collection|".</summary>
    private static string StripPrefix(string p)
    {
        if (p.StartsWith('|'))
        {
            var end = p.IndexOf('|', 1);
            if (end > 0) return p[(end + 1)..];
        }
        return p;
    }

    private static bool IsDiskPath(string p)
        => (p.Length > 2 && p[1] == ':') || p.StartsWith('/') || p.StartsWith(@"\\");
}
