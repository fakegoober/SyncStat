using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using SyncStat.Bindings;
using ClientFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace SyncStat;

/// <summary>Totals over visible, unpaused pairs whose data has been applied.</summary>
public sealed record SourceTotals(int Visible, int Applied, int Paused, long VramBytes, long EffectiveVramBytes, long Tris);

/// <summary>Synced characters counted once, even when paired in both plugins.</summary>
public sealed record CombinedTotals(int Characters, int InBoth, long VramBytes, long Tris);

/// <summary>
/// Runs on Framework.Update. Every IntervalSeconds it reads both sync plugins (read-only)
/// and the driver's video-memory numbers, then queues one "tick" record plus "pair" records
/// for pairs whose numbers changed. Player identities are written only as HMAC keys;
/// names stay in memory for the window.
/// </summary>
public sealed class Sampler : IDisposable
{
    public const string ProbeVersion = "0.5.0";

    public readonly SyncSource[] Sources = [new PlayerSyncSource(), new LightlessSource()];

    public IReadOnlyDictionary<string, IReadOnlyList<PairReading>> LastReadings => lastReadings;
    public IReadOnlyDictionary<string, SourceTotals> LastTotals => lastTotals;
    public CombinedTotals? LastCombined { get; private set; }
    public GpuMemory.Reading? LastGpu { get; private set; }
    public string? GpuError => gpu.Error;
    public double LastFocus { get; private set; } = 1;
    public string LastZone { get; private set; } = "";
    public DateTime LastSampleUtc { get; private set; }
    public int LastPlayersInTable { get; private set; }
    public string? SkipReason { get; private set; }

    private readonly Configuration config;
    private readonly SampleWriter writer;
    private readonly GpuMemory gpu;
    private readonly HMACSHA256 hmac;
    private readonly List<double> frameMs = new(4096);
    private readonly Dictionary<(string, string), (bool, bool, long, long, long, long)> lastWritten = new();
    private readonly Dictionary<string, string> lastStatus = new();
    private readonly Dictionary<uint, string> zoneNames = new();
    private Dictionary<string, IReadOnlyList<PairReading>> lastReadings = new();
    private Dictionary<string, SourceTotals> lastTotals = new();
    private DateTime nextSample = DateTime.MinValue;
    private int framesInactive;

    public Sampler(Configuration config, SampleWriter writer)
    {
        this.config = config;
        this.writer = writer;
        gpu = new GpuMemory(Plugin.PluginInterface.UiBuilder.DeviceHandle);
        if (gpu.Error != null) Plugin.Log.Warning($"GPU memory query unavailable: {gpu.Error}");
        hmac = new HMACSHA256(Convert.FromBase64String(config.Salt));
        Plugin.Framework.Update += OnUpdate;
        writer.Write(new
        {
            t = "session",
            ts = DateTime.UtcNow,
            probe = ProbeVersion,
            interval = config.IntervalSeconds,
            gpu = gpu.Error ?? "ok",
            sources = Sources.Select(s => new { src = s.Key, tested = s.TestedVersion }),
        });
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        foreach (var s in Sources) s.Unbind("SyncStat was unloaded.");
        gpu.Dispose();
        hmac.Dispose();
    }

    public void SampleNow() => nextSample = DateTime.MinValue;

    private unsafe void OnUpdate(IFramework framework)
    {
        if (frameMs.Count < 100_000)
        {
            frameMs.Add(framework.UpdateDelta.TotalMilliseconds);
            var fw = ClientFramework.Instance();
            if (fw != null && fw->WindowInactive) framesInactive++;
        }

        var now = DateTime.UtcNow;
        if (now < nextSample) return;
        nextSample = now.AddSeconds(Math.Clamp(config.IntervalSeconds, 1, 300));

        string? skip = null;
        if (!config.Enabled) skip = "Recording is off. Turn it on in Settings.";
        else if (!Plugin.ClientState.IsLoggedIn) skip = "Recording paused while you are not logged in.";
        else if (config.SkipInDuty && Plugin.Condition[ConditionFlag.BoundByDuty]) skip = "Recording paused while you are in a duty.";
        SkipReason = skip;
        if (skip != null)
        {
            ResetFrames();
            return;
        }

        Sample(now);
    }

    private void ResetFrames()
    {
        frameMs.Clear();
        framesInactive = 0;
    }

    private void Sample(DateTime now)
    {
        var readings = new Dictionary<string, IReadOnlyList<PairReading>>();
        var totals = new Dictionary<string, SourceTotals>();
        var srcOut = new Dictionary<string, object>();
        // Per character address: the largest VRAM / tris either plugin reports, and how many plugins hold it.
        var byChar = new Dictionary<long, (long Vram, long Tris, int Plugins)>();

        foreach (var src in Sources)
        {
            var list = src.Read();
            if (!lastStatus.TryGetValue(src.Key, out var prev) || prev != src.Status)
            {
                lastStatus[src.Key] = src.Status;
                writer.Write(new { t = "status", ts = now, src = src.Key, ver = src.LoadedVersion, bound = src.Bound, status = src.Status });
            }
            if (list == null) continue;

            // Keep only pairs that are on screen or carry measured numbers.
            var relevant = list.Where(p => p.Visible || p.VramBytes >= 0 || p.Tris >= 0).ToList();
            readings[src.Key] = relevant.Where(p => p.Visible).ToList();

            var applied = relevant.Where(p => p.Visible && !p.Paused && p.VramBytes >= 0).ToList();
            var tot = new SourceTotals(
                Visible: relevant.Count(p => p.Visible),
                Applied: applied.Count,
                Paused: relevant.Count(p => p.Visible && p.Paused),
                VramBytes: applied.Sum(p => p.VramBytes),
                EffectiveVramBytes: applied.Sum(p => Math.Max(0, p.EffectiveVramBytes)),
                Tris: applied.Sum(p => Math.Max(0, p.Tris)));
            totals[src.Key] = tot;
            srcOut[src.Key] = new
            {
                vis = tot.Visible, applied = tot.Applied, paused = tot.Paused,
                vram = tot.VramBytes, vramEff = tot.EffectiveVramBytes, tris = tot.Tris,
            };

            foreach (var p in applied)
            {
                if (p.Address == 0) continue;
                byChar.TryGetValue(p.Address, out var c);
                byChar[p.Address] = (Math.Max(c.Vram, p.VramBytes), Math.Max(c.Tris, Math.Max(0, p.Tris)), c.Plugins + 1);
            }

            foreach (var p in relevant)
            {
                var pk = Key(p.Uid);
                var sig = (p.Visible, p.Paused, p.VramBytes, p.EffectiveVramBytes, p.Tris, p.TrisBeforeDecimation);
                if (lastWritten.TryGetValue((src.Key, pk), out var old) && old == sig) continue;
                lastWritten[(src.Key, pk)] = sig;
                writer.Write(new
                {
                    t = "pair", ts = now, src = src.Key, pk,
                    vis = p.Visible, paused = p.Paused, direct = p.Direct,
                    vram = p.VramBytes, vramEff = p.EffectiveVramBytes,
                    tris = p.Tris, trisPre = p.TrisBeforeDecimation, bytes = p.DataBytes,
                });
            }
        }

        var combined = new CombinedTotals(
            Characters: byChar.Count,
            InBoth: byChar.Values.Count(c => c.Plugins > 1),
            VramBytes: byChar.Values.Sum(c => c.Vram),
            Tris: byChar.Values.Sum(c => c.Tris));

        var players = 0;
        foreach (var o in Plugin.ObjectTable)
        {
            if (o is IPlayerCharacter && o.ObjectIndex != 0) players++;
        }

        double avg = 0, p95 = 0, max = 0;
        var frames = frameMs.Count;
        var focus = frames > 0 ? 1.0 - (double)framesInactive / frames : 1.0;
        if (frames > 0)
        {
            frameMs.Sort();
            avg = frameMs.Average();
            p95 = frameMs[(int)Math.Min(frames - 1, Math.Floor(frames * 0.95))];
            max = frameMs[^1];
        }
        ResetFrames();

        var g = gpu.Read();
        var terr = Plugin.ClientState.TerritoryType;
        var zone = ZoneName(terr);

        writer.Write(new
        {
            t = "tick", ts = now,
            terr, zone,
            combat = Plugin.Condition[ConditionFlag.InCombat],
            players,
            focus = Math.Round(focus, 3),
            ft = new { n = frames, avg = Math.Round(avg, 2), p95 = Math.Round(p95, 2), max = Math.Round(max, 2) },
            gpu = g == null ? null : new { used = g.LocalUsed, budget = g.LocalBudget, nonLocal = g.NonLocalUsed },
            all = new { chars = combined.Characters, both = combined.InBoth, vram = combined.VramBytes, tris = combined.Tris },
            src = srcOut,
        });

        lastReadings = readings;
        lastTotals = totals;
        LastCombined = combined;
        LastGpu = g;
        LastFocus = focus;
        LastZone = zone;
        LastPlayersInTable = players;
        LastSampleUtc = now;
    }

    private string ZoneName(uint terr)
    {
        if (zoneNames.TryGetValue(terr, out var name)) return name;
        try
        {
            name = AreaName(terr);
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug($"zone name lookup failed for {terr}: {ex.Message}");
            name = "";
        }
        zoneNames[terr] = name;
        return name;
    }

    /// <summary>
    /// A territory's name: its place, or else its region or its duty, for areas that have no
    /// place name of their own. Empty if there is none. Any thread.
    /// </summary>
    public static string AreaName(uint terr)
    {
        if (Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(terr) is not { } row) return "";
        foreach (var name in new[]
                 {
                     row.PlaceName.ValueNullable?.Name.ExtractText(),
                     row.PlaceNameZone.ValueNullable?.Name.ExtractText(),
                     row.ContentFinderCondition.ValueNullable?.Name.ExtractText(),
                 })
            if (!string.IsNullOrWhiteSpace(name)) return name;
        return "";
    }

    public string Key(string uid)
    {
        var h = hmac.ComputeHash(Encoding.UTF8.GetBytes(uid));
        return Convert.ToHexString(h, 0, 8).ToLowerInvariant();
    }
}
