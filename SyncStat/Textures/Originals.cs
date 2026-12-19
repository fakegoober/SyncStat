using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace SyncStat.Textures;

/// <summary>One line of the backup log: what became of a texture. The latest line for a file counts.</summary>
internal sealed record BackupRecord
{
    public const string Compress = "compress"; // replaced by a BC7 version
    public const string Restore = "restore"; // the original was put back
    public const string Abort = "abort"; // a compress whose file could not be replaced after all
    public const string Keep = "keep"; // the original stays, BC7 would cost too much quality

    public DateTimeOffset Time { get; init; }
    public string Mod { get; init; } = "";
    public string Rel { get; init; } = ""; // below the mod folder, spelled as on disk, with backslashes
    public string Action { get; init; } = "";
    public string OrigSha { get; init; } = "";
    public long OrigSize { get; init; }
    public string NewSha { get; init; } = "";
    public long NewSize { get; init; }
    public string Backup { get; init; } = "";
    public string OldFormat { get; init; } = "";
    public string OldSize { get; init; } = "";
    public string NewSizeText { get; init; } = "";
    public double Psnr { get; init; }
    public double AlphaPsnr { get; init; }
    public int MaxSide { get; init; }

    /// <summary>
    /// Keep: the time of the file that was judged. Restore: of the file put back. It tells whether
    /// the file is still that one.
    /// </summary>
    public long OrigTime { get; init; }

    public string Encoder { get; init; } = "";
    public string Level { get; init; } = "";

    /// <summary>File times in the log are nanoseconds since 1970; Windows keeps steps of 100.</summary>
    public static long Nanoseconds(DateTime utc) => (utc.Ticks - DateTime.UnixEpoch.Ticks) * 100;

    public bool IsAbout(long size, DateTime writtenUtc) => OrigTime != 0 && OrigSize == size && OrigTime / 100 == Nanoseconds(writtenUtc) / 100;

    public static BackupRecord? Parse(ReadOnlyMemory<byte> line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            var o = json.RootElement;
            string Text(string name) => o.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
            long Whole(string name) => o.TryGetProperty(name, out var v) ? v.GetInt64() : 0;
            double Number(string name) => o.TryGetProperty(name, out var v) ? v.GetDouble() : 0;
            var record = new BackupRecord
            {
                Time = DateTimeOffset.TryParse(Text("time"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : default,
                Mod = Text("mod"), Rel = Text("rel").Replace('/', '\\'), Action = Text("action"),
                OrigSha = Text("orig_sha256"), OrigSize = Whole("orig_size"), NewSha = Text("new_sha256"), NewSize = Whole("new_size"),
                Backup = Text("backup"), OldFormat = Text("old_format"), OldSize = Text("old_dims"), NewSizeText = Text("new_dims"),
                Psnr = Number("psnr_db"), AlphaPsnr = Number("alpha_psnr_db"), MaxSide = (int)Whole("max_dim"), OrigTime = Whole("orig_mtime_ns"),
                Encoder = Text("encoder"), Level = Text("level"),
            };
            return record.Mod.Length > 0 && record.Rel.Length > 0 ? record : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null; // half a line from a crash, for one
        }
    }

    public void Write(IBufferWriter<byte> output)
    {
        using (var w = new Utf8JsonWriter(output, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("time", Time.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture));
            w.WriteString("mod", Mod);
            w.WriteString("rel", Rel.Replace('\\', '/'));
            w.WriteString("action", Action);
            w.WriteString("orig_sha256", OrigSha);
            w.WriteNumber("orig_size", OrigSize);
            w.WriteString("new_sha256", NewSha);
            w.WriteNumber("new_size", NewSize);
            w.WriteString("backup", Backup);
            w.WriteString("old_format", OldFormat);
            w.WriteString("old_dims", OldSize);
            w.WriteString("new_dims", NewSizeText);
            w.WriteNumber("psnr_db", Psnr);
            if (AlphaPsnr != 0) w.WriteNumber("alpha_psnr_db", AlphaPsnr);
            if (MaxSide != 0) w.WriteNumber("max_dim", MaxSide);
            if (OrigTime != 0) w.WriteNumber("orig_mtime_ns", OrigTime);
            if (Encoder.Length > 0) w.WriteString("encoder", Encoder);
            if (Level.Length > 0) w.WriteString("level", Level);
            w.WriteEndObject();
        }
        output.Write("\n"u8);
    }
}

/// <summary>
/// The backup folder: the originals under mod/file and their log, manifest.jsonl. The
/// penumbra-compress terminal tool reads and writes the same files; its docs/USAGE.md describes them.
/// </summary>
internal sealed class Originals(CompressOptions options)
{
    private static readonly Dictionary<string, BackupRecord> None = new();

    private Dictionary<string, Dictionary<string, BackupRecord>> records = new(StringComparer.OrdinalIgnoreCase);
    private (long, DateTime)? read;
    private readonly object writing = new();

    private string LogPath => Path.Combine(options.BackupDir, "manifest.jsonl");

    public bool IsFor(CompressOptions other) => options.BackupDir == other.BackupDir && options.ModsDir == other.ModsDir;

    /// <summary>The latest record of every file of a mod, by its path below the mod folder.</summary>
    public IReadOnlyDictionary<string, BackupRecord> Of(string mod) => records.GetValueOrDefault(mod) ?? None;

    public IEnumerable<string> Mods => records.Keys;

    /// <summary>Reads the log again if it changed since the last time.</summary>
    public void Refresh()
    {
        var file = new FileInfo(LogPath);
        if (!file.Exists)
        {
            (records, read) = (new(StringComparer.OrdinalIgnoreCase), null);
            return;
        }
        var stamp = (file.Length, file.LastWriteTimeUtc);
        if (read == stamp) return;
        var latest = new Dictionary<string, Dictionary<string, BackupRecord>>(StringComparer.OrdinalIgnoreCase);
        using (var reader = new StreamReader(new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8))
        {
            while (reader.ReadLine() is { } line)
            {
                if (BackupRecord.Parse(Encoding.UTF8.GetBytes(line)) is not { } r) continue;
                if (!latest.TryGetValue(r.Mod, out var mod)) latest[r.Mod] = mod = new(StringComparer.OrdinalIgnoreCase);
                mod[r.Rel] = r;
            }
        }
        (records, read) = (latest, stamp);
    }

    /// <summary>Adds lines to the log and has them on the disk before it returns.</summary>
    public void Append(params IReadOnlyCollection<BackupRecord> added)
    {
        if (added.Count == 0) return;
        lock (writing) AppendNow(added);
    }

    private void AppendNow(IReadOnlyCollection<BackupRecord> added)
    {
        Directory.CreateDirectory(options.BackupDir);
        var lines = new ArrayBufferWriter<byte>();
        using var log = new FileStream(LogPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1);
        // A crash can leave half a line at the end. Close it off, or the first new record would
        // be glued to it and lost with it.
        if (log.Length > 0)
        {
            log.Position = log.Length - 1;
            if (log.ReadByte() != '\n') lines.Write("\n"u8);
        }
        log.Position = log.Length;
        foreach (var record in added) record.Write(lines);
        log.Write(lines.WrittenSpan);
        log.Flush(true);
    }

    /// <summary>
    /// Copies an original to the backup folder and checks the copy. One that is there already is
    /// used again; if the file there is a different one, the new copy gets part of its hash as a suffix.
    /// </summary>
    public string Store(string mod, string rel, ReadOnlySpan<byte> data, string sha)
    {
        var path = Path.Combine(options.BackupDir, mod, rel);
        if (File.Exists(path) && !Files.Holds(path, data)) path += "." + sha[..12];
        if (File.Exists(path) && Files.Holds(path, data)) return path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Files.Replace(Files.WriteBeside(path, data), path);
        return Files.Holds(path, data) ? path : throw new IOException("the backup does not match the original");
    }

    /// <summary>
    /// Puts back the originals of a mod, where the file is still exactly what a run wrote.
    /// With <paramref name="since"/>, only those replaced since then.
    /// </summary>
    /// <returns>How many were put back, how many were left as they are, and what went wrong.</returns>
    public (int Restored, int Left, List<string> Problems) PutBack(string mod, DateTimeOffset? since, CancellationToken cancel)
    {
        var (restored, left, problems) = (0, 0, new List<string>());
        foreach (var r in Of(mod).Values.Where(r => r.Action == BackupRecord.Compress && (since == null || r.Time >= since)).ToList())
        {
            if (cancel.IsCancellationRequested) break;
            try
            {
                if (PutBack(r)) restored++;
                else left++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                left++;
                problems.Add($"{r.Rel}: {ex.Message}");
            }
        }
        return (restored, left, problems);
    }

    private bool PutBack(BackupRecord r)
    {
        var (path, backup) = Paths(r);
        if (Files.TrySha(path) != r.NewSha || backup == null) return false; // gone, changed since, the original already, or never backed up
        if (!Files.InsideFolder(path, Path.Combine(options.ModsDir, r.Mod))) throw new IOException("not a regular file in the mod folder");
        using var data = Files.TryRead(backup);
        if (data == null || Files.Sha(data.Span) != r.OrigSha) throw new IOException($"the backup is missing or damaged: {backup}");
        Files.Replace(Files.WriteBeside(path, data.Span), path);
        Append(r with { Action = BackupRecord.Restore, Time = DateTimeOffset.Now, OrigTime = BackupRecord.Nanoseconds(File.GetLastWriteTimeUtc(path)) });
        return true;
    }

    /// <summary>
    /// The mod file and the backup a record stands for. Both are built from the current folders
    /// and names, never from a stored full path: a damaged log cannot point elsewhere that way,
    /// and a backup folder that was moved keeps working.
    /// </summary>
    private (string File, string? Backup) Paths(BackupRecord r)
    {
        if (!Files.IsLocal(r.Mod) || r.Mod.Contains('\\') || !Files.IsLocal(r.Rel)) throw new IOException("the backup log has an unusable path");
        var file = Path.Combine(options.ModsDir, r.Mod, r.Rel);
        if (r.Backup.Length == 0) return (file, null);
        var name = r.Backup[(r.Backup.LastIndexOfAny(['/', '\\']) + 1)..];
        var own = Path.GetFileName(r.Rel);
        if (!name.Equals(own, StringComparison.OrdinalIgnoreCase) && (r.OrigSha.Length < 12 || !name.Equals(own + "." + r.OrigSha[..12], StringComparison.OrdinalIgnoreCase)))
            throw new IOException("the backup log has an unusable backup name");
        return (file, Path.Combine(options.BackupDir, r.Mod, Path.GetDirectoryName(r.Rel) ?? "", name));
    }
}

/// <summary>File work the compressor needs: hashes, and files that are replaced whole or not at all.</summary>
internal static class Files
{
    private const string TempMark = ".ffxiv-tmp-";

    public static string Sha(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>Whether a file holds exactly this. Much faster than a hash where both sides are at hand.</summary>
    public static bool Holds(string path, ReadOnlySpan<byte> data)
    {
        using var there = Read(path);
        return there.Span.SequenceEqual(data);
    }

    /// <summary>Hash of a file, or null if it cannot be read.</summary>
    public static string? TrySha(string path)
    {
        using var data = TryRead(path);
        return data == null ? null : Sha(data.Span);
    }

    public static NativeBuffer? TryRead(string path)
    {
        try
        {
            return Read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static NativeBuffer Read(string path)
    {
        // Nobody else is kept from reading, replacing or deleting the file meanwhile.
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
        var buffer = new NativeBuffer(RandomAccess.GetLength(file));
        try
        {
            for (var at = 0; at < buffer.Length;)
            {
                var n = RandomAccess.Read(file, buffer.Span[at..], at);
                if (n == 0) throw new EndOfStreamException($"{path} became shorter while it was read");
                at += n;
            }
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Writes a new file next to <paramref name="path"/>, on the disk when this returns, and gives
    /// its name. One left by a run that was cut off is removed.
    /// </summary>
    public static string WriteBeside(string path, ReadOnlySpan<byte> data)
    {
        var (folder, name) = (Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + TempMark);
        foreach (var old in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { AttributesToSkip = 0 }))
            if (old.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)) old.Delete();

        var temp = Path.Combine(folder, name + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            using var file = File.OpenHandle(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, preallocationSize: data.Length);
            RandomAccess.Write(file, data, 0);
            RandomAccess.FlushToDisk(file);
            return temp;
        }
        catch
        {
            Remove(temp);
            throw;
        }
    }

    /// <summary>
    /// Moves a file over another in one step. The target may be open for a moment, in the game or
    /// in a sync plugin reading it, so this tries for a few seconds. The new file is gone if it fails.
    /// </summary>
    public static void Replace(string temp, string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 10)
                {
                    Thread.Sleep(200);
                    continue;
                }
                Remove(temp);
                throw;
            }
        }
    }

    public static void Remove(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next run on the same texture removes it.
        }
    }

    /// <summary>A path that stays below the folder it is put under.</summary>
    public static bool IsLocal(string rel)
        => rel.Length > 0 && !rel.Contains(':') && !Path.IsPathRooted(rel) && !rel.Split('\\', '/').Any(part => part is "" or "." or "..");

    /// <summary>True for a real file that no link on the way leads out of the folder.</summary>
    public static bool InsideFolder(string path, string folder)
    {
        for (FileSystemInfo at = new FileInfo(path); ; at = at is FileInfo f ? f.Directory! : ((DirectoryInfo)at).Parent!)
        {
            if (at is DirectoryInfo && at.FullName.Equals(folder, StringComparison.OrdinalIgnoreCase)) return true;
            if (!at.Exists || at.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            if (at.FullName.Length <= folder.Length) return false;
        }
    }
}
