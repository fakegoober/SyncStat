using System;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using SyncStat.Textures;
using static SyncStat.Ui.Native;

namespace SyncStat.Ui;

/// <summary>
/// SyncStat's settings as a game window, opened by the cog in the main window's title bar. Laid out
/// like the game's System Configuration: groups under a heading and divider, checkbox labels as
/// sentences, notes starting with ※, and a Close button in a footer. Changes apply at once.
/// Every text here must fit <see cref="ContentWidth"/>; <see cref="Native"/> logs one that does not.
/// </summary>
internal sealed unsafe class SettingsAddon : NativeAddon
{
    public const float ContentWidth = 420;
    private const float Margin = 10;
    private const float Indent = Margin;
    private const float FooterTop = 396;
    /// <summary>Height below the title bar.</summary>
    public const float ContentHeight = FooterTop + 14 + RowHeight;

    private const string BackupNote = "Originals are copied here before they are replaced.";

    private readonly Plugin plugin;
    private readonly Action useImGui;

    private CheckboxNode? record, skipDuty, imGui, autoCompress, redraw;
    private NumericInputNode? interval;
    private TextButtonNode? useDefault;
    private TextNode? backupFolder, backupNote;
    private string defaultFolder = "";
    private string? shownFolder;
    private (string Text, int Level)? shownAnswer;

    public SettingsAddon(Plugin plugin, Action useImGui)
    {
        this.plugin = plugin;
        this.useImGui = useImGui;
    }

    protected override void OnSetup(AtkUnitBase* addon, Span<AtkValue> atkValueSpan)
    {
        var cfg = plugin.Configuration;
        var compressor = plugin.Compressor;
        var page = new ResNode { Position = ContentStartPosition, Size = new Vector2(ContentWidth, ContentHeight) };
        AddNode(page);

        Header(page, 0, 0, ContentWidth, "Recording");
        record = Check(page, Indent, 26, ContentWidth - Indent, "Record performance samples.", v => { cfg.Enabled = v; cfg.Save(); });
        skipDuty = Check(page, Indent, 54, ContentWidth - Indent, "Pause recording while in a duty.", v => { cfg.SkipInDuty = v; cfg.Save(); });
        Label(page, Indent, 82, 150, "Sample Interval", height: RowHeight, size: 14);
        interval = new NumericInputNode
        {
            Position = new Vector2(Indent + 160, 82),
            Size = new Vector2(100, RowHeight),
            Min = 1,
            Max = 60,
            Step = 1,
        };
        interval.AttachNode(page);
        interval.OnValueUpdate = v => { cfg.IntervalSeconds = v; cfg.Save(); };
        Line(page, Indent + 268, 82, 80, "seconds", height: RowHeight);
        Note(page, Indent, 112, ContentWidth - Indent, "Saved on this PC only, without player names.");

        Header(page, 0, 142, ContentWidth, "Display");
        imGui = Check(page, Indent, 168, ContentWidth - Indent, "Use the ImGui window instead.", v =>
        {
            if (v) useImGui();
        });
        imGui.TextTooltip = "Shows SyncStat in a plain plugin window instead of this game-style one.";
        Note(page, Indent, 198, ContentWidth - Indent, "To switch back, select Game Window in the ImGui window.");

        Header(page, 0, 230, ContentWidth, "Texture Compression");
        autoCompress = Check(page, Indent, 256, ContentWidth - Indent, "Compress new mods automatically.", compressor.SetAutomatic);
        autoCompress.TextTooltip = CompressText.AutomaticHelp;
        redraw = Check(page, Indent, 284, ContentWidth - Indent, "Redraw characters when done.", v =>
        {
            compressor.Settings.RedrawWhenDone = v;
            compressor.SaveSettings();
        });
        redraw.TextTooltip = "Penumbra reloads the changed mods after every run. The redraw puts the new textures on screen at once.";
        Label(page, Indent, 312, 180, "Backup Folder", height: RowHeight, size: 14).TextTooltip = CompressText.BackupHelp;
        Button(page, ContentWidth - 210, 312, 100, "Browse", plugin.BrowseBackupFolder).TextTooltip = "Choose the folder for original textures.";
        useDefault = Button(page, ContentWidth - 100, 312, 100, "Default", () => compressor.SetBackupFolder(""));
        backupFolder = Line(page, Indent, 344, ContentWidth - Indent);
        backupNote = Note(page, Indent, 364, ContentWidth - Indent, BackupNote);
        compressor.ForgetBackupAnswer();
        defaultFolder = compressor.DefaultBackupFolder();
        useDefault.TextTooltip = defaultFolder.Length > 0 ? $"Go back to {defaultFolder}." : "Go back to the default folder.";
        (shownFolder, shownAnswer) = (null, null);

        // Footer: divider, then one centred Close button (changes apply at once, so no Apply).
        new HorizontalLineNode { Position = new Vector2(0, FooterTop), Size = new Vector2(ContentWidth, 4) }.AttachNode(page);
        Button(page, (ContentWidth - 120) / 2, FooterTop + 14, 120, "Close", () => Plugin.Framework.RunOnTick(() =>
        {
            if (IsOpen) Close();
        }));

        SetWindowSize(new Vector2(ContentWidth + 2 * ContentStartPosition.X, ContentStartPosition.Y + ContentHeight + 16));
        Sync();
    }

    protected override void OnUpdate(AtkUnitBase* addon) => Sync();

    /// <summary>Shows the saved values (they can also change from the ImGui window).</summary>
    private void Sync()
    {
        var cfg = plugin.Configuration;
        if (record != null && record.IsChecked != cfg.Enabled) record.SetValueSilent(cfg.Enabled);
        if (skipDuty != null && skipDuty.IsChecked != cfg.SkipInDuty) skipDuty.SetValueSilent(cfg.SkipInDuty);
        if (imGui != null && imGui.IsChecked != !cfg.UseGameUi) imGui.SetValueSilent(!cfg.UseGameUi);
        if (autoCompress != null && autoCompress.IsChecked != cfg.Compress.Automatic) autoCompress.SetValueSilent(cfg.Compress.Automatic);
        if (redraw != null && redraw.IsChecked != cfg.Compress.RedrawWhenDone) redraw.SetValueSilent(cfg.Compress.RedrawWhenDone);
        var seconds = Math.Clamp(cfg.IntervalSeconds, 1, 60);
        if (interval != null && interval.Value != seconds) interval.SetValueSilent(seconds);
        ShowBackupFolder(cfg.Compress.BackupFolder, plugin.Compressor.BackupAnswer);
    }

    private void ShowBackupFolder(string folder, (string Text, int Level)? answer)
    {
        if (backupFolder != null && shownFolder != folder)
        {
            shownFolder = folder;
            var isDefault = folder.Length == 0;
            var path = !isDefault ? folder : defaultFolder.Length > 0 ? defaultFolder : "Next to the mod folder";
            var ending = isDefault ? " (default)" : "";
            SetText(backupFolder, Fitting(backupFolder, HostPath.Shorter(path).Select(p => p + ending).ToArray()), path);
            if (useDefault != null) useDefault.IsEnabled = !isDefault;
        }
        if (backupNote != null && shownAnswer != answer)
        {
            shownAnswer = answer;
            SetText(backupNote, "※" + (answer?.Text ?? BackupNote));
            backupNote.TextColor = answer is { Level: 2 } ? Red : Grey;
        }
    }

    protected override void OnFinalize(AtkUnitBase* addon)
    {
        record = skipDuty = imGui = autoCompress = redraw = null;
        interval = null;
        useDefault = null;
        backupFolder = backupNote = null;
        base.OnFinalize(addon);
    }
}
