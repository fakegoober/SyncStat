using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;

namespace SyncStat.Ui;

/// <summary>
/// Building blocks for SyncStat's game-style windows, sized and coloured like the game's own
/// (docs/ffxiv-ui-style.md in the workspace). Positions are relative to <c>parent</c>.
/// Call only on the main thread (inside a NativeAddon's OnSetup / OnUpdate).
/// <para>
/// Fixed texts are measured as they are made, and one that is too long for its place is logged:
/// shorten it or give it more room. Texts that change go through <see cref="Fitting"/> or
/// <see cref="SetText"/>.
/// </para>
/// </summary>
internal static class Native
{
    /// <summary>Height of a text button, number input and text input; also of one control row.</summary>
    public const float RowHeight = 28;
    /// <summary>Height of one line of text.</summary>
    public const float LineHeight = 20;
    public const float CheckHeight = 20;
    public const float BarHeight = 12;
    /// <summary>
    /// The game cuts a text with "…" a few pixels before it reaches the node's edge: "Downscaled",
    /// 76 px wide, was cut in a 78 px cell. A text fits only with this much room to spare.
    /// </summary>
    public const float EllipsisSlack = 4;
    /// <summary>Room the game leaves between a button's label and its edge.</summary>
    private const float ButtonPadding = 16;

    // UIColor rows, so text follows the player's UI theme. Read them on the main thread.
    /// <summary>Values and body text (light grey).</summary>
    public static Vector4 Value => ColorHelper.GetColor(2);
    /// <summary>Secondary text, hints, empty states (grey).</summary>
    public static Vector4 Grey => ColorHelper.GetColor(3);
    /// <summary>Labels of fields and readings (cream).</summary>
    public static Vector4 LabelColor => ColorHelper.GetColor(8);
    /// <summary>Column headers of lists (tan).</summary>
    public static Vector4 ColumnHeader => ColorHelper.GetColor(21);
    public static Vector4 Green => ColorHelper.GetColor(42);
    public static Vector4 Orange => ColorHelper.GetColor(32);
    public static Vector4 Red => ColorHelper.GetColor(14);

    /// <summary>Section heading (Axis 14, light grey) with the game's divider line 18 px below it.</summary>
    public static void Header(NodeBase parent, float x, float y, float width, string text)
    {
        new HorizontalLineNode { Position = new Vector2(x, y + 18), Size = new Vector2(width, 4) }.AttachNode(parent);
        var heading = new CategoryTextNode { Position = new Vector2(x, y), String = text };
        heading.AttachNode(parent);
        Measure(heading, text, width);
    }

    /// <summary>
    /// A line of text: Axis 12 (or <paramref name="size"/>) in the value colour, vertically centred in
    /// <paramref name="height"/>. Single lines end in "…" when too long; multi-line text wraps.
    /// </summary>
    public static TextNode Line(NodeBase parent, float x, float y, float width, string text = "",
                                bool multiLine = false, float height = LineHeight, uint size = 12)
    {
        var node = new TextNode
        {
            Position = new Vector2(x, y),
            Size = new Vector2(width, height),
            FontSize = size,
            TextColor = Value,
            AlignmentType = multiLine ? AlignmentType.TopLeft : AlignmentType.Left,
            String = text,
        };
        node.AddTextFlags(multiLine ? TextFlags.WordWrap | TextFlags.MultiLine : TextFlags.Ellipsis);
        node.AttachNode(parent);
        if (multiLine) MeasureLines(node, text);
        else Measure(node, text, width);
        return node;
    }

    /// <summary>A reading's or field's label: cream text on one line (Axis 12, or 14 for settings).</summary>
    public static TextNode Label(NodeBase parent, float x, float y, float width, string text,
                                 float height = LineHeight, uint size = 12)
    {
        var node = Line(parent, x, y, width, text, height: height, size: size);
        node.TextColor = LabelColor;
        return node;
    }

    /// <summary>A note under a control or heading, the game's way: starts with ※, grey.</summary>
    public static TextNode Note(NodeBase parent, float x, float y, float width, string text, float height = LineHeight)
    {
        var node = Line(parent, x, y, width, "※" + text, multiLine: height > LineHeight, height: height);
        node.TextColor = Grey;
        return node;
    }

    /// <summary>A text button, 28 px tall; <paramref name="rowY"/> is the top of its control row.</summary>
    public static TextButtonNode Button(NodeBase parent, float x, float rowY, float width, string text, Action onClick)
    {
        var b = new TextButtonNode { Position = new Vector2(x, rowY), Size = new Vector2(width, RowHeight), String = text, OnClick = onClick };
        b.AttachNode(parent);
        Measure(b.LabelNode, text, width - 2 * ButtonPadding);
        return b;
    }

    /// <summary>A checkbox centred on a 28 px control row starting at <paramref name="rowY"/>.</summary>
    public static CheckboxNode Check(NodeBase parent, float x, float rowY, float width, string text, Action<bool> onChecked)
    {
        var c = new CheckboxNode
        {
            Position = new Vector2(x, rowY + (RowHeight - CheckHeight) / 2),
            Size = new Vector2(width, CheckHeight),
            String = text,
            OnChecked = onChecked,
        };
        c.AttachNode(parent);
        // The label draws past any width it is given unless it is told to cut the text.
        var room = width - CheckHeight;
        if (Measure(c.Label, text, room)) return c;
        c.TruncateText = true;
        c.Width = width;
        c.Label.Width = room;
        c.TextTooltip = text;
        return c;
    }

    /// <summary>A progress bar centred on a 20 px text line starting at <paramref name="lineY"/>.</summary>
    public static ProgressBarNode Bar(NodeBase parent, float x, float lineY, float width)
    {
        var b = new ProgressBarNode
        {
            Position = new Vector2(x, lineY + (LineHeight - BarHeight) / 2),
            Size = new Vector2(width, BarHeight),
            Progress = 0,
        };
        b.AttachNode(parent);
        return b;
    }

    /// <summary>True if a fixed text fits; logs it if not.</summary>
    public static bool Measure(TextNode node, string text, float room)
    {
        if (text.Length == 0) return true;
        var needs = node.GetTextDrawSize(text, considerScale: false).X;
#if CHECK_TEXT
        Plugin.Log.Debug($"Text {needs:F0} of {room:F0} px: {text}");
#endif
        if (needs + EllipsisSlack <= room) return true;
        Plugin.Log.Warning($"Text does not fit, {needs:F0} of {room:F0} px: {text}");
        return false;
    }

    private static void MeasureLines(TextNode node, string text)
    {
        if (text.Length == 0) return;
        var needs = node.GetTextDrawSize(considerScale: false).Y;
#if CHECK_TEXT
        Plugin.Log.Debug($"Text {needs:F0} of {node.Height:F0} px high: {text}");
#endif
        if (needs > node.Height) Plugin.Log.Warning($"Text does not fit, {needs:F0} of {node.Height:F0} px high: {text}");
    }

    /// <summary>The first of several wordings, longest first, that fits the node; the last if none does.</summary>
    public static string Fitting(TextNode node, IReadOnlyList<string> texts)
    {
        var text = texts.FirstOrDefault(t => !Overflows(node, t)) ?? texts[^1];
#if CHECK_TEXT
        Measure(node, text, node.Width);
#endif
        return text;
    }

    /// <summary>
    /// True when <paramref name="text"/> is wider than the node, so the game cuts it with "…".
    /// Measured with the node's own font.
    /// </summary>
    public static bool Overflows(TextNode node, string text)
        => text.Length > 0 && node.GetTextDrawSize(text, considerScale: false).X + EllipsisSlack > node.Width;

    /// <summary>
    /// Sets a text and gives the node a tooltip: <paramref name="tooltip"/> when given, otherwise the
    /// full text when it does not fit (so cut-off text can always be read by hovering), otherwise none.
    /// </summary>
    public static void SetText(TextNode node, string text, string? tooltip = null)
    {
        if (node.String.ToString() != text) node.String = text;
        var tip = tooltip ?? (Overflows(node, text) ? text : "");
        if (node.TextTooltip.ToString() != tip) node.TextTooltip = tip;
    }

    /// <summary>Whole numbers with thousands separators, as the game shows them ("1,234").</summary>
    public static string Number(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
}
