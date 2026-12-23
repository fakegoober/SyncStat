using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using KamiToolKit;
using SyncStat.Textures;
using SyncStat.Ui;
using SyncStat.Windows;

namespace SyncStat;

public sealed class Plugin : IAsyncDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static INotificationManager Notifications { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    // the game has three flags for it, one alone misses some duties
    internal static bool InDuty => Condition.Any(ConditionFlag.BoundByDuty, ConditionFlag.BoundByDuty56, ConditionFlag.BoundByDuty95);

    private const string CommandName = "/syncstat";

    public Configuration Configuration { get; private set; } = null!;
    public SampleWriter Writer { get; private set; } = null!;
    public Sampler Sampler { get; private set; } = null!;
    public PenumbraIpc Penumbra { get; private set; } = null!;
    public DuplicateGuard Guard { get; private set; } = null!;
    public SelfAnalyzer Self { get; private set; } = null!;
    public TextureCompressor Compressor { get; private set; } = null!;
    public History History { get; private set; } = null!;

    public readonly WindowSystem WindowSystem = new("SyncStat");
    private MainWindow MainWindow { get; set; } = null!;
    private StatAddon? gameWindow;
    private SettingsAddon? settingsWindow;
    private readonly FileDialogManager folderDialog = new();
    private bool gameUi;
    private volatile bool disposed;

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        // The game-style windows break when the game's own UI changes. Everything else,
        // the ImGui window included, works without them.
        try
        {
            await KamiToolKitLibrary.InitializeAsync(PluginInterface, "SyncStat");
            gameUi = true;
        }
        catch (System.Exception ex)
        {
            Log.Warning(ex, "The game-style window is not available; using the ImGui window.");
        }

        MigrateFromSyncPerfProbe();
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Configuration.EnsureSalt();

        Writer = new SampleWriter(Path.Combine(PluginInterface.ConfigDirectory.FullName, "samples"));
        History = new History(Writer.Directory, Sampler.AreaName);
        Sampler = new Sampler(Configuration, Writer);
        Penumbra = new PenumbraIpc();
        Guard = new DuplicateGuard(Configuration, (Bindings.PlayerSyncSource)Sampler.Sources[0], (Bindings.LightlessSource)Sampler.Sources[1],
                                   Writer, Sampler.Key);
        Self = new SelfAnalyzer(Penumbra, Configuration.Compress);
        Compressor = new TextureCompressor(Configuration.Compress, Configuration.Save, Penumbra);
        Self.Completed += OnSelfReport;
        Framework.Update += OnFrameworkUpdate;

        MainWindow = new MainWindow(this, () => SetGameUi(true));
        WindowSystem.AddWindow(MainWindow);
        if (gameUi)
        {
            try
            {
                gameWindow = new StatAddon(this, OpenSettings)
                {
                    InternalName = "SyncStatWindow",
                    Title = "SyncStat",
                    Subtitle = "",
                    Size = new System.Numerics.Vector2(StatAddon.ContentWidth + 16, 660),
                };
                settingsWindow = new SettingsAddon(this, () => SetGameUi(false))
                {
                    InternalName = "SyncStatSettings",
                    Title = "SyncStat Settings",
                    Subtitle = "",
                    Size = new System.Numerics.Vector2(SettingsAddon.ContentWidth + 16, SettingsAddon.ContentHeight + 56),
                };
            }
            catch (System.Exception ex)
            {
                Log.Warning(ex, "The game-style window could not be made; using the ImGui window.");
                gameWindow = null;
                settingsWindow = null;
            }
        }

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Opens SyncStat. \"/syncstat compress\" compresses the uncompressed textures of all mods, or of one with its folder name after it. \"/syncstat undo\" and a folder name, or all, puts the originals back.",
        });

        // Desktop, Documents and the drives are there by themselves; in Wine, the Linux home folder is not.
        if (HostPath.Home is { } home) folderDialog.CustomSideBarItems.Add(("Home", home, FontAwesomeIcon.Home, 0));
        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.Draw += folderDialog.Draw;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        PluginInterface.UiBuilder.OpenConfigUi += OpenSettings;
#if CHECK_TEXT
        _ = CheckText();
#endif
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        Framework.Update -= OnFrameworkUpdate;
        if (Self != null) Self.Completed -= OnSelfReport;
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.Draw -= folderDialog.Draw;
        folderDialog.Reset();
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenSettings;
        CommandManager.RemoveHandler(CommandName);

        WindowSystem.RemoveAllWindows();
        // A load that failed part-way leaves some of these unset.
        if (gameWindow != null) await gameWindow.DisposeAsync();
        if (settingsWindow != null) await settingsWindow.DisposeAsync();
        if (gameUi) await KamiToolKitLibrary.DisposeAsync();
        if (Compressor != null) await Compressor.DisposeAsync();
        Sampler?.Dispose();
        Writer?.Dispose();
    }

    /// <summary>
    /// The plugin used to be called SyncPerfProbe. On first load as SyncStat, copy its settings
    /// (incl. the salt, so player keys stay comparable) and its samples. The old files are left alone.
    /// </summary>
    private static void MigrateFromSyncPerfProbe()
    {
        try
        {
            var configs = PluginInterface.ConfigFile.Directory!.FullName;
            var oldConfig = Path.Combine(configs, "SyncPerfProbe.json");
            if (!PluginInterface.ConfigFile.Exists && File.Exists(oldConfig))
            {
                var text = File.ReadAllText(oldConfig).Replace("SyncPerfProbe.Configuration, SyncPerfProbe", "SyncStat.Configuration, SyncStat");
                File.WriteAllText(PluginInterface.ConfigFile.FullName, text);
                Log.Info("Copied settings from SyncPerfProbe.");
            }

            var oldSamples = Path.Combine(configs, "SyncPerfProbe", "samples");
            if (Directory.Exists(oldSamples))
            {
                var newSamples = Path.Combine(PluginInterface.ConfigDirectory.FullName, "samples");
                Directory.CreateDirectory(newSamples);
                var copied = 0;
                foreach (var f in Directory.GetFiles(oldSamples, "*.jsonl"))
                {
                    var dest = Path.Combine(newSamples, Path.GetFileName(f));
                    if (File.Exists(dest)) continue;
                    File.Copy(f, dest);
                    copied++;
                }
                if (copied > 0) Log.Info($"Copied {copied} sample files from SyncPerfProbe.");
            }
        }
        catch (System.Exception ex)
        {
            Log.Warning(ex, "Could not copy SyncPerfProbe settings/samples");
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var now = System.DateTime.UtcNow;
        try
        {
            Guard.Tick(now);
            Self.Tick(now);
            Compressor.Tick(now);
        }
        catch (System.Exception ex)
        {
            Log.Error(ex, "SyncStat update failed");
        }
    }

    private (long, long, long)? lastSelf;

    /// <summary>Your own totals go into the samples whenever they change (no names, it's you).</summary>
    private void OnSelfReport(SelfReport r)
    {
        var sig = (r.Vram, r.TrisAll, r.TrisDrawn);
        if (!Configuration.Enabled || lastSelf == sig) return;
        lastSelf = sig;
        Writer.Write(new
        {
            t = "self", ts = r.At, vram = r.Vram, trisAll = r.TrisAll, trisDrawn = r.TrisDrawn,
            vanillaTris = r.VanillaTris, bc7Save = r.SaveAsBc7,
            tex = r.Files.Count(f => f.Modded && f.Ext == "tex"), mdl = r.Files.Count(f => f.Modded && f.Ext == "mdl"),
            mods = r.Mods.Count,
        });
    }

    private void OnCommand(string command, string args)
    {
        args = args.Trim();
        if (args.Equals("compress", System.StringComparison.OrdinalIgnoreCase))
            Later(() => Compressor.CompressAll(announce: true));
        else if (args.StartsWith("compress ", System.StringComparison.OrdinalIgnoreCase))
            Later(() => Compressor.Compress(args[9..].Trim().Trim('"')));
        else if (args.StartsWith("undo ", System.StringComparison.OrdinalIgnoreCase))
            Later(() => Compressor.Undo(args[5..].Trim().Trim('"')));
        else ToggleMainUi();
    }

    /// <summary>Opens or closes whichever window the current UI mode uses. Runs on the next framework tick.</summary>
    public void ToggleMainUi() => Later(() =>
    {
        if (Configuration.UseGameUi && gameWindow != null) gameWindow.Toggle();
        else MainWindow.Toggle();
    });

    /// <summary>
    /// Opens the settings: the game-style Settings window, or the ImGui window (whose Overview tab has
    /// the settings) when the ImGui style is chosen.
    /// </summary>
    public void OpenSettings() => Later(() =>
    {
        if (Configuration.UseGameUi && settingsWindow != null)
        {
            if (!settingsWindow.IsOpen) settingsWindow.Open();
        }
        else MainWindow.IsOpen = true;
    });

    /// <summary>
    /// Opens Dalamud's folder dialog for the backup folder, at the folder in use or the nearest one
    /// above it. A path can be typed there too, and in Wine that may be a Linux one.
    /// </summary>
    public void BrowseBackupFolder()
    {
        var set = Configuration.Compress.BackupFolder;
        var start = HostPath.ToWindows(set.Length > 0 ? set : Compressor.DefaultBackupFolder());
        while (start.Length > 0 && !Directory.Exists(start)) start = Path.GetDirectoryName(start) ?? "";
        folderDialog.OpenFolderDialog("Choose Backup Folder", (chosen, folder) =>
        {
            if (chosen && folder.Length > 0) Later(() => Compressor.SetBackupFolder(folder));
        }, start.Length > 0 ? start : HostPath.Home);
    }

    /// <summary>Switch between the game-style window and the ImGui window, keeping it open.</summary>
    private void SetGameUi(bool game) => Later(() =>
    {
        if (game && gameWindow == null) return;
        Configuration.UseGameUi = game;
        Configuration.Save();
        if (game)
        {
            MainWindow.IsOpen = false;
            if (gameWindow is { IsOpen: false }) gameWindow.Open();
        }
        else
        {
            if (gameWindow is { IsOpen: true }) gameWindow.Close();
            if (settingsWindow is { IsOpen: true }) settingsWindow.Close();
            MainWindow.IsOpen = true;
        }
    });

#if CHECK_TEXT
    /// <summary>
    /// Opens the game-style windows for a moment so that every fixed text is measured, then closes
    /// them. Only in builds with -p:CheckText=true.
    /// </summary>
    private async Task CheckText()
    {
        await Task.Delay(4000);
        Later(() =>
        {
            if (Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat] || InDuty)
            {
                Log.Warning("Text check skipped: in combat or a duty.");
                return;
            }
            gameWindow?.Open();
            settingsWindow?.Open();
        });
        await Task.Delay(2500);
        Later(() =>
        {
            gameWindow?.Close();
            settingsWindow?.Close();
            Log.Info("Text check done.");
        });
    }
#endif

    private void Later(System.Action action) => Framework.RunOnTick(() =>
    {
        if (!disposed) action();
    });
}
