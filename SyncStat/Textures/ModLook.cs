using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace SyncStat.Textures;

/// <param name="Rel">Path below the mod folder, spelled as on disk.</param>
/// <param name="Undone">Put back with undo and not changed since: an automatic run leaves it alone.</param>
internal sealed record ModTexture(string Rel, long Size, long SizeAfter, bool Undone);

/// <summary>What a look at one mod found. Mods without uncompressed textures are not listed.</summary>
internal sealed record ModFinding(string Mod, IReadOnlyList<ModTexture> Textures, int Kept, bool Excluded);

/// <summary>
/// Finds the uncompressed textures of all mods. Penumbra only loads files that an option of a mod
/// names, so the option files say where to look; walking every folder of a large library takes
/// many times longer, above all under Wine. Nothing is written.
/// <para>
/// The look remembers what it read, and reads an option file or a texture header again only when
/// the file's size or time has changed.
/// </para>
/// </summary>
internal sealed class ModLook
{
    private sealed record Options(string Stamp, HashSet<string> Textures, HashSet<string> Interface);
    private readonly record struct Seen(long Size, DateTime Written, TexHeader? Convertible);

    private static readonly EnumerationOptions All = new() { AttributesToSkip = 0 };
    private static readonly JsonReaderOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    private Dictionary<string, Options> options = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Seen> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly byte[] head = new byte[TexHeader.Size];

    /// <summary>Option files that could not be read in the last look.</summary>
    public List<string> Unreadable { get; } = [];

    public List<ModFinding> Run(CompressOptions o, Originals originals, CancellationToken cancel)
    {
        var (optionsNow, filesNow) = (new Dictionary<string, Options>(StringComparer.OrdinalIgnoreCase), new Dictionary<string, Seen>(StringComparer.OrdinalIgnoreCase));
        var found = new List<ModFinding>();
        Unreadable.Clear();
        foreach (var mod in new DirectoryInfo(o.ModsDir).EnumerateDirectories("*", All))
        {
            cancel.ThrowIfCancellationRequested();
            if (mod.Name.StartsWith('.')) continue;
            if (ReadOptions(mod) is not { } listed) continue;
            optionsNow[mod.FullName] = listed;
            if (LookAt(o, originals, mod, listed, filesNow) is { } finding) found.Add(finding);
        }
        // Only what is still there is remembered.
        (options, files) = (optionsNow, filesNow);
        // Most to gain first.
        return found.OrderByDescending(m => m.Textures.Sum(t => t.Size - t.SizeAfter)).ThenBy(m => m.Mod, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private ModFinding? LookAt(CompressOptions o, Originals originals, DirectoryInfo mod, Options listed, Dictionary<string, Seen> filesNow)
    {
        var textures = new List<ModTexture>();
        var kept = 0;
        Dictionary<string, Names>? names = null;
        foreach (var rel in listed.Textures)
        {
            var path = Path.Combine(mod.FullName, rel);
            if (Header(path) is not { } seen) continue;
            filesNow[path] = seen;
            if (seen.Convertible is not { } header || IsInterface(rel) || listed.Interface.Contains(rel)) continue;

            // An option file may spell a path differently from the disk. The backup log must have
            // the disk's spelling: the terminal tool runs on Linux too, where the two differ.
            var name = OnDisk(mod.FullName, rel, names ??= new(StringComparer.Ordinal));
            if (name == null) continue;
            var record = originals.Of(mod.Name).GetValueOrDefault(name);
            if (record is { Action: BackupRecord.Keep } && record.IsAbout(seen.Size, seen.Written) && StillTooLow(o, record))
            {
                kept++;
                continue;
            }
            var undone = record is { Action: BackupRecord.Restore } && record.IsAbout(seen.Size, seen.Written);
            textures.Add(new ModTexture(name, seen.Size, header.SizeAsBc7(o.For(name)), undone));
        }
        if (textures.Count == 0 && kept == 0) return null;
        // Files of the same size and name are likely copies. Side by side, they are encoded once.
        textures.Sort((a, b) => b.Size != a.Size ? b.Size.CompareTo(a.Size)
            : string.CompareOrdinal(Path.GetFileName(a.Rel), Path.GetFileName(b.Rel)) is var n and not 0 ? n : string.CompareOrdinal(a.Rel, b.Rel));
        return new ModFinding(mod.Name, textures, kept, o.Excluded.Contains(mod.Name));
    }

    /// <summary>A texture that was judged before needs no second try while the judgement still holds.</summary>
    private static bool StillTooLow(CompressOptions o, BackupRecord r)
        => r.Encoder == Bc7Encoder.Name && r.Level == o.LevelName && r.MaxSide == o.MaxSide
           && (r.AlphaPsnr > 0 ? Math.Min(r.Psnr, r.AlphaPsnr) : r.Psnr) < o.MinPsnr;

    private Seen? Header(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            if (files.TryGetValue(path, out var before) && before.Size == info.Length && before.Written == info.LastWriteTimeUtc) return before;
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            TexHeader? convertible = null;
            if (RandomAccess.Read(file, head, 0) == head.Length)
            {
                var header = TexHeader.Parse(head);
                // A file too short for its own top level is damaged.
                if (header.Unfit() == null && info.Length >= TexHeader.Size + (long)header.Width * header.Height * 4) convertible = header;
            }
            return new Seen(info.Length, info.LastWriteTimeUtc, convertible);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Icons and HUD textures need exact pixels, and are small.</summary>
    private static bool IsInterface(string path)
        => path.Split('\\', '/').Any(part => part.Equals("ui", StringComparison.OrdinalIgnoreCase));

    /// <summary>The names in a folder, links left out.</summary>
    private sealed class Names
    {
        private readonly HashSet<string> exact = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> any = new(StringComparer.OrdinalIgnoreCase);

        public Names(string folder)
        {
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", All))
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                exact.Add(entry.Name);
                any.TryAdd(entry.Name, entry.Name);
            }
        }

        /// <summary>On Linux two names can differ in case alone; the exact one comes first.</summary>
        public string? Find(string name) => exact.Contains(name) ? name : any.GetValueOrDefault(name);
    }

    private static string? OnDisk(string root, string rel, Dictionary<string, Names> folders)
    {
        var (at, name) = (root, "");
        foreach (var part in rel.Split('\\'))
        {
            if (!folders.TryGetValue(at, out var names))
            {
                try
                {
                    folders[at] = names = new Names(at);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
            }
            if (names.Find(part) is not { } actual) return null;
            name = Path.Combine(name, actual);
            at = Path.Combine(at, actual);
        }
        return name;
    }

    // ------------------------------------------------------------------ option files

    /// <summary>
    /// The textures a mod's options name. Penumbra keeps them in meta.json, older versions in
    /// default_mod.json and group_*.json, always as "Files": { game path: file in the mod folder }.
    /// </summary>
    private Options? ReadOptions(DirectoryInfo mod)
    {
        List<FileInfo> sources;
        try
        {
            sources = mod.EnumerateFiles("*.json", All).Where(f => IsOptionFile(f.Name)).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // removed just now
        }
        var stamp = string.Join('|', sources.Select(f => $"{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
        if (options.TryGetValue(mod.FullName, out var before) && before.Stamp == stamp) return before;

        var (textures, ui) = (new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        foreach (var source in sources)
        {
            try
            {
                using var file = File.OpenHandle(source.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var length = checked((int)RandomAccess.GetLength(file));
                var buffer = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    var read = 0;
                    while (read < length && RandomAccess.Read(file, buffer.AsSpan(read, length - read), read) is var n and > 0) read += n;
                    var json = buffer.AsSpan(0, read);
                    if (json.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) json = json[3..]; // byte order mark
                    Collect(json, textures, ui);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                // Half-written, or not JSON at all. Without a stamp it is read again next time.
                Unreadable.Add($"{mod.Name}/{source.Name}: {ex.Message}");
                stamp = "";
            }
        }
        return new Options(stamp, textures, ui);
    }

    private static bool IsOptionFile(string name)
        => name.Equals("meta.json", StringComparison.OrdinalIgnoreCase) || name.Equals("default_mod.json", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("group_", StringComparison.OrdinalIgnoreCase);

    private static void Collect(ReadOnlySpan<byte> json, HashSet<string> textures, HashSet<string> ui)
    {
        var reader = new Utf8JsonReader(json, Lenient);
        var isFiles = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                isFiles = reader.ValueTextEquals("Files"u8);
                continue;
            }
            if (isFiles && reader.TokenType == JsonTokenType.StartObject)
            {
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var game = reader.GetString()!;
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        reader.Skip();
                        continue;
                    }
                    var file = reader.GetString()!.Replace('/', '\\');
                    if (!file.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) || !Files.IsLocal(file)) continue;
                    textures.Add(file);
                    if (IsInterface(game)) ui.Add(file);
                }
            }
            isFiles = false;
        }
    }
}
