using System;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using static SyncStat.Ui.Native;

namespace SyncStat.Ui;

/// <summary>
/// A bar chart drawn with game nodes: plain coloured rectangles for the bars and the lines through
/// them, three value lines with their labels on the left, and labels for the first, middle and last
/// bar underneath. Every node is made once; <see cref="SetData"/> only moves, sizes, colours and
/// shows or hides them (see docs/native-ui-atk.md). Hovering a bar shows its tooltip.
/// </summary>
internal sealed class NativeChart
{
    private const float AxisWidth = 84;
    private const float LabelRow = 20;
    private const float LineWidth = 2;

    private readonly Vector2 plot;          // top left of the plot area, in the parent
    private readonly Vector2 size;          // of the plot area
    private readonly ColorImageNode[] bars, lines;
    private readonly ResNode[] hovers;
    private readonly ColorImageNode[] grid = new ColorImageNode[3];
    private readonly TextNode[] gridText = new TextNode[3];
    private readonly TextNode left, middle, right, empty;
    private ChartData? shown;

    public NativeChart(NodeBase parent, Vector2 position, Vector2 total, int maxBars)
    {
        plot = position + new Vector2(AxisWidth, 0);
        size = new Vector2(total.X - AxisWidth, total.Y - LabelRow);

        new ColorImageNode { Position = plot, Size = size, Color = new Vector4(0, 0, 0, 0.3f) }.AttachNode(parent);
        for (var i = 0; i < 3; i++)
        {
            var y = plot.Y + size.Y * (1 - i / 2f);
            grid[i] = new ColorImageNode { Position = new Vector2(plot.X, y), Size = new Vector2(size.X, 1), Color = Grey with { W = 0.35f } };
            grid[i].AttachNode(parent);
            gridText[i] = Line(parent, position.X, y - LineHeight / 2, AxisWidth - 6);
            gridText[i].AlignmentType = AlignmentType.Right;
            gridText[i].TextColor = Grey;
        }

        var barColor = Teal with { W = 0.85f };
        var lineColor = Value with { W = 0.9f };
        bars = new ColorImageNode[maxBars];
        lines = new ColorImageNode[maxBars];
        hovers = new ResNode[maxBars];
        for (var i = 0; i < maxBars; i++)
        {
            bars[i] = new ColorImageNode { Color = barColor, IsVisible = false };
            bars[i].AttachNode(parent);
            lines[i] = new ColorImageNode { Color = lineColor, IsVisible = false };
            lines[i].AttachNode(parent);
        }
        // Over the bars, so the whole height of a column answers to the mouse, not only its bar.
        for (var i = 0; i < maxBars; i++)
        {
            hovers[i] = new ResNode { IsVisible = false };
            hovers[i].AttachNode(parent);
        }

        var under = plot.Y + size.Y + 2;
        left = Line(parent, plot.X, under, size.X / 3);
        middle = Line(parent, plot.X + size.X / 3, under, size.X / 3);
        middle.AlignmentType = AlignmentType.Center;
        right = Line(parent, plot.X + 2 * size.X / 3, under, size.X / 3);
        right.AlignmentType = AlignmentType.Right;
        foreach (var label in new[] { left, middle, right }) label.TextColor = Grey;
        empty = Line(parent, plot.X, plot.Y + size.Y / 2 - LineHeight / 2, size.X);
        empty.AlignmentType = AlignmentType.Center;
        empty.TextColor = Grey;
    }

    /// <summary>Teal, as the game shows highlighted numbers such as item level.</summary>
    private static Vector4 Teal => KamiToolKit.UI.ColorHelper.GetColor(41);

    public void SetData(ChartData data)
    {
        if (ReferenceEquals(shown, data)) return;
        shown = data;
        var count = Math.Min(data.Bars.Count, bars.Length);
        var top = data.Bars.Take(count).Select(b => Math.Max(b.High ?? 0, b.Value ?? 0)).DefaultIfEmpty(0).Max();
        var scale = History.Nice(top);
        var any = data.Bars.Take(count).Any(b => b.Value != null && b.Value > 0);

        for (var i = 0; i < 3; i++)
        {
            SetText(gridText[i], any ? data.Axis(scale * i / 2) : "");
            grid[i].IsVisible = any || i == 0;
        }
        SetText(left, any ? data.Left : "");
        SetText(middle, any ? data.Middle : "");
        SetText(right, any ? data.Right : "");
        SetText(empty, any ? "" : data.Empty);

        var slot = size.X / Math.Max(1, count);
        var width = Math.Max(1, MathF.Floor(slot * 0.7f));
        float Y(double v) => plot.Y + size.Y * (1 - (float)Math.Clamp(v / scale, 0, 1));
        for (var i = 0; i < bars.Length; i++)
        {
            var bar = i < count ? data.Bars[i] : null;
            var x = plot.X + slot * i;
            hovers[i].IsVisible = bar != null;
            if (bar != null)
            {
                hovers[i].Position = new Vector2(x, plot.Y);
                hovers[i].Size = new Vector2(slot, size.Y);
                if (hovers[i].TextTooltip.ToString() != bar.Tip) hovers[i].TextTooltip = bar.Tip;
            }

            bars[i].IsVisible = bar?.Value is > 0;
            if (bar?.Value is { } v and > 0)
            {
                var y = Y(v);
                bars[i].Position = new Vector2(x + (slot - width) / 2, y);
                bars[i].Size = new Vector2(width, Math.Max(1, plot.Y + size.Y - y));
            }

            lines[i].IsVisible = bar is { Low: not null, High: not null } && bar.High > bar.Low;
            if (lines[i].IsVisible)
            {
                var (high, low) = (Y(bar!.High!.Value), Y(bar.Low!.Value));
                lines[i].Position = new Vector2(x + (slot - LineWidth) / 2, high);
                lines[i].Size = new Vector2(LineWidth, Math.Max(1, low - high));
            }
        }
    }
}
