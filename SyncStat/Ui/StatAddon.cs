using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using static SyncStat.Ui.Native;

namespace SyncStat.Ui;

/// <summary>
/// SyncStat as a game window (KamiToolKit native addon): the game's frame, fonts, theme, Esc to
/// close. Same content as the ImGui window. All nodes are made in OnSetup; OnUpdate only changes
/// text, colours, progress and visibility, twice a second. Settings are in <see cref="SettingsAddon"/>,
/// opened by the cog in the title bar. Sizes, colours and wording follow docs/ffxiv-ui-style.md.
/// </summary>
internal sealed unsafe class StatAddon : NativeAddon
{
    public const float ContentWidth = 600;
    private const float Margin = 10;
    private const float PageTop = 32;
    public const float PageHeight = 560;
    // Five tabs across the window; "Your Character" needs 90 of the 94 px a 120 px tab leaves.
    private const float TabWidth = 120;
    // Readings: cream label on the left, value to its right.
    private const float LabelWidth = 150;
    private const float ValueX = Margin + LabelWidth;

    private readonly Plugin plugin;
    private readonly Action openSettings;
    private readonly Dictionary<TextNode, (string, Vector4)> shown = new();

    /// <summary>One top tab: its label, how to build its page and how to refresh it while shown.</summary>
    private sealed record Tab(string Name, Action<ResNode> Build, Action Refresh)
    {
        public ResNode? Page { get; set; }
    }

    private readonly List<Tab> tabs;
    private readonly CompressView compressView;
    private readonly HistoryView historyView;
    private int tab;
    private Views.SelfView selfView = Views.SelfView.Items;
    private DateTime nextRefresh;

    // Overview
    private TextNode? overviewStatus, gpuText, charactersText, loadText, psText, llText, areaText, focusText;
    private ProgressBarNode? gpuBar;
    private NativeTable? liveTable;

    // Duplicates
    private CheckboxNode? dupToggle;
    private TextNode? dupStatus, dupCount;
    private NativeTable? managedTable, dupTable;

    // Your Character
    private TextNode? meStatus, hiddenLine, vanillaLine, bc7Line, nearbyLine;
    // Per reading: value, bar, and the share of PlayerSync's and Lightless's own limits.
    private readonly (TextNode? Value, ProgressBarNode? Bar, TextNode? PlayerSync, TextNode? Lightless)[] meters
        = new (TextNode?, ProgressBarNode?, TextNode?, TextNode?)[3];
    private NativeTable? meTable;

    public StatAddon(Plugin plugin, Action openSettings)
    {
        this.plugin = plugin;
        this.openSettings = openSettings;
        compressView = new CompressView(plugin.Compressor);
        historyView = new HistoryView(plugin.History);
        tabs =
        [
            new Tab("Overview", BuildOverview, RefreshOverview),
            new Tab("Duplicates", BuildDuplicates, RefreshDuplicates),
            new Tab("Your Character", BuildSelf, RefreshSelf),
            new Tab("Compress", compressView.Build, compressView.Refresh),
            new Tab("History", historyView.Build, historyView.Refresh),
        ];
    }

    private bool OnSelfTab => tabs[tab].Name == "Your Character";

    protected override void OnSetup(AtkUnitBase* addon, Span<AtkValue> atkValueSpan)
    {
        var origin = ContentStartPosition;

        // The game's settings cog in the title bar.
        if (WindowNode is KamiToolKit.UI.Nodes.Components.WindowNode window)
        {
            window.ShowConfigButton = true;
            window.ConfigurationButtonNode.TextTooltip = "Settings";
            window.ConfigurationButtonNode.OnClick = openSettings;
            // The cog sprite sits 4 px higher in its 16 px box than the cross in the close button's
            // 28 px box; move it down so both line up.
            window.ConfigurationButtonNode.Y = 12;
        }

        foreach (var t in tabs)
        {
            t.Page = new ResNode { Position = origin + new Vector2(0, PageTop), Size = new Vector2(ContentWidth, PageHeight) };
            AddNode(t.Page);
            t.Build(t.Page);
        }

        var bar = new TabBarNode { Position = origin, Size = new Vector2(tabs.Count * TabWidth, 24) };
        AddNode(bar);
        for (var i = 0; i < tabs.Count; i++)
        {
            var index = i;
            bar.AddTab(tabs[i].Name, () => ShowTab(index));
        }

        SetWindowSize(new Vector2(ContentWidth + 2 * origin.X, origin.Y + PageTop + PageHeight + 16));
        tab = Math.Clamp(tab, 0, tabs.Count - 1);
        ShowTab(tab);
        bar.SelectTab(tabs[tab].Name);
        nextRefresh = DateTime.MinValue;
    }

    protected override void OnUpdate(AtkUnitBase* addon)
    {
        plugin.Self.AutoRefresh = OnSelfTab;
        var now = DateTime.UtcNow;
        if (now < nextRefresh) return;
        nextRefresh = now + TimeSpan.FromMilliseconds(500);
        try
        {
            tabs[tab].Refresh();
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "SyncStat window refresh failed");
        }
    }

    protected override void OnHide(AtkUnitBase* addon) => plugin.Self.AutoRefresh = false;

    protected override void OnFinalize(AtkUnitBase* addon)
    {
        plugin.Self.AutoRefresh = false;
        shown.Clear();
        foreach (var t in tabs) t.Page = null;
        dupToggle = null;
        overviewStatus = gpuText = charactersText = loadText = psText = llText = areaText = focusText = null;
        dupStatus = dupCount = meStatus = hiddenLine = vanillaLine = bc7Line = nearbyLine = null;
        gpuBar = null;
        liveTable = managedTable = dupTable = meTable = null;
        compressView.Clear();
        historyView.Clear();
        Array.Clear(meters);
        base.OnFinalize(addon);
    }

    private void ShowTab(int index)
    {
        tab = index;
        for (var i = 0; i < tabs.Count; i++)
            if (tabs[i].Page is { } page) page.IsVisible = i == index;
        nextRefresh = DateTime.MinValue;
    }

    // ------------------------------------------------------------------ building

    /// <summary>A cream label and a value line on the same row; returns the value.</summary>
    private static TextNode Reading(NodeBase page, float y, string label, float valueWidth = ContentWidth - ValueX)
    {
        Label(page, Margin, y, LabelWidth - 6, label);
        return Line(page, ValueX, y, valueWidth);
    }

    private void BuildOverview(ResNode page)
    {
        overviewStatus = Line(page, Margin, 0, ContentWidth - Margin - 138, height: RowHeight);
        Button(page, ContentWidth - 128, 0, 128, "Sample Now", plugin.Sampler.SampleNow).TextTooltip = "Take a sample right away.";

        Header(page, 0, 36, ContentWidth, "Current Readings");
        gpuText = Reading(page, 62, "Game VRAM", 300);
        gpuBar = Bar(page, ValueX + 310, 62, ContentWidth - ValueX - 310);
        charactersText = Reading(page, 82, "Synced Characters");
        loadText = Reading(page, 102, "Their Load");
        psText = Reading(page, 122, "PlayerSync");
        llText = Reading(page, 142, "Lightless");
        areaText = Reading(page, 162, "Area");
        focusText = Reading(page, 182, "Game Window Active");

        Header(page, 0, 210, ContentWidth, "Synced Players Nearby");
        Note(page, Margin, 232, ContentWidth - Margin, "Player names are shown here only. They are never saved.");
        liveTable = new NativeTable(page, new Vector2(Margin, 254), [80, 156, 56, 96, 104, 98],
            ["Plugin", "Player", "MiB", "Downscaled", "Triangles", "Status"], 12, [false, false, true, true, true, false]);
    }

    private void BuildDuplicates(ResNode page)
    {
        var cfg = plugin.Configuration;
        dupToggle = Check(page, Margin, 0, ContentWidth - Margin, "Pause players synced by both plugins in Lightless.",
            v => { cfg.PauseDuplicatesInLightless = v; cfg.Save(); });
        Line(page, Margin, 30, ContentWidth - 2 * Margin, multiLine: true, height: 56, text:
            "When a player nearby is synced by both PlayerSync and Lightless, SyncStat pauses them in Lightless for " +
            "30 minutes so only PlayerSync syncs them. The pause is renewed for as long as PlayerSync keeps syncing them.");
        Note(page, Margin, 86, ContentWidth - 2 * Margin, height: 32, text:
            "If PlayerSync stops syncing them, Lightless resumes within 2 minutes. Anyone you resume yourself is left alone. " +
            "Other players can see a Lightless pause.");

        dupStatus = Reading(page, 120, "Current Status");
        dupCount = Reading(page, 140, "This Session");

        // Rows with a Resume button are button height (28), so this table shows 5 rows.
        Header(page, 0, 166, ContentWidth, "Paused by SyncStat");
        managedTable = new NativeTable(page, new Vector2(Margin, 192), [172, 100, 118, 70],
            ["Player", "Paused", "Time Remaining", "Renewals"], 5, [false, false, false, true], buttonLabel: "Resume", buttonWidth: 120)
        {
            OnButton = uid => plugin.Guard.ResumeNow(uid),
        };

        Header(page, 0, 384, ContentWidth, "Synced by Both Plugins Nearby");
        dupTable = new NativeTable(page, new Vector2(Margin, 410), [250, 340], ["Player", "Status"], 5);
    }

    private void BuildSelf(ResNode page)
    {
        Button(page, Margin, 0, 128, "Analyse Now", plugin.Self.Request).TextTooltip = "Count your modded files again right away.";
        meStatus = Line(page, Margin + 138, 0, ContentWidth - Margin - 138, height: RowHeight);

        Header(page, 0, 36, ContentWidth, "How Sync Plugins See You");
        // Column headers for the two limit columns.
        const string limitTip = "How close you are to the auto-pause limit you set in that plugin.";
        var psHead = Line(page, ValueX + 240, 62, 96, "PlayerSync");
        var llHead = Line(page, ValueX + 340, 62, 100, "Lightless");
        foreach (var head in new[] { psHead, llHead })
        {
            head.TextColor = ColumnHeader;
            head.TextTooltip = limitTip;
        }
        string[] labels = ["VRAM", "Triangles (All)", "Triangles (Shown)"];
        string[] tips =
        [
            "Video memory your modded textures use. Both plugins count this.",
            "Every triangle in your modded models, including parts your mod options hide. PlayerSync counts this.",
            "Only the triangles that are shown. Lightless counts this.",
        ];
        for (var i = 0; i < 3; i++)
        {
            var y = 82 + i * LineHeight;
            Label(page, Margin, y, LabelWidth - 6, labels[i]).TextTooltip = tips[i];
            var value = Line(page, ValueX, y, 90);
            value.AlignmentType = AlignmentType.Right;
            meters[i] = (value, Bar(page, ValueX + 100, y, 130), Line(page, ValueX + 240, y, 96), Line(page, ValueX + 340, y, 100));
        }
        hiddenLine = Line(page, Margin, 146, ContentWidth - Margin);
        vanillaLine = Line(page, Margin, 166, ContentWidth - Margin);
        bc7Line = Line(page, Margin, 186, ContentWidth - Margin);
        nearbyLine = Line(page, Margin, 206, ContentWidth - Margin);

        var sub = new TabBarNode { Position = new Vector2(0, 230), Size = new Vector2(4 * TabWidth, 24) };
        sub.AttachNode(page);
        sub.AddTab("By Item", () => SetSelfView(Views.SelfView.Items));
        sub.AddTab("By Mod", () => SetSelfView(Views.SelfView.Mods));
        sub.AddTab("Textures", () => SetSelfView(Views.SelfView.Textures));
        sub.AddTab("Models", () => SetSelfView(Views.SelfView.Models));
        sub.SelectTab(selfView switch
        {
            Views.SelfView.Mods => "By Mod",
            Views.SelfView.Textures => "Textures",
            Views.SelfView.Models => "Models",
            _ => "By Item",
        });

        var columns = Views.SelfColumns[selfView];
        meTable = new NativeTable(page, new Vector2(Margin, 262), columns.Widths, columns.Headers, 12, columns.Right);
    }

    private void SetSelfView(Views.SelfView view)
    {
        selfView = view;
        meTable?.ResetPage();
        meTable?.SetColumns(Views.SelfColumns[view]);
        nextRefresh = DateTime.MinValue;
    }

    // ------------------------------------------------------------------ refreshing

    /// <summary>
    /// Sets a line's text and colour. Text that does not fit ends in "…" and shows in full on hover,
    /// unless <paramref name="tooltip"/> gives the hover text.
    /// </summary>
    private void Set(TextNode? node, string text, Vector4? color = null, string? tooltip = null)
    {
        if (node == null) return;
        var c = color ?? Value;
        var key = tooltip == null ? text : text + "\0" + tooltip;
        if (shown.TryGetValue(node, out var last) && last.Item1 == key && last.Item2 == c) return;
        shown[node] = (key, c);
        SetText(node, text, tooltip);
        node.TextColor = c;
    }

    private void RefreshOverview()
    {
        var s = plugin.Sampler;
        var w = plugin.Writer;
        if (w.LastError != null)
            Set(overviewStatus, $"Unable to save samples: {w.LastError}", Red);
        else if (s.SkipReason != null)
            Set(overviewStatus, s.SkipReason, plugin.Configuration.Enabled ? Orange : Grey);
        else if (s.LastSampleUtc != default)
            Set(overviewStatus, $"Recording. Last sample {Views.Ago(DateTime.UtcNow - s.LastSampleUtc)}. {Number(w.LinesWritten)} entries saved this session.");
        else
            Set(overviewStatus, "Recording. No sample taken yet.", Grey);

        if (s.LastGpu is { } g)
        {
            var spill = g.NonLocalUsed > 0 ? $" ({Views.MiB((long)g.NonLocalUsed)} MiB in RAM)" : "";
            var share = g.LocalBudget > 0 ? (float)g.LocalUsed / g.LocalBudget : 0;
            Set(gpuText, $"{Views.MiB((long)g.LocalUsed)} / {Views.MiB((long)g.LocalBudget)} MiB{spill}", share > 0.9f ? Orange : Value);
            if (gpuBar != null)
            {
                gpuBar.Progress = Math.Clamp(share, 0, 1);
                gpuBar.BarColor = share > 0.9f ? Red : share > 0.75f ? Orange : Green;
            }
        }
        else
        {
            Set(gpuText, $"Unavailable. {s.GpuError ?? "No reading yet."}", Grey);
            if (gpuBar != null) gpuBar.Progress = 0;
        }

        if (s.LastCombined is { } c)
        {
            Set(charactersText, $"{Number(c.Characters)} ({Number(c.InBoth)} synced by both plugins)");
            Set(loadText, $"{Views.MiB(c.VramBytes)} MiB VRAM (estimated), {Views.Tris(c.Tris)} triangles");
        }
        else
        {
            Set(charactersText, "No data yet.", Grey);
            Set(loadText, "No data yet.", Grey);
        }

        var lines = new[] { psText, llText };
        for (var i = 0; i < s.Sources.Length && i < 2; i++)
        {
            var src = s.Sources[i];
            if (!src.Bound)
            {
                Set(lines[i], src.Status, Orange);
                continue;
            }
            if (!s.LastTotals.TryGetValue(src.Key, out var t))
            {
                Set(lines[i], src.Status, Green);
                continue;
            }
            var downscaled = i == 1 ? $" ({Views.MiB(t.EffectiveVramBytes)} downscaled)" : "";
            string Load(string extra) => $"{Number(t.Visible)} shown, {Number(t.Paused)} paused, {Views.MiB(t.VramBytes)} MiB{extra}, {Views.Tris(t.Tris)} triangles";
            // In a crowd the figures get long; the downscaled one then moves to the hover text.
            var text = lines[i] is { } line ? Fitting(line, [Load(downscaled), Load("")]) : "";
            Set(lines[i], text, tooltip: (text == Load(downscaled) ? "" : Load(downscaled) + "\n") + $"{src.Status} Version {src.LoadedVersion}.");
        }

        Set(areaText, string.IsNullOrEmpty(s.LastZone) ? "Unknown." : s.LastZone);
        Set(focusText, $"{s.LastFocus * 100:F0}% of the last interval", Grey);

        liveTable?.SetData(Views.LivePairs(s));
    }

    private void RefreshDuplicates()
    {
        var cfg = plugin.Configuration;
        var g = plugin.Guard;
        if (dupToggle != null && dupToggle.IsChecked != cfg.PauseDuplicatesInLightless) dupToggle.SetValueSilent(cfg.PauseDuplicatesInLightless);
        if (dupToggle != null && dupToggle.IsEnabled == g.LeftToSyncHook) dupToggle.IsEnabled = !g.LeftToSyncHook;
        Set(dupStatus, g.Status, g.LeftToSyncHook || cfg.PauseDuplicatesInLightless ? Green : Orange);
        var parts = new List<string> { $"{Number(g.PausedThisSession)} paused" };
        if (g.UserResumed.Count > 0) parts.Add($"{Number(g.UserResumed.Count)} resumed by you and left alone");
        Set(dupCount, string.Join(", ", parts) + ".");
        managedTable?.SetData(Views.Managed(g));
        dupTable?.SetData(Views.Duplicates(g));
    }

    private void RefreshSelf()
    {
        var self = plugin.Self;
        var unread = self.Last is { Errors: > 0 } last ? $" {Number(last.Errors)} files could not be read." : "";
        Set(meStatus, self.Error ?? (self.Busy ? "Analysing…" : "Updates every 15 sec. on this tab." + unread),
            self.Error != null ? Red : Grey,
            tooltip: unread.Length > 0 ? "Hover a row in the Textures or Models view to see which file and why." : null);
        if (self.Last is not { } r)
        {
            meTable?.SetData([]);
            return;
        }

        var texts = new[] { $"{Views.MiB(r.Vram)} MiB", Views.Tris(r.TrisAll), Views.Tris(r.TrisDrawn) };
        var values = new[] { r.Vram, r.TrisAll, r.TrisDrawn };
        // Which plugin counts which reading: VRAM both, all triangles PlayerSync, shown triangles Lightless.
        var counts = new[] { (true, true), (true, false), (false, true) };
        for (var i = 0; i < 3; i++)
        {
            var vram = i == 0;
            var (psCounts, llCounts) = counts[i];
            var ps = psCounts ? Views.Limit(values[i], vram, r.PlayerSync) : ("Not Counted", 0, 0L);
            var ll = llCounts ? Views.Limit(values[i], vram, r.Lightless) : ("Not Counted", 0, 0L);
            var level = Math.Max(ps.Item2, ll.Item2);
            var color = level == 2 ? Red : level == 1 ? Orange : Green;
            Set(meters[i].Value, texts[i], color);
            Set(meters[i].PlayerSync, ps.Item1, ps.Item2 == 2 ? Red : ps.Item2 == 1 ? Orange : psCounts ? Value : Grey);
            Set(meters[i].Lightless, ll.Item1, ll.Item2 == 2 ? Red : ll.Item2 == 1 ? Orange : llCounts ? Value : Grey);

            // The bar shows the closest limit.
            var pauses = new[] { ps.Item3, ll.Item3 }.Where(p => p > 0).ToList();
            if (meters[i].Bar is { } bar)
            {
                bar.Progress = pauses.Count > 0 ? (float)Math.Min(1.0, (double)values[i] / pauses.Min()) : 0f;
                bar.BarColor = color;
            }
        }

        var hidden = r.TrisAll - r.TrisDrawn;
        Set(hiddenLine, hidden > 0
            ? $"{Views.Tris(hidden)} triangles are in parts your mod options hide. PlayerSync still counts them."
            : "No hidden parts.", Grey);
        Set(vanillaLine, $"Unmodded models: {Views.Tris(r.VanillaTris)} triangles. Sync plugins do not count these.", Grey);
        Set(bc7Line, r.SaveAsBc7 > 0
            ? $"Uncompressed textures: saving them as BC7 would free {Views.MiB(r.SaveAsBc7)} MiB."
            : r.KeptForQuality > 0 ? $"Your textures are compressed, except {Number(r.KeptForQuality)} kept uncompressed for quality."
            : "All your textures are compressed.", r.SaveAsBc7 > 0 ? Orange : Grey);

        var nearby = new Dictionary<long, long>();
        foreach (var list in plugin.Sampler.LastReadings.Values)
        {
            foreach (var p in list)
            {
                if (!p.Visible || p.Paused || p.VramBytes < 0 || p.Address == 0) continue;
                nearby[p.Address] = Math.Max(nearby.GetValueOrDefault(p.Address), p.VramBytes);
            }
        }
        if (nearby.Count >= 5)
        {
            var sorted = nearby.Values.OrderBy(v => v).ToList();
            var more = sorted.Count(v => v < r.Vram) * 100 / sorted.Count;
            Set(nearbyLine, $"You use more VRAM than {more}% of the {Number(sorted.Count)} synced players nearby (median {Views.MiB(sorted[sorted.Count / 2])} MiB).", Grey);
        }
        else Set(nearbyLine, "Not enough synced players nearby to compare.", Grey);

        meTable?.SetData(Views.Self(r, selfView));
    }
}
