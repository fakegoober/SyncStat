using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.IoC;
using Dalamud.Plugin.Services;
using SyncStat.Textures;

namespace SyncStat;

[Serializable]
public class CompressSettings
{
    /// <summary>
    /// Where original textures are copied before they are replaced. Empty: the folder the
    /// penumbra-compress terminal tool is set to, if it is in use here, or else a
    /// PenumbraTextureOriginals folder next to the mod folder.
    /// </summary>
    public string BackupFolder { get; set; } = string.Empty;

    /// <summary>Look for uncompressed mod textures now and then and compress them without asking.</summary>
    public bool Automatic { get; set; }

    /// <summary>
    /// Redraw through Penumbra after a run that replaced textures. The changed mods are reloaded
    /// in Penumbra either way.
    /// </summary>
    public bool RedrawWhenDone { get; set; } = true;
}

/// <summary>What a look at the mod folder found.</summary>
public sealed record CompressSummary(
    int Mods, int Textures, long Bytes, long BytesAfter, int Kept, int KeptMods, int Undone, int UndoneMods, int Excluded,
    string BackupDir, bool KeepBackups, long BackupFree, DateTime AtUtc)
{
    public bool BackupSpaceShort => KeepBackups && BackupFree >= 0 && Mods > 0 && BackupFree < Bytes + ModCompressor.Spare;
}

public sealed record CompressProgress(string Mod, int ModIndex, int Mods, int TexturesDone, int Textures, long BytesDone, long Bytes)
{
    public float Fraction => Bytes > 0 ? (float)Math.Clamp((double)BytesDone / Bytes, 0, 1) : 0;
}

public sealed record CompressModResult(string Mod, int Compressed, int Kept, int Failed, long Before, long After, string Note);

public sealed record CompressRun(
    DateTime StartedUtc, int Mods, int Compressed, int Kept, int Failed, long Before, long After,
    double Seconds, bool Stopped, int NotStarted, IReadOnlyList<CompressModResult> Results);

/// <summary>
/// Converts uncompressed mod textures to BC7, in the game's own process and on threads of its own.
/// The game's thread only starts and stops runs and, when one is done, has Penumbra reload the
/// changed mods and redraw.
/// <para>
/// Originals go to a backup folder first and can be put back. The folder and its log are those of
/// the penumbra-compress terminal tool, so both can be used on one mod library.
/// </para>
/// </summary>
public sealed class TextureCompressor : IAsyncDisposable
{
    public enum Phase { Idle, Scanning, Compressing, Restoring, Stopping }

    private enum Job { Look, Compress, Undo }

    private static readonly TimeSpan FirstLook = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AfterNewMod = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WhenBusy = TimeSpan.FromSeconds(30);

    // The game needs cores too. A run nobody asked for takes fewer.
    private static readonly int Threads = Math.Max(1, Environment.ProcessorCount / 2);
    private static readonly int ThreadsByItself = Math.Max(1, Environment.ProcessorCount / 4);

    private readonly CompressSettings settings;
    private readonly Action save;
    private readonly PenumbraIpc penumbra;
    private readonly string encoderPath;
    private readonly object gate = new();
    private readonly ConcurrentQueue<string> chatLines = new();
    private readonly ConcurrentQueue<string> reloads = new();
    private readonly Action<string> onModAdded;

    // Only the worker thread uses these two; there is never more than one.
    private readonly ModLook look = new();
    private Originals? originals;

    private CancellationTokenSource stop = new();
    private Task work = Task.CompletedTask;
    private bool startedByItself;
    private volatile bool disposed;
    private volatile bool redrawPending;
    private long newModTicks;
    private DateTime nextLook = DateTime.UtcNow + FirstLook;
    private bool lookAgain;
    private string lastTold = "";

    // Frames of the game since the run began, for the log.
    private int frames;
    private double frameSum, frameWorst;

    private volatile Phase phase;
    private volatile CompressSummary? summary;
    private volatile CompressProgress? progress;
    private volatile CompressRun? lastRun;
    private volatile string? error;

    [PluginService] private IChatGui Chat { get; set; } = null!;

    public TextureCompressor(CompressSettings settings, Action save, PenumbraIpc penumbra)
    {
        this.settings = settings;
        this.save = save;
        this.penumbra = penumbra;
        encoderPath = Path.Combine(Plugin.PluginInterface.AssemblyLocation.DirectoryName ?? ".", "ffxiv-bc7.dll");
        Available = File.Exists(encoderPath);
        Plugin.PluginInterface.Inject(this);
        onModAdded = _ => Interlocked.Exchange(ref newModTicks, DateTime.UtcNow.Ticks);
        penumbra.ModAdded(onModAdded, true);
    }

    public CompressSettings Settings => settings;
    public Phase State => phase;
    public bool Busy => phase != Phase.Idle;
    public bool CanStop => phase is Phase.Compressing or Phase.Restoring;
    public bool CanUndo => !Busy && lastRun is { Compressed: > 0 } && summary is not { KeepBackups: false };
    public CompressSummary? Summary => summary;
    public CompressProgress? Progress => progress;
    public CompressRun? LastRun => lastRun;
    public string? Error => error;

    /// <summary>The encoder library ships with the plugin; a build without it cannot compress.</summary>
    public bool Available { get; }

    /// <summary>What became of the last change of the backup folder; level 2 if it was refused.</summary>
    public (string Text, int Level)? BackupAnswer { get; private set; }

    public void SaveSettings() => save();

    /// <summary>Where originals go when no folder is set here, as the player knows it. Call on the framework thread.</summary>
    public string DefaultBackupFolder()
    {
        try
        {
            return penumbra.ModDirectory() is { Length: > 0 } mods ? HostPath.Show(CompressOptions.Load(mods, "").BackupDir) : "";
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "The default backup folder is not known");
            return "";
        }
    }

    /// <summary>
    /// Changes the backup folder; an empty text goes back to the default one. A folder that cannot
    /// be used is refused, and <see cref="BackupAnswer"/> says why. Call on the framework thread.
    /// </summary>
    public void SetBackupFolder(string typed)
    {
        typed = typed.Trim().Trim('"');
        if (phase is Phase.Compressing or Phase.Restoring or Phase.Stopping)
        {
            BackupAnswer = ("A run is in progress. Try again when it is done.", 2);
            return;
        }
        if (typed.Length == 0)
        {
            UseBackupFolder("");
            return;
        }
        if (penumbra.ModDirectory() is not { Length: > 0 } mods)
        {
            BackupAnswer = (CompressText.NoPenumbra, 2);
            return;
        }
        BackupAnswer = ("Checking the folder…", 0);
        // Not on the game's thread: a sleeping or missing drive can take seconds to answer.
        Task.Run(() =>
        {
            var (folder, problem) = ("", (string?)null);
            try
            {
                var options = CompressOptions.Load(mods, typed);
                options.CheckFolders();
                options.CheckBackupPlace();
                if (!options.BackupDir.Equals(CompressOptions.Load(mods, "").BackupDir, StringComparison.OrdinalIgnoreCase))
                    folder = HostPath.Show(options.BackupDir);
            }
            catch (Exception ex)
            {
                problem = ex.Message;
            }
            Plugin.Framework.RunOnTick(() =>
            {
                if (disposed) return;
                if (problem != null) BackupAnswer = (problem, 2);
                else UseBackupFolder(folder);
            });
        });
    }

    private void UseBackupFolder(string folder)
    {
        if (folder == settings.BackupFolder)
        {
            BackupAnswer = null;
            return;
        }
        settings.BackupFolder = folder;
        save();
        BackupAnswer = ("Saved. Earlier backups stay in the old folder.", 0);
        lastRun = null; // its originals are in the other folder
        lookAgain = true;
    }

    /// <summary>The settings window was opened anew: what happened before is old news.</summary>
    public void ForgetBackupAnswer() => BackupAnswer = null;

    public void SetAutomatic(bool on)
    {
        settings.Automatic = on;
        save();
        if (on) nextLook = DateTime.UtcNow + TimeSpan.FromSeconds(2);
    }

    /// <summary>Count what is left to compress. Writes nothing. Call on the framework thread.</summary>
    public void Scan() => Start(Job.Look);

    /// <summary>
    /// Look, then compress every mod that still has uncompressed textures. With
    /// <paramref name="announce"/> the outcome is also said in chat when there was nothing to do.
    /// Call on the framework thread.
    /// </summary>
    public void CompressAll(bool announce = false) => Start(Job.Compress, announce);

    /// <summary>
    /// Compress one mod, by its folder name, also if it was put back with undo or is excluded.
    /// Call on the framework thread.
    /// </summary>
    public void Compress(string mod) => Start(Job.Compress, announce: true, mods: [mod]);

    /// <summary>Put back the originals of the textures the last run replaced. Call on the framework thread.</summary>
    public void UndoLastRun()
    {
        if (!CanUndo || lastRun is not { } run) return;
        Start(Job.Undo, announce: true, mods: run.Results.Where(r => r.Compressed > 0).Select(r => r.Mod).ToList(), since: run.StartedUtc);
    }

    /// <summary>
    /// Put back every original of one mod, by its folder name, or of all mods with "all". Call on
    /// the framework thread.
    /// </summary>
    public void Undo(string mod) => Start(Job.Undo, announce: true, mods: mod.Equals("all", StringComparison.OrdinalIgnoreCase) ? null : [mod]);

    /// <summary>Stop a run. A texture that is not finished stays as it was.</summary>
    public void Stop()
    {
        lock (gate)
        {
            if (phase == Phase.Idle) return;
            if (CanStop) phase = Phase.Stopping;
            stop.Cancel();
        }
    }

    /// <summary>Framework thread: reload, redraw and chat for finished runs, and the automatic look.</summary>
    public void Tick(DateTime now)
    {
        WatchFrames();
        // One mod a frame, and the redraw only once Penumbra has reloaded them all.
        if (reloads.TryDequeue(out var changed))
        {
            var clock = Stopwatch.StartNew();
            if (!penumbra.ReloadMod(changed))
                Plugin.Log.Warning($"Penumbra did not reload {changed}: {penumbra.LastError ?? "it does not know that mod"}");
            Plugin.Log.Debug($"Penumbra reloaded {changed} in {clock.Elapsed.TotalMilliseconds:F1} ms.");
        }
        else if (redrawPending)
        {
            redrawPending = false;
            if (!penumbra.RedrawAll(afterGPose: Plugin.ClientState.IsGPosing))
                Plugin.Log.Warning($"Penumbra did not redraw: {penumbra.LastError}");
        }
        while (chatLines.TryDequeue(out var line)) Chat.Print(line, "SyncStat");

        // Not in a duty or a fight, where every frame counts. A run that started by itself gives
        // way when one begins, and the rest is picked up at a later look.
        var occupied = Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.InCombat];
        if (occupied && phase == Phase.Compressing && startedByItself)
        {
            nextLook = now + WhenBusy;
            Stop();
        }

        if (lookAgain && phase == Phase.Idle)
        {
            lookAgain = false;
            Scan();
        }
        if (!settings.Automatic || phase != Phase.Idle) return;
        // A mod that Penumbra just added is looked at once things have been quiet for a while.
        var added = Interlocked.Read(ref newModTicks);
        var due = added != 0 && now >= new DateTime(added, DateTimeKind.Utc) + AfterNewMod;
        if (!due && now < nextLook) return;
        if (occupied)
        {
            nextLook = now + WhenBusy;
            return;
        }
        if (due) Interlocked.CompareExchange(ref newModTicks, 0, added);
        nextLook = now + LookEvery;
        Start(Job.Compress, byItself: true);
    }

    private void WatchFrames()
    {
        if (phase != Phase.Idle)
        {
            var frame = Plugin.Framework.UpdateDelta.TotalMilliseconds;
            (frames, frameSum, frameWorst) = (frames + 1, frameSum + frame, Math.Max(frameWorst, frame));
        }
        else if (frames > 0)
        {
            Plugin.Log.Debug($"The game drew {frames} frames meanwhile: {frameSum / frames:F1} ms on average, {frameWorst:F1} ms at most.");
            (frames, frameSum, frameWorst) = (0, 0, 0);
        }
    }

    /// <summary>Stops a run and waits for its threads, which must be gone before the plugin is.</summary>
    public async ValueTask DisposeAsync()
    {
        disposed = true;
        penumbra.ModAdded(onModAdded, false);
        Stop();
        try
        {
            await work.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            Plugin.Log.Warning("The texture compressor is still waiting for the disk.");
        }
    }

    // ------------------------------------------------------------------ the worker

    private void Start(Job job, bool announce = false, bool byItself = false, IReadOnlyList<string>? mods = null, DateTime? since = null)
    {
        if (disposed) return;
        lock (gate)
        {
            if (phase != Phase.Idle)
            {
                if (announce) chatLines.Enqueue("The texture compressor is busy. Try again when it is done.");
                return;
            }
            phase = Phase.Scanning;
            startedByItself = byItself;
            stop.Dispose();
            stop = new CancellationTokenSource();
        }
        error = null;
        string? problem = null;
        var folder = penumbra.ModDirectory();
        if (!Available) problem = CompressText.NoEncoder;
        else if (string.IsNullOrWhiteSpace(folder)) problem = CompressText.NoPenumbra;
        if (problem != null)
        {
            error = problem;
            if (announce) chatLines.Enqueue(problem);
            phase = Phase.Idle;
            return;
        }

        var (backup, cancel) = (settings.BackupFolder, stop.Token);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        work = done.Task;
        // A thread of its own: the pool's threads are shared with every other plugin.
        new Thread(() =>
        {
            Work(folder!, backup, job, announce, byItself, mods, since, cancel);
            done.SetResult();
        }) { IsBackground = true, Name = "SyncStat compressor", Priority = ThreadPriority.BelowNormal }.Start();
    }

    private void Work(string modsDir, string backupDir, Job job, bool announce, bool byItself, IReadOnlyList<string>? mods, DateTime? since, CancellationToken cancel)
    {
        try
        {
            var options = CompressOptions.Load(modsDir, backupDir);
            if (originals?.IsFor(options) != true) originals = new Originals(options);
            originals.Refresh();
            if (job == Job.Undo)
            {
                PutBack(options, mods, since, cancel);
                Look(options, cancel);
                return;
            }

            var found = Look(options, cancel);
            if (job == Job.Look) return;
            // Naming a mod is asking for it, whatever was done with it before.
            var todo = (mods != null
                    ? found.Where(m => mods.Contains(m.Mod, StringComparer.OrdinalIgnoreCase))
                    : found.Where(m => !m.Excluded).Select(m => m with { Textures = m.Textures.Where(t => !t.Undone).ToList() }))
                .Where(m => m.Textures.Count > 0).ToList();
            if (todo.Count == 0)
            {
                if (announce) chatLines.Enqueue(mods != null ? $"There are no uncompressed textures in a mod folder named {mods[0]}." : "There are no uncompressed mod textures.");
                return;
            }
            if (Compress(options, todo, byItself, cancel) is not { } run)
            {
                // The terminal tool, for one. What it leaves is found at the next look.
                Plugin.Log.Debug("Another compression run holds the mod folder.");
                if (announce) chatLines.Enqueue("Another compression run is working on the mod folder. Try again when it is done.");
                return;
            }

            lastRun = run;
            var line = CompressText.RunLine(run);
            Plugin.Log.Info(line);
            if (run.Compressed > 0 || announce) Tell(line, true);
            else if (run.Failed > 0) Tell(line, !byItself);
            ReloadLater(run.Results.Where(r => r.Compressed > 0).Select(r => r.Mod));
            if (disposed) return;
            progress = null;
            lock (gate) phase = Phase.Scanning;
            originals.Refresh();
            Look(options, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // Stopped while there was nothing to undo or report.
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Plugin.Log.Error(ex, $"Texture compression failed (mods: {modsDir}, backup folder set: {(backupDir.Length > 0 ? backupDir : "none")})");
            if (job != Job.Look) Tell("Texture compression: " + ex.Message, !byItself);
        }
        finally
        {
            progress = null;
            lock (gate) phase = Phase.Idle;
        }
    }

    /// <summary>Says a line in chat. What an automatic run cannot get done is only said once, not at every look.</summary>
    private void Tell(string line, bool always)
    {
        if (!always && line == lastTold) return;
        lastTold = line;
        chatLines.Enqueue(line);
    }

    private void ReloadLater(IEnumerable<string> mods)
    {
        if (disposed) return;
        var any = false;
        foreach (var mod in mods)
        {
            reloads.Enqueue(mod);
            any = true;
        }
        if (any && settings.RedrawWhenDone) redrawPending = true;
    }

    private List<ModFinding> Look(CompressOptions options, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        var found = look.Run(options, originals!, cancel);
        var open = found.Where(m => !m.Excluded).ToList();
        var work = open.Select(m => m.Textures.Where(t => !t.Undone).ToList()).Where(t => t.Count > 0).ToList();
        var undone = open.Select(m => m.Textures.Count(t => t.Undone)).Where(n => n > 0).ToList();
        summary = new CompressSummary(
            work.Count, work.Sum(m => m.Count), work.Sum(m => m.Sum(t => t.Size)), work.Sum(m => m.Sum(t => t.SizeAfter)),
            open.Sum(m => m.Kept), open.Count(m => m.Kept > 0), undone.Sum(), undone.Count,
            found.Count(m => m.Excluded && m.Textures.Count > 0),
            options.BackupDir, options.KeepBackups, options.BackupFree(), DateTime.UtcNow);
        Plugin.Log.Debug($"Texture scan: {CompressText.Count(summary.Textures, "uncompressed texture")} in {CompressText.Count(summary.Mods, "mod")}, "
                         + $"originals go to {options.BackupDir}; took {clock.ElapsedMilliseconds} ms.");
        foreach (var file in look.Unreadable) Plugin.Log.Warning($"Texture scan: could not read {file}");
        return found;
    }

    /// <summary>Null if another run holds the mod folder.</summary>
    private CompressRun? Compress(CompressOptions options, List<ModFinding> todo, bool byItself, CancellationToken cancel)
    {
        options.CheckFolders();
        options.PrepareBackupDir();
        using var held = LibraryLock.TryTake(options.ModsDir);
        if (held == null) return null;
        lock (gate)
        {
            cancel.ThrowIfCancellationRequested();
            phase = Phase.Compressing;
        }

        var started = DateTime.UtcNow;
        var now = progress = new CompressProgress("", 0, todo.Count, 0, todo.Sum(m => m.Textures.Count), 0, todo.Sum(m => m.Textures.Sum(t => t.Size)));
        var threads = byItself ? ThreadsByItself : Threads;
        Plugin.Log.Info($"Compressing {CompressText.Count(now.Textures, "texture")} in {CompressText.Count(now.Mods, "mod")} ({CompressText.Size(now.Bytes)}) on {CompressText.Count(threads, "thread")}.");
        using var encoder = new Bc7Encoder(encoderPath, threads);
        var compressor = new ModCompressor(options, originals!, encoder);
        var results = new List<CompressModResult>();
        var stopped = false;
        foreach (var mod in todo)
        {
            if (stopped |= cancel.IsCancellationRequested) break;
            now = progress = now with { Mod = mod.Mod, ModIndex = results.Count + 1 };
            var (compressed, kept, failed, before, after) = (0, 0, 0, 0L, 0L);
            var notes = new List<string>();
            try
            {
                compressor.Run(mod.Mod, mod.Textures, t =>
                {
                    if (t.Problem != null)
                    {
                        failed++;
                        notes.Add($"{t.Rel}: {t.Problem}");
                        Plugin.Log.Warning($"{mod.Mod}/{t.Rel} was not compressed: {t.Problem}");
                    }
                    else if (t.After == 0) kept++;
                    else (compressed, before, after) = (compressed + 1, before + t.Before, after + t.After);
                    now = progress = now with { TexturesDone = now.TexturesDone + 1, BytesDone = now.BytesDone + t.Before };
                }, cancel);
            }
            catch (OperationCanceledException)
            {
                stopped = true;
                notes.Add("Stopped.");
            }
            catch (Exception ex)
            {
                failed = Math.Max(1, failed);
                notes.Add(ex.Message);
                Plugin.Log.Warning($"{mod.Mod} was not compressed: {ex.Message}");
            }
            results.Add(new CompressModResult(mod.Mod, compressed, kept, failed, before, after, string.Join("\n", notes)));
        }
        return new CompressRun(
            started, results.Count(r => r.Compressed > 0), results.Sum(r => r.Compressed), results.Sum(r => r.Kept), results.Sum(r => r.Failed),
            results.Sum(r => r.Before), results.Sum(r => r.After), (DateTime.UtcNow - started).TotalSeconds,
            stopped, todo.Count - results.Count, results);
    }

    private void PutBack(CompressOptions options, IReadOnlyList<string>? mods, DateTime? since, CancellationToken cancel)
    {
        options.CheckFolders();
        using var held = LibraryLock.TryTake(options.ModsDir);
        if (held == null)
        {
            chatLines.Enqueue("Another compression run is working on the mod folder. Try again when it is done.");
            return;
        }
        lock (gate)
        {
            cancel.ThrowIfCancellationRequested();
            phase = Phase.Restoring;
        }
        // Names as the log has them, whatever case they were typed in.
        mods = originals!.Mods.Where(m => mods == null || mods.Contains(m, StringComparer.OrdinalIgnoreCase)).ToList();
        var (restored, left, problems, changed) = (0, 0, new List<string>(), new List<string>());
        foreach (var mod in mods)
        {
            if (cancel.IsCancellationRequested) break;
            var (back, rest, wrong) = originals.PutBack(mod, since, cancel);
            restored += back;
            left += rest;
            problems.AddRange(wrong.Select(w => $"{mod}/{w}"));
            if (back > 0) changed.Add(mod);
        }
        foreach (var problem in problems) Plugin.Log.Warning($"Undo: {problem}");
        var line = restored + left == 0 ? "There is nothing to put back."
            : $"Put back {CompressText.Count(restored, "original texture")} in {CompressText.Count(changed.Count, "mod")}"
              + (left > problems.Count ? $", {left - problems.Count} left because the file has changed or has no backup" : "")
              + (problems.Count > 0 ? $", {problems.Count} failed (see /xllog)" : "") + ".";
        Plugin.Log.Info(line);
        chatLines.Enqueue(line);
        if (since != null && restored > 0) lastRun = null;
        ReloadLater(changed);
        lock (gate) phase = Phase.Scanning;
        originals!.Refresh();
    }
}

/// <summary>The sentences both windows show for the compressor.</summary>
public static class CompressText
{
    public const string NoEncoder = "This build of SyncStat has no BC7 encoder.";
    public const string NoPenumbra = "Penumbra's mod folder is not known. Is Penumbra running?";
    public const string BackupHelp = "Original textures are copied here before they are replaced. Undo looks for them here, so to undo an older run, choose the folder it used.";
    public const string AutomaticHelp = "Looks for uncompressed mod textures every 10 minutes and after Penumbra adds a mod. "
                                        + "Waits while you are in a duty or in combat, and stops when one begins. Mods you put back with undo are left alone; /syncstat compress and a mod's folder name compresses one again.";
    public const string CompressHelp = "Convert every uncompressed mod texture to BC7. The originals are copied to the backup folder first.";
    public const string StopHelp = "Stop now. A texture that is not finished stays as it was.";
    public const string UndoHelp = "Put back the originals of the textures the last run replaced. For older runs: /syncstat undo and a mod's folder name, or all.";

    public static string Size(long bytes)
        => bytes >= 1L << 40 ? $"{bytes / 1099511627776.0:F1} TiB"
            : bytes >= 1L << 30 ? $"{bytes / 1073741824.0:F1} GiB"
            : $"{bytes / 1048576.0:F1} MiB";

    /// <summary>"1 mod", "2 mods".</summary>
    public static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    /// <summary>Level 0 plain, 1 needs attention, 2 error.</summary>
    public static (string Text, int Level) Status(TextureCompressor c)
    {
        if (c.Error is { } error) return (error, 2);
        if (c.State == TextureCompressor.Phase.Scanning && c.Summary == null) return ("Scanning mod textures…", 0);
        if (c.Summary is not { } s) return (c.Available ? "Not scanned yet." : NoEncoder, c.Available ? 0 : 2);
        if (s.Mods == 0) return ("All mod textures are compressed.", 0);
        return ($"{Count(s.Textures, "uncompressed texture")} in {Count(s.Mods, "mod")}: {Size(s.Bytes)} now, {Size(s.BytesAfter)} as BC7.", 1);
    }

    /// <summary>What is left alone and why, then a shorter form. Empty if there is nothing to say.</summary>
    public static string[] Kept(CompressSummary s)
    {
        var (full, brief) = (new List<string>(), new List<string>());
        if (s.Kept > 0)
        {
            full.Add($"{Count(s.Kept, "texture")} in {Count(s.KeptMods, "mod")} {(s.Kept == 1 ? "stays" : "stay")} uncompressed: BC7 would cost too much quality there.");
            brief.Add($"{Count(s.Kept, "texture")} kept uncompressed for quality.");
        }
        if (s.Undone > 0)
        {
            full.Add($"{Count(s.Undone, "texture")} in {Count(s.UndoneMods, "mod")} put back with undo {(s.Undone == 1 ? "is" : "are")} left alone.");
            brief.Add($"{s.Undone} put back with undo.");
        }
        if (s.Excluded > 0)
        {
            full.Add(s.Excluded == 1 ? "1 mod is excluded." : $"{s.Excluded} mods are excluded.");
            brief.Add($"{Count(s.Excluded, "mod")} excluded.");
        }
        return [string.Join(" ", full), string.Join(" ", brief)];
    }

    /// <summary>Where originals go, then the same with ever shorter paths.</summary>
    public static (string[] Texts, int Level) Backup(CompressSummary s)
    {
        if (!s.KeepBackups) return (["Originals are not kept: a run cannot be undone."], 2);
        var free = s.BackupFree >= 0 ? $" ({Size(s.BackupFree)} free)" : "";
        var paths = HostPath.Shorter(HostPath.Show(s.BackupDir));
        return s.BackupSpaceShort
            ? (paths.Select(p => $"Not enough room for all originals{free}: {p}").ToArray(), 2)
            : (paths.Select(p => $"Originals go to {p}{free}.").ToArray(), 0);
    }

    /// <summary>The line under the progress bar.</summary>
    public static string Progress(TextureCompressor c)
    {
        switch (c.State)
        {
            case TextureCompressor.Phase.Idle: return "No run in progress.";
            case TextureCompressor.Phase.Restoring: return "Putting originals back…";
            case TextureCompressor.Phase.Stopping: return "Stopping…";
        }
        if (c.Progress is not { } p) return "Scanning mod textures…";
        var mod = p.Mod.Length > 0 ? $" · mod {p.ModIndex}/{p.Mods}: {p.Mod}" : "";
        return $"Compressing · texture {p.TexturesDone}/{p.Textures} · {Size(p.BytesDone)} of {Size(p.Bytes)}{mod}";
    }

    public static string RunLine(CompressRun r)
    {
        if (r.Compressed + r.Kept + r.Failed + r.NotStarted == 0 && !r.Stopped) return "There was nothing to compress.";
        var line = $"Compressed {Count(r.Compressed, "texture")} in {Count(r.Mods, "mod")}, saved {Size(r.Before - r.After)} in {TimeSpan.FromSeconds(Math.Round(r.Seconds)):m\\:ss}";
        if (r.Kept > 0) line += $", {r.Kept} kept uncompressed";
        if (r.Failed > 0) line += $", {r.Failed} failed";
        if (r.Stopped) line += $", stopped with {Count(r.NotStarted, "mod")} not started";
        return line + ".";
    }

    /// <summary>The run in one sentence, then a shorter one. The table under it has the rest.</summary>
    public static string[] RunLines(CompressRun r)
        => [RunLine(r), $"Compressed {Count(r.Compressed, "texture")}, saved {Size(r.Before - r.After)}."
                        + (r.Failed > 0 ? $" {r.Failed} failed." : "") + (r.Stopped ? " Stopped early." : "")];

    public static readonly string[] RunHeaders = ["Mod", "Textures", "Before", "After", "Notes"];

    public static string[] RunCells(CompressModResult m)
    {
        var notes = new List<string>();
        if (m.Kept > 0) notes.Add($"{m.Kept} kept");
        if (m.Failed > 0) notes.Add($"{m.Failed} failed");
        if (m.Failed == 0 && m.Note.Length > 0) notes.Add("stopped");
        return [m.Mod, $"{m.Compressed}", Size(m.Before), Size(m.After), string.Join(", ", notes)];
    }
}
