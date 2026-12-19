using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SyncStat.Textures;

/// <summary>
/// Folders and limits for a run. Someone who also uses the penumbra-compress terminal tool keeps
/// its settings: the same backup folder means either one can undo what the other did.
/// </summary>
internal sealed record CompressOptions(
    string ModsDir, string BackupDir, bool KeepBackups, int MaxSide, bool MakeMips, int Level, double MinPsnr,
    IReadOnlySet<string> Excluded)
{
    public string LevelName => Bc7Encoder.Levels[Level];

    public TexSettings For(string rel) => new(MaxSide, MakeMips, Level, Perceptual(rel), MinPsnr);

    /// <param name="modsDir">Penumbra's mod folder.</param>
    /// <param name="backupDir">The folder set in the plugin, or empty.</param>
    public static CompressOptions Load(string modsDir, string backupDir)
    {
        modsDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsDir));
        var options = new CompressOptions(modsDir, NextTo(modsDir), true, 0, true, Bc7Encoder.DefaultLevel, 30, new HashSet<string>());
        if (ToolSettings() is { } file)
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllBytes(file));
                options = options.With(json.RootElement);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Not a guess: with the wrong backup folder, neither tool could undo for the other.
                throw new IOException("The settings of penumbra-compress cannot be read.", new IOException(file, ex));
            }
        }
        return string.IsNullOrWhiteSpace(backupDir) ? options : options with { BackupDir = HostPath.Full(backupDir) };
    }

    private CompressOptions With(JsonElement o)
    {
        // A setting that is missing or of the wrong kind keeps its default.
        bool Flag(string name, bool otherwise) => o.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : otherwise;
        double Number(string name, double otherwise) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : otherwise;
        string Text(string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (o.TryGetProperty("excluded", out var mods) && mods.ValueKind == JsonValueKind.Object)
            foreach (var mod in mods.EnumerateObject())
                if (mod.Value.ValueKind == JsonValueKind.True) excluded.Add(mod.Name);

        // Its default folder belongs to its mod folder, so it does not carry over to another one.
        var (backup, toolMods) = (Text("backup_dir"), Text("mods_dir"));
        var level = (int)Number("level", Level);
        return this with
        {
            BackupDir = backup.Length == 0 || (toolMods.Length > 0 && NextTo(HostPath.ToWindows(toolMods)) == HostPath.ToWindows(backup)) ? BackupDir : Path.GetFullPath(HostPath.ToWindows(backup)),
            KeepBackups = Flag("keep_backups", KeepBackups),
            MaxSide = Math.Max(0, (int)Number("max_dim", MaxSide)),
            MakeMips = Flag("gen_mips", MakeMips),
            Level = level >= 0 && level < Bc7Encoder.Levels.Length ? level : Level,
            MinPsnr = Number("min_psnr", MinPsnr),
            Excluded = excluded,
        };
    }

    private static string NextTo(string modsDir) => Path.Combine(Path.GetDirectoryName(modsDir) ?? modsDir, "PenumbraTextureOriginals");

    /// <summary>
    /// Where the terminal tool keeps its settings: the Linux build's if this is Wine, or else the
    /// Windows build's. Null if it is not in use.
    /// </summary>
    private static string? ToolSettings()
    {
        var state = Environment.GetEnvironmentVariable("WINE_HOST_XDG_STATE_HOME") ?? Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        state = state?.StartsWith('/') == true ? HostPath.ToWindows(state) : HostPath.Home is { } home ? Path.Combine(home, ".local", "state") : null;
        if (state != null && Path.Combine(state, "ffxiv", "compress", "config.json") is var linux && File.Exists(linux)) return linux;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return local.Length > 0 && Path.Combine(local, "ffxiv-compress", "config.json") is var windows && File.Exists(windows) ? windows : null;
    }

    /// <summary>
    /// Colour maps, by their name. Only those are weighed the way the eye sees; normal, mask, id
    /// and unknown maps hold data in their channels.
    /// </summary>
    private static bool Perceptual(string rel)
    {
        var name = Path.GetFileName(rel).ToLowerInvariant();
        foreach (var mark in ColourMarks)
            if (name.Contains(mark, StringComparison.Ordinal)) return true;
        return false;
    }

    private static readonly string[] ColourMarks = ["_d.tex", "_base.tex", "_diff", "diffuse", "albedo", "_col.tex", "color.tex"];

    /// <summary>
    /// Refuses folders where a backup could land on an original or be taken for a mod. One folder
    /// can have several names (links, Wine's drive letters), so the folders themselves are compared.
    /// </summary>
    public void CheckFolders()
    {
        if (!Directory.Exists(ModsDir)) throw new IOException("Penumbra's mod folder is not there.");
        if (Holds(ModsDir, BackupDir) || Holds(BackupDir, ModsDir))
            throw new IOException("The mod and backup folders must not be inside each other.");
    }

    private static bool Holds(string folder, string path)
    {
        if (Identity(folder) is not { } wanted) return false;
        for (var at = path; !string.IsNullOrEmpty(at); at = Path.GetDirectoryName(at))
            if (Identity(at) == wanted) return true;
        return false;
    }

    /// <summary>
    /// The folder above the backup folder must be there already, so a drive that is not connected
    /// is never quietly replaced by a new empty folder.
    /// </summary>
    public void CheckBackupPlace()
    {
        if (Directory.Exists(BackupDir)) return;
        if (Path.GetDirectoryName(BackupDir) is not { } parent || !Directory.Exists(parent))
            throw new IOException("The backup folder is not available. Is the drive connected?");
    }

    /// <summary>Makes sure the backup folder is there and can be written.</summary>
    public void PrepareBackupDir()
    {
        CheckBackupPlace();
        Directory.CreateDirectory(BackupDir);
        var probe = Path.Combine(BackupDir, ".write-probe-" + Guid.NewGuid().ToString("N")[..8]);
        using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
    }

    /// <summary>Free bytes for backups, or -1 if that is not known.</summary>
    public long BackupFree()
    {
        for (var at = BackupDir; !string.IsNullOrEmpty(at); at = Path.GetDirectoryName(at))
            if (Directory.Exists(at)) return GetDiskFreeSpaceExW(at, out var free, 0, 0) ? (long)Math.Min(free, long.MaxValue) : -1;
        return -1;
    }

    private static (uint, uint, long)? Identity(string folder)
    {
        const uint shareAll = 7, openExisting = 3, backupSemantics = 0x02000000;
        var handle = CreateFileW(folder, 0, shareAll, 0, openExisting, backupSemantics, 0);
        if (handle == -1) return null;
        try
        {
            return GetFileInformationByHandle(handle, out var i) ? (i.IndexHigh, i.IndexLow, i.Created) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInformation
    {
        public uint Attributes;
        public long Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(nint file, out FileInformation information);

    [DllImport("kernel32", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string folder, out ulong free, nint total, nint totalFree);
}
