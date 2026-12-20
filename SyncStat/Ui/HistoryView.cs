using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using static SyncStat.Ui.Native;

namespace SyncStat.Ui;

/// <summary>
/// The History page of the game-style window: the averages and extremes of everything SyncStat
/// has saved, over a period picked in a list, as a table, a chart over time, a table by area and a
/// chart of how much synced players cost. Nodes are made once in <see cref="Build"/>, the lists
/// filled there too (changing a live list crashed the game, docs/native-ui-atk.md);
/// <see cref="Refresh"/> only changes text, colours, sizes and visibility.
/// </summary>
internal sealed class HistoryView
{
    private const float Width = StatAddon.ContentWidth;
    private const float Margin = 10;
    private const float TabWidth = 120;
    private const float Top = 66;               // where the views start, under the tabs and the period
    private const float ChartWidth = Width - 2 * Margin;
    /// <summary>A sum-up older than this is made again while the page is shown.</summary>
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(60);

    private readonly History history;
    private readonly Dictionary<TextNode, (string, Vector4)> shown = new();

    private HistoryRange range = HistoryRange.Today;
    private int view, metric, playerMetric;
    private HistoryReport? drawn;
    private (Thresholds PlayerSync, Thresholds Lightless)? limits;

    private readonly ResNode?[] pages = new ResNode?[4];
    private TextNode? status;
    private NativeTable? averages, zones;
    private NativeChart? overTime, players;
    private readonly TextNode?[] playerLines = new TextNode?[5];

    public HistoryView(History history) => this.history = history;

    public void Build(ResNode page)
    {
        var bar = new TabBarNode { Position = Vector2.Zero, Size = new Vector2(HistoryText.ViewNames.Length * TabWidth, 24) };
        bar.AttachNode(page);
        for (var i = 0; i < HistoryText.ViewNames.Length; i++)
        {
            var index = i;
            bar.AddTab(HistoryText.ViewNames[i], () => ShowView(index));
        }

        Label(page, Margin, 34, 56, "Period");
        status = Line(page, 240, 34, Width - 240);

        for (var i = 0; i < pages.Length; i++)
        {
            pages[i] = new ResNode { Position = new Vector2(0, Top), Size = new Vector2(Width, StatAddon.PageHeight - Top) };
            pages[i]!.AttachNode(page);
        }

        // Averages
        averages = new NativeTable(pages[0]!, new Vector2(Margin, 0), HistoryText.AverageWidths, HistoryText.AverageHeaders, 10, HistoryText.AverageRight);
        Note(pages[0]!, Margin, 230, Width - 2 * Margin, HistoryText.RangeNote);
        Note(pages[0]!, Margin, 250, Width - 2 * Margin, HistoryText.FrameNote);
        Note(pages[0]!, Margin, 270, Width - 2 * Margin, HistoryText.PlayersNote);

        // Over Time
        Label(pages[1]!, Margin, 2, 56, "Show");
        overTime = new NativeChart(pages[1]!, new Vector2(Margin, 40), new Vector2(ChartWidth, 380), 60);
        Note(pages[1]!, Margin, 430, Width - 2 * Margin, HistoryText.ChartNote, height: 2 * LineHeight);

        // By Zone
        zones = new NativeTable(pages[2]!, new Vector2(Margin, 0), HistoryText.ZoneWidths, HistoryText.ZoneHeaders, 18, HistoryText.ZoneRight);
        Note(pages[2]!, Margin, zones.Height + 6, Width - 2 * Margin, HistoryText.ZoneNote);

        // Synced Players
        Label(pages[3]!, Margin, 2, 56, "Show");
        players = new NativeChart(pages[3]!, new Vector2(Margin, 40), new Vector2(ChartWidth, 300), HistoryText.PlayerBins);
        for (var i = 0; i < playerLines.Length; i++) playerLines[i] = Line(pages[3]!, Margin, 350 + i * LineHeight, Width - 2 * Margin);
        Note(pages[3]!, Margin, 350 + playerLines.Length * LineHeight + 6, Width - 2 * Margin, HistoryText.PlayersNote);

        // Lists last, so they open over everything else.
        AddList(pages[1]!, new Vector2(70, 0), 240, HistoryText.ChartMetrics.Select(m => m.Name).ToList(), metric, i =>
        {
            metric = i;
            drawn = null;
        });
        AddList(pages[3]!, new Vector2(70, 0), 240, HistoryText.PlayerMetricNames.ToList(), playerMetric, i =>
        {
            playerMetric = i;
            drawn = null;
        });
        AddList(page, new Vector2(70, 32), 160, HistoryText.RangeNames.ToList(), (int)range, i =>
        {
            range = (HistoryRange)i;
            drawn = null;
            history.Request(range);
        });

        bar.SelectTab(HistoryText.ViewNames[view]);
        ShowView(view);
        drawn = null;
    }

    private static void AddList(ResNode parent, Vector2 position, float width, List<string> options, int selected, Action<int> picked)
    {
        var list = new StringDropDownNode
        {
            Position = position,
            Size = new Vector2(width, 24),
            MaxListOptions = options.Count,
        };
        list.AttachNode(parent);
        // Filled here and never changed: KamiToolKit rebuilds a list's nodes when its options change.
        list.Options = options;
        list.SetValueSilent(options[selected]);
        list.OnOptionSelected = choice =>
        {
            var index = options.IndexOf(choice);
            // After the click is done, not inside it.
            if (index >= 0) Plugin.Framework.RunOnTick(() => picked(index));
        };
    }

    private void ShowView(int index)
    {
        view = index;
        for (var i = 0; i < pages.Length; i++)
            if (pages[i] is { } p) p.IsVisible = i == index;
    }

    public void Refresh()
    {
        var report = history.Last is { } last && last.Range == range ? last : null;
        if (!history.Busy && (report == null || DateTime.UtcNow - history.LastRequest > Stale)) history.Request(range);
        Set(status, HistoryText.Status(history, report), history.Error != null ? Red : Grey);
        if (report == null || ReferenceEquals(report, drawn)) return;
        drawn = report;

        averages?.SetData(HistoryText.Averages(report));
        zones?.SetData(HistoryText.Zones(report));
        overTime?.SetData(HistoryText.OverTime(report, HistoryText.ChartMetrics[metric].Metric));

        var triangles = playerMetric == 1;
        players?.SetData(HistoryText.Players(report, triangles));
        limits ??= (Thresholds.Load("MareSempiterne"), Thresholds.Load("LightlessSync"));
        var lines = HistoryText.PlayerLines(report, triangles, limits.Value.PlayerSync, limits.Value.Lightless);
        for (var i = 0; i < playerLines.Length; i++) Set(playerLines[i], i < lines.Count ? lines[i].Text : "", Value);
    }

    /// <summary>The window is gone: forget its nodes.</summary>
    public void Clear()
    {
        shown.Clear();
        Array.Clear(pages);
        Array.Clear(playerLines);
        status = null;
        averages = zones = null;
        overTime = players = null;
        drawn = null;
        limits = null;
    }

    private void Set(TextNode? node, string text, Vector4 color)
    {
        if (node == null) return;
        if (shown.TryGetValue(node, out var last) && last.Item1 == text && last.Item2 == color) return;
        shown[node] = (text, color);
        SetText(node, text);
        node.TextColor = color;
    }
}
