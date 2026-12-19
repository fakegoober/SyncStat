using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SyncStat.Textures;

/// <summary>What became of one texture. No After and no Problem: it was left as it is.</summary>
internal readonly record struct TextureOutcome(string Rel, long Before, long After, string? Problem);

/// <summary>
/// Converts the textures of a mod. The calling thread reads and encodes; a second one swaps
/// finished textures in, so encoding goes on while the disk works.
/// <para>
/// An original is only replaced once its backup has been written and read back, the new file is
/// complete on the disk and the log says what is about to happen. Being cut off at any point
/// leaves either the original or the finished new file.
/// </para>
/// </summary>
internal sealed class ModCompressor(CompressOptions options, Originals originals, Bc7Encoder encoder)
{
    /// <summary>Room to leave on the backup drive.</summary>
    public const long Spare = 1L << 30;

    // Memory for originals that wait for their swap, and for results kept for copies of a texture.
    private const long WaitingAtMost = 384L << 20;
    private const long CopiesAtMost = 128L << 20;

    private sealed record Staged(string Path, string Temp, NativeBuffer Original, BackupRecord Record, long Room);

    /// <summary>
    /// Works through the textures and tells <paramref name="report"/> what became of each, on
    /// either thread but one at a time. On a stop, textures that are finished are still swapped in.
    /// Throws <see cref="OperationCanceledException"/> if it was stopped, and
    /// <see cref="IOException"/> if nothing can be backed up.
    /// </summary>
    public void Run(string mod, IReadOnlyCollection<ModTexture> textures, Action<TextureOutcome> report, CancellationToken cancel)
    {
        options.CheckFolders();
        options.PrepareBackupDir();
        long wanted = Spare;
        foreach (var t in textures) wanted += t.Size;
        if (options.KeepBackups && options.BackupFree() is >= 0 and var free && free < wanted)
            throw new IOException($"The backup drive is too full: {free >> 20} MiB free, {wanted >> 20} MiB needed for this mod.");

        var root = Path.Combine(options.ModsDir, mod);
        var gate = new object();
        void Report(TextureOutcome outcome)
        {
            lock (gate) report(outcome);
        }

        Exception? failure = null;
        long waiting = 0;
        var room = new object();
        void MakeRoom(long size)
        {
            lock (room)
            {
                while (waiting > 0 && waiting + size > WaitingAtMost) Monitor.Wait(room);
                waiting += size;
            }
        }
        void FreeRoom(long size)
        {
            lock (room)
            {
                waiting -= size;
                Monitor.Pulse(room);
            }
        }

        using var staged = new BlockingCollection<Staged>();
        var committer = new Thread(() =>
        {
            var batch = new List<Staged>();
            foreach (var first in staged.GetConsumingEnumerable())
            {
                batch.Add(first);
                while (staged.TryTake(out var more)) batch.Add(more);
                try
                {
                    Commit(batch, Report);
                }
                catch (Exception ex)
                {
                    // Nothing known ends up here, but an exception that leaves a thread ends the game.
                    foreach (var s in batch) Files.Remove(s.Temp);
                    failure = ex;
                }
                foreach (var s in batch)
                {
                    s.Original.Dispose();
                    FreeRoom(s.Room);
                }
                batch.Clear();
            }
        }) { IsBackground = true, Name = "SyncStat textures", Priority = ThreadPriority.BelowNormal };
        committer.Start();

        var copies = new Copies();
        try
        {
            foreach (var texture in textures)
            {
                cancel.ThrowIfCancellationRequested();
                MakeRoom(texture.Size);
                Staged? ready = null;
                try
                {
                    (ready, var outcome) = Stage(mod, root, texture, copies, cancel);
                    if (ready == null) Report(outcome);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    Report(new TextureOutcome(texture.Rel, texture.Size, 0, ex.Message));
                }
                finally
                {
                    // Staged textures give their room back once they are swapped in.
                    if (ready == null) FreeRoom(texture.Size);
                }
                if (ready != null) staged.Add(ready, CancellationToken.None);
            }
        }
        finally
        {
            staged.CompleteAdding();
            committer.Join();
            copies.Clear();
        }
        if (failure != null) throw new IOException($"replacing the textures failed: {failure.Message}", failure);
    }

    /// <summary>Encodes one texture and puts its backup and its new version on the disk, next to the original.</summary>
    private (Staged?, TextureOutcome) Stage(string mod, string root, ModTexture texture, Copies copies, CancellationToken cancel)
    {
        var rel = texture.Rel;
        var path = Path.Combine(root, rel);
        if (!Files.IsLocal(rel) || !Files.InsideFolder(path, root)) throw new IOException("not a regular file in the mod folder");
        var written = File.GetLastWriteTimeUtc(path);
        var original = Files.Read(path);
        var handedOn = false;
        try
        {
            var (ready, outcome) = Stage(mod, path, rel, written, original, copies, cancel);
            handedOn = ready != null;
            return (ready == null ? null : ready with { Room = texture.Size }, outcome);
        }
        finally
        {
            if (!handedOn) original.Dispose();
        }
    }

    private (Staged?, TextureOutcome) Stage(string mod, string path, string rel, DateTime written, NativeBuffer original, Copies copies, CancellationToken cancel)
    {
        var skip = new TextureOutcome(rel, original.Length, 0, null);
        if (original.Length < TexHeader.Size) throw new InvalidDataException("short header");
        var header = TexHeader.Parse(original.Span);
        if (header.Unfit() != null) return (null, skip); // converted already, or changed since the look

        var sha = Files.Sha(original.Span);
        var settings = options.For(rel);
        var result = copies.Find(sha, settings);
        if (result == null)
        {
            result = TexHeader.Convert(original.Span, settings, encoder, cancel);
            copies.Add(sha, settings, result);
        }
        var record = new BackupRecord
        {
            Time = DateTimeOffset.Now, Mod = mod, Rel = rel, OrigSha = sha, OrigSize = original.Length,
            OldFormat = header.FormatName, OldSize = result.OldSize, Psnr = result.Psnr, AlphaPsnr = result.AlphaPsnr,
            Encoder = Bc7Encoder.Name, Level = options.LevelName,
        };
        if (result.Data is not { } data)
        {
            // Noted, so that later looks do not offer the texture again.
            originals.Append(record with { Action = BackupRecord.Keep, OrigTime = BackupRecord.Nanoseconds(written), MaxSide = options.MaxSide });
            return (null, skip);
        }
        if (data.Length >= original.Length) return (null, skip);

        var backup = options.KeepBackups ? originals.Store(mod, rel, original.Span, sha) : "";
        var temp = Files.WriteBeside(path, data.Span);
        return (new Staged(path, temp, original, record with
        {
            Action = BackupRecord.Compress, NewSha = Files.Sha(data.Span), NewSize = data.Length, Backup = backup, NewSizeText = result.NewSize,
        }, 0), default);
    }

    /// <summary>
    /// Swaps finished textures in. The log is written first: an entry without its swap is harmless,
    /// since undo only touches files that match their entry.
    /// </summary>
    private void Commit(List<Staged> batch, Action<TextureOutcome> report)
    {
        var ready = new List<Staged>();
        var records = new List<BackupRecord>();
        foreach (var s in batch)
        {
            // A file that changed meanwhile (a mod update, an edit in Penumbra) is left alone. Its
            // content is compared: a new file of the same size can carry the old time.
            string? problem = null;
            try
            {
                if (File.Exists(s.Path) && Files.Holds(s.Path, s.Original.Span))
                {
                    ready.Add(s);
                    records.Add(s.Record with { Time = DateTimeOffset.Now });
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = ex.Message;
            }
            Files.Remove(s.Temp);
            report(new TextureOutcome(s.Record.Rel, s.Record.OrigSize, 0, problem));
        }
        try
        {
            originals.Append(records);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var s in ready)
            {
                Files.Remove(s.Temp);
                report(new TextureOutcome(s.Record.Rel, s.Record.OrigSize, 0, $"the backup log could not be written: {ex.Message}"));
            }
            return;
        }
        var aborted = new List<BackupRecord>();
        foreach (var s in ready)
        {
            try
            {
                Files.Replace(s.Temp, s.Path);
                report(new TextureOutcome(s.Record.Rel, s.Record.OrigSize, s.Record.NewSize, null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                aborted.Add(s.Record with { Action = BackupRecord.Abort, Time = DateTimeOffset.Now });
                report(new TextureOutcome(s.Record.Rel, s.Record.OrigSize, 0, ex.Message));
            }
        }
        try
        {
            originals.Append(aborted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Harmless, as above.
        }
    }

    /// <summary>Recent results. Option folders often hold the same texture several times.</summary>
    private sealed class Copies
    {
        private readonly LinkedList<(string Sha, TexSettings Settings, TexResult Result)> recent = new();
        private long held;

        public TexResult? Find(string sha, in TexSettings settings)
        {
            foreach (var r in recent)
                if (r.Sha == sha && r.Settings == settings) return r.Result;
            return null;
        }

        /// <summary>Takes the result over. It stays usable at least until the next one is added.</summary>
        public void Add(string sha, in TexSettings settings, TexResult result)
        {
            recent.AddLast((sha, settings, result));
            held += result.Data?.Length ?? 0;
            while ((held > CopiesAtMost || recent.Count > 64) && recent.Count > 1)
            {
                var old = recent.First!.Value.Result;
                recent.RemoveFirst();
                held -= old.Data?.Length ?? 0;
                old.Dispose();
            }
        }

        public void Clear()
        {
            foreach (var r in recent) r.Result.Dispose();
            recent.Clear();
        }
    }
}

/// <summary>
/// Keeps two runs, of this plugin or of the terminal tool, from working on one mod folder. It is
/// a lock on an empty file in that folder, and goes away with the process that holds it.
/// </summary>
internal sealed class LibraryLock : IDisposable
{
    private readonly FileStream file;

    private LibraryLock(FileStream file) => this.file = file;

    /// <summary>Null if another run has it. Does not wait.</summary>
    public static LibraryLock? TryTake(string modsDir)
    {
        const int lockViolation = unchecked((int)0x80070021);
        var file = new FileStream(Path.Combine(modsDir, ".ffxiv-compress.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1);
        try
        {
            file.Lock(0, 1);
            return new LibraryLock(file);
        }
        catch (IOException ex)
        {
            file.Dispose();
            if (ex.HResult == lockViolation) return null;
            throw;
        }
    }

    public void Dispose() => file.Dispose();
}
