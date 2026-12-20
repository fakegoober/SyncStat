using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;

namespace SyncStat.Ui;

/// <summary>
/// A table drawn with game nodes: a header row, a fixed number of text rows and a pager.
/// Every node is created once when the window is built; updates only change text and
/// visibility (rebuilding nodes on a live window is what crashed OC Swapper's dropdowns).
/// Styled like the game's lists (docs/ffxiv-ui-style.md): Axis 12, column headers in UIColor 21,
/// values in UIColor 2, long cells cut with the game's ellipsis.
/// </summary>
internal sealed class NativeTable
{
    private const float HeaderHeight = 20;
    // Rows with a button are as tall as a game button (28); plain text rows 20.
    private const float TextRowHeight = 20;
    private const float ButtonRowHeight = 28;
    private const float PagerGap = 4;
    private const float PagerButton = 24;

    private readonly float rowHeight;
    private readonly Vector2 origin;
    private float[] widths;
    private bool[] rightAligned;
    private readonly TextNode[] headers;
    private readonly TextNode[,] cells;
    private readonly TextButtonNode[]? buttons;
    private readonly CircleButtonNode prev, next;
    private readonly TextNode pageText;
    private readonly TextNode emptyText;
    private readonly Dictionary<TextNode, string> shown = new();
    private readonly int rows;

    private List<Views.Row> data = [];
    private int page;

    /// <summary>Raised with the row's key when a row button is pressed.</summary>
    public Action<string>? OnButton { get; set; }

    /// <summary>Height including the header and the pager row.</summary>
    public float Height => HeaderHeight + rowHeight * rows + PagerGap + PagerButton;

    public NativeTable(NodeBase parent, Vector2 position, float[] widths, string[] headerTexts, int rows,
                       bool[]? rightAligned = null, string? buttonLabel = null, float buttonWidth = 0)
    {
        this.origin = position;
        this.widths = widths;
        this.rows = rows;
        this.rightAligned = rightAligned ?? new bool[widths.Length];
        rowHeight = buttonLabel != null ? ButtonRowHeight : TextRowHeight;
        headers = new TextNode[widths.Length];
        cells = new TextNode[rows, widths.Length];

        var x = 0f;
        for (var c = 0; c < widths.Length; c++)
        {
            headers[c] = Text(parent, position + new Vector2(x, 0), widths[c], HeaderHeight, headerTexts.Length > c ? headerTexts[c] : "", c);
            headers[c].TextColor = ColorHelper.GetColor(21);
            Native.Measure(headers[c], headerTexts.Length > c ? headerTexts[c] : "", headers[c].Width);
            for (var r = 0; r < rows; r++)
            {
                cells[r, c] = Text(parent, position + new Vector2(x, RowTop(r)), widths[c], rowHeight, "", c);
                cells[r, c].TextColor = ColorHelper.GetColor(2);
            }
            x += widths[c];
        }

        if (buttonLabel != null)
        {
            buttons = new TextButtonNode[rows];
            for (var r = 0; r < rows; r++)
            {
                var row = r;
                var b = new TextButtonNode
                {
                    Position = position + new Vector2(x + 4, RowTop(r)),
                    Size = new Vector2(buttonWidth, ButtonRowHeight),
                    String = buttonLabel,
                    IsVisible = false,
                    OnClick = () => Pressed(row),
                };
                b.AttachNode(parent);
                buttons[r] = b;
            }
            x += buttonWidth + 4;
        }

        // Empty state as the game shows it: grey, centred in the list area.
        emptyText = Text(parent, position + new Vector2(0, HeaderHeight), x, rowHeight * rows, "There is nothing to display.", -1);
        emptyText.FontSize = 14;
        emptyText.TextColor = ColorHelper.GetColor(3);
        emptyText.AlignmentType = AlignmentType.Center;

        // Pager: the game's round arrow buttons, right-aligned under the table.
        var pagerY = HeaderHeight + rowHeight * rows + PagerGap;
        prev = new CircleButtonNode
        {
            Position = position + new Vector2(x - 2 * PagerButton - 56, pagerY),
            Size = new Vector2(PagerButton, PagerButton),
            Icon = CircleButtonIcon.LeftArrow,
            TextTooltip = "Previous page",
            OnClick = () => Turn(-1),
        };
        prev.AttachNode(parent);
        pageText = Text(parent, position + new Vector2(x - PagerButton - 56, pagerY), 56, PagerButton, "", -1);
        pageText.AlignmentType = AlignmentType.Center;
        pageText.TextColor = ColorHelper.GetColor(2);
        next = new CircleButtonNode
        {
            Position = position + new Vector2(x - PagerButton, pagerY),
            Size = new Vector2(PagerButton, PagerButton),
            Icon = CircleButtonIcon.RightArrow,
            TextTooltip = "Next page",
            OnClick = () => Turn(1),
        };
        next.AttachNode(parent);
    }

    private float RowTop(int row) => HeaderHeight + rowHeight * row;

    private TextNode Text(NodeBase parent, Vector2 pos, float width, float height, string text, int column)
    {
        var node = new TextNode
        {
            Position = pos,
            // 6 px between columns, 16 where a right-aligned number meets left-aligned text;
            // vertically centred in the row.
            Size = new Vector2(column >= 0 ? Math.Max(0, width - Gap(column)) : width, height),
            FontSize = 12,
            AlignmentType = column >= 0 && rightAligned[column] ? AlignmentType.Right : AlignmentType.Left,
            String = text,
        };
        if (column >= 0)
            node.AddTextFlags(TextFlags.Ellipsis);
        node.AttachNode(parent);
        return node;
    }

    private float Gap(int column)
        => column + 1 < rightAligned.Length && rightAligned[column] && !rightAligned[column + 1] ? 16 : 6;

    public void SetHeaders(string[] texts)
    {
        for (var c = 0; c < headers.Length; c++)
        {
            var text = c < texts.Length ? texts[c] : "";
            Native.Measure(headers[c], text, headers[c].Width);
            Set(headers[c], text);
        }
    }

    /// <summary>
    /// Changes headers, widths and alignment of a table without row buttons (moves the existing
    /// nodes; nothing is created or destroyed). Widths must keep the same count and total.
    /// </summary>
    public void SetColumns(Views.Columns columns)
    {
        if (buttons != null || columns.Widths.Length != widths.Length) return;
        widths = columns.Widths;
        rightAligned = columns.Right;
        var x = origin.X;
        for (var c = 0; c < widths.Length; c++)
        {
            var width = Math.Max(0, widths[c] - Gap(c));
            var align = rightAligned[c] ? AlignmentType.Right : AlignmentType.Left;
            headers[c].X = x;
            headers[c].Width = width;
            headers[c].AlignmentType = align;
            for (var r = 0; r < rows; r++)
            {
                cells[r, c].X = x;
                cells[r, c].Width = width;
                cells[r, c].AlignmentType = align;
            }
            x += widths[c];
        }
        shown.Clear();
        SetHeaders(columns.Headers);
        Render();
    }

    public void ResetPage() => page = 0;

    public void SetData(List<Views.Row> rowsData)
    {
        data = rowsData;
        Render();
    }

    private void Turn(int delta)
    {
        page += delta;
        Render();
    }

    private void Pressed(int row)
    {
        var i = page * rows + row;
        if (i < data.Count && data[i].Key is { } key) OnButton?.Invoke(key);
    }

    private void Render()
    {
        var pages = Math.Max(1, (data.Count + rows - 1) / rows);
        page = Math.Clamp(page, 0, pages - 1);
        for (var r = 0; r < rows; r++)
        {
            var i = page * rows + r;
            var row = i < data.Count ? data[i] : null;
            for (var c = 0; c < widths.Length; c++)
            {
                var text = row != null && c < row.Cells.Length ? row.Cells[c] : "";
                // The first cell carries the row's tooltip, with the full name first when it is cut off.
                string? tip = null;
                if (c == 0 && !string.IsNullOrEmpty(row?.Tooltip))
                    tip = Native.Overflows(cells[r, 0], text) && row.Tooltip != text ? $"{text}\n{row.Tooltip}" : row.Tooltip;
                Set(cells[r, c], text, tip);
            }
            if (buttons != null) buttons[r].IsVisible = row?.Key != null;
        }
        emptyText.IsVisible = data.Count == 0;
        var multi = pages > 1;
        prev.IsVisible = next.IsVisible = pageText.IsVisible = multi;
        if (multi) Set(pageText, $"{page + 1} / {pages}");
    }

    /// <summary>Sets a cell; cut-off text shows in full on hover (see <see cref="Native.SetText"/>).</summary>
    private void Set(TextNode node, string text, string? tooltip = null)
    {
        var key = tooltip == null ? text : text + "\0" + tooltip;
        if (shown.TryGetValue(node, out var last) && last == key) return;
        shown[node] = key;
        Native.SetText(node, text, tooltip);
    }
}
