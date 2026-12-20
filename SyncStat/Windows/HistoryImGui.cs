using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using SyncStat.Ui;

namespace SyncStat.Windows;

/// <summary>The History tab of the ImGui window: the same views as the game-style window.</summary>
internal sealed class HistoryImGui
{
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(60);
    private static readonly Vector4 Red = new(1, 0.4f, 0.4f, 1);

    private readonly History history;
    private HistoryRange range = HistoryRange.Today;
    private int metric, playerMetric;
    private (Thresholds PlayerSync, Thresholds Lightless)? limits;

    public HistoryImGui(History history) => this.history = history;

    public void Draw()
    {
        var report = history.Last is { } last && last.Range == range ? last : null;
        if (!history.Busy && (report == null || DateTime.UtcNow - history.LastRequest > Stale)) history.Request(range);

        var r = (int)range;
        ImGui.SetNextItemWidth(160);
        if (ImGui.Combo("Period", ref r, HistoryText.RangeNames, HistoryText.RangeNames.Length))
        {
            range = (HistoryRange)r;
            history.Request(range);
            report = null;
        }
        ImGui.SameLine();
        if (history.Error != null) ImGui.TextColored(Red, HistoryText.Status(history, report));
        else ImGui.TextDisabled(HistoryText.Status(history, report));
        if (report == null) return;

        using var bar = ImRaii.TabBar("history");
        if (!bar.Success) return;
        using (var t = ImRaii.TabItem(HistoryText.ViewNames[0]))
            if (t.Success) DrawAverages(report);
        using (var t = ImRaii.TabItem(HistoryText.ViewNames[1]))
            if (t.Success) DrawOverTime(report);
        using (var t = ImRaii.TabItem(HistoryText.ViewNames[2]))
            if (t.Success) DrawZones(report);
        using (var t = ImRaii.TabItem(HistoryText.ViewNames[3]))
            if (t.Success) DrawPlayers(report);
    }

    private static void DrawAverages(HistoryReport report)
    {
        Table("averages", HistoryText.AverageHeaders, HistoryText.AverageRight, HistoryText.Averages(report), new Vector2(0, 0));
        ImGui.TextDisabled(HistoryText.RangeNote);
        ImGui.TextDisabled(HistoryText.FrameNote);
        ImGui.TextDisabled(HistoryText.PlayersNote);
    }

    private void DrawOverTime(HistoryReport report)
    {
        var names = HistoryText.ChartMetrics.Select(m => m.Name).ToArray();
        ImGui.SetNextItemWidth(240);
        ImGui.Combo("Show", ref metric, names, names.Length);
        var height = Math.Max(160, ImGui.GetContentRegionAvail().Y - 2 * ImGui.GetTextLineHeightWithSpacing());
        Chart(HistoryText.OverTime(report, HistoryText.ChartMetrics[metric].Metric), height);
        ImGui.TextDisabled(HistoryText.ChartNote);
    }

    private static void DrawZones(HistoryReport report)
    {
        ImGui.TextDisabled(HistoryText.ZoneNote);
        Table("zones", HistoryText.ZoneHeaders, HistoryText.ZoneRight, HistoryText.Zones(report), new Vector2(0, -1));
    }

    private void DrawPlayers(HistoryReport report)
    {
        ImGui.SetNextItemWidth(240);
        ImGui.Combo("Show", ref playerMetric, HistoryText.PlayerMetricNames, HistoryText.PlayerMetricNames.Length);
        var triangles = playerMetric == 1;
        limits ??= (Thresholds.Load("MareSempiterne"), Thresholds.Load("LightlessSync"));
        var lines = HistoryText.PlayerLines(report, triangles, limits.Value.PlayerSync, limits.Value.Lightless);
        var height = Math.Max(160, ImGui.GetContentRegionAvail().Y - (lines.Count + 1) * ImGui.GetTextLineHeightWithSpacing());
        Chart(HistoryText.Players(report, triangles), height);
        foreach (var (text, _) in lines) ImGui.TextUnformatted(text);
        ImGui.TextDisabled(HistoryText.PlayersNote);
    }

    private static void Table(string id, string[] headers, bool[] right, System.Collections.Generic.List<Ui.Views.Row> rows, Vector2 size)
    {
        using var table = ImRaii.Table(id, headers.Length, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp, size);
        if (!table.Success) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        foreach (var h in headers) ImGui.TableSetupColumn(h);
        ImGui.TableHeadersRow();
        foreach (var row in rows)
        {
            ImGui.TableNextRow();
            for (var c = 0; c < row.Cells.Length; c++)
            {
                ImGui.TableNextColumn();
                var text = row.Cells[c];
                if (right[c]) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X);
                ImGui.TextUnformatted(text);
                if (c == 0 && row.Tooltip != null && ImGui.IsItemHovered()) Tip(row.Tooltip);
            }
        }
    }

    /// <summary>Bars with a line through each for its usual range; hovering a column shows its numbers.</summary>
    private static void Chart(ChartData data, float height)
    {
        var draw = ImGui.GetWindowDrawList();
        var origin = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var axis = ImGui.CalcTextSize("00,000 MiB").X + 8;
        var line = ImGui.GetTextLineHeight();
        var plotPos = origin + new Vector2(axis, 0);
        var plot = new Vector2(width - axis, height - line - 4);
        ImGui.Dummy(new Vector2(width, height));

        var count = data.Bars.Count;
        var any = data.Bars.Any(b => b.Value is > 0);
        draw.AddRectFilled(plotPos, plotPos + plot, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.3f)));
        if (!any || count == 0)
        {
            var size = ImGui.CalcTextSize(data.Empty);
            draw.AddText(plotPos + (plot - size) / 2, ImGui.GetColorU32(ImGuiCol.TextDisabled), data.Empty);
            return;
        }

        var scale = History.Nice(data.Bars.Max(b => Math.Max(b.High ?? 0, b.Value ?? 0)));
        var grey = ImGui.GetColorU32(ImGuiCol.TextDisabled);
        for (var i = 0; i < 3; i++)
        {
            var y = plotPos.Y + plot.Y * (1 - i / 2f);
            draw.AddLine(new Vector2(plotPos.X, y), new Vector2(plotPos.X + plot.X, y), ImGui.GetColorU32(new Vector4(0.6f, 0.6f, 0.6f, 0.35f)));
            var label = data.Axis(scale * i / 2);
            var size = ImGui.CalcTextSize(label);
            draw.AddText(new Vector2(plotPos.X - size.X - 6, y - size.Y / 2), grey, label);
        }

        float Y(double v) => plotPos.Y + plot.Y * (1 - (float)Math.Clamp(v / scale, 0, 1));
        var slot = plot.X / count;
        var barWidth = Math.Max(1, MathF.Floor(slot * 0.7f));
        var barColor = ImGui.GetColorU32(new Vector4(0.27f, 0.70f, 0.68f, 0.85f));
        var hotColor = ImGui.GetColorU32(new Vector4(0.40f, 0.85f, 0.82f, 1f));
        var lineColor = ImGui.GetColorU32(new Vector4(0.8f, 0.8f, 0.8f, 0.9f));
        for (var i = 0; i < count; i++)
        {
            var b = data.Bars[i];
            var x = plotPos.X + slot * i;
            var hovered = ImGui.IsMouseHoveringRect(new Vector2(x, plotPos.Y), new Vector2(x + slot, plotPos.Y + plot.Y));
            if (b.Value is { } v and > 0)
                draw.AddRectFilled(new Vector2(x + (slot - barWidth) / 2, Y(v)), new Vector2(x + (slot + barWidth) / 2, plotPos.Y + plot.Y), hovered ? hotColor : barColor);
            if (b is { Low: { } low, High: { } high } && high > low)
                draw.AddRectFilled(new Vector2(x + slot / 2 - 1, Y(high)), new Vector2(x + slot / 2 + 1, Y(low)), lineColor);
            if (hovered) Tip(b.Tip);
        }

        var under = plotPos.Y + plot.Y + 2;
        draw.AddText(new Vector2(plotPos.X, under), grey, data.Left);
        var mid = ImGui.CalcTextSize(data.Middle);
        draw.AddText(new Vector2(plotPos.X + (plot.X - mid.X) / 2, under), grey, data.Middle);
        var right = ImGui.CalcTextSize(data.Right);
        draw.AddText(new Vector2(plotPos.X + plot.X - right.X, under), grey, data.Right);
    }

    /// <summary>A tooltip shown as it is written: "%" in it is no format.</summary>
    private static void Tip(string text)
    {
        using var tip = ImRaii.Tooltip();
        ImGui.TextUnformatted(text);
    }
}
