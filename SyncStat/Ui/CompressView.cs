using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using static SyncStat.Ui.Native;

namespace SyncStat.Ui;

/// <summary>
/// The Compress page of the game-style window: what is left to compress, the buttons to scan,
/// compress and stop, the progress of a run and what the last run did. Nodes are made once in
/// <see cref="Build"/>; <see cref="Refresh"/> only changes text, colours and progress.
/// </summary>
internal sealed class CompressView
{
    private const float Width = StatAddon.ContentWidth;
    private const float Margin = 10;
    private const int Rows = 11;

    private readonly TextureCompressor compressor;
    private readonly Dictionary<TextNode, (string, Vector4)> shown = new();

    private TextButtonNode? scan, compress, stop, undo;
    private TextNode? status, kept, backup, progressText, runLine;
    private ProgressBarNode? bar;
    private NativeTable? table;

    public CompressView(TextureCompressor compressor) => this.compressor = compressor;

    public void Build(ResNode page)
    {
        scan = Button(page, Margin, 0, 100, "Scan", compressor.Scan);
        scan.TextTooltip = "Count the uncompressed textures in your mods. Nothing is changed.";
        compress = Button(page, Margin + 110, 0, 140, "Compress All", () => compressor.CompressAll());
        compress.TextTooltip = CompressText.CompressHelp;
        stop = Button(page, Margin + 260, 0, 100, "Stop", compressor.Stop);
        stop.TextTooltip = CompressText.StopHelp;
        undo = Button(page, Margin + 370, 0, 140, "Undo Last Run", compressor.UndoLastRun);
        undo.TextTooltip = CompressText.UndoHelp;

        Header(page, 0, 36, Width, "Uncompressed Mod Textures");
        status = Line(page, Margin, 62, Width - Margin);
        kept = Line(page, Margin, 82, Width - Margin);
        backup = Line(page, Margin, 102, Width - Margin);

        Header(page, 0, 130, Width, "Progress");
        bar = Bar(page, Margin, 156, Width - 2 * Margin);
        progressText = Line(page, Margin, 176, Width - Margin);

        Header(page, 0, 204, Width, "Last Run");
        runLine = Line(page, Margin, 230, Width - Margin);
        table = new NativeTable(page, new Vector2(Margin, 254), [236, 70, 82, 82, 120],
            CompressText.RunHeaders, Rows, [false, true, true, true, false]);
    }

    public void Refresh()
    {
        var c = compressor;
        var (text, level) = CompressText.Status(c);
        Set(status, text, level == 2 ? Red : level == 1 ? Orange : Value);
        if (c.Summary is { } s)
        {
            Set(kept, Grey, CompressText.Kept(s));
            var (where, problem) = CompressText.Backup(s);
            Set(backup, problem == 2 ? Red : Grey, where);
        }
        else
        {
            Set(kept, "", Grey);
            Set(backup, "", Grey);
        }

        if (bar != null) bar.Progress = c.Progress?.Fraction ?? 0;
        Set(progressText, CompressText.Progress(c), c.Busy ? Value : Grey);

        Set(runLine, c.LastRun is { Failed: > 0 } ? Orange : c.LastRun != null ? Value : Grey,
            c.LastRun is { } run ? CompressText.RunLines(run) : ["Nothing has been compressed this session."]);
        table?.SetData(c.LastRun?.Results
            .Select(m => new Views.Row(CompressText.RunCells(m), m.Note.Length > 0 ? m.Mod + "\n" + m.Note : m.Mod))
            .ToList() ?? []);

        Enable(scan, !c.Busy && c.Available);
        Enable(compress, !c.Busy && c.Available);
        Enable(stop, c.CanStop);
        Enable(undo, c.CanUndo);
    }

    /// <summary>The window is gone: forget its nodes.</summary>
    public void Clear()
    {
        shown.Clear();
        scan = compress = stop = undo = null;
        status = kept = backup = progressText = runLine = null;
        bar = null;
        table = null;
    }

    private void Set(TextNode? node, string text, Vector4 color) => Set(node, color, [text]);

    /// <summary>Shows the first of the wordings that fits. If that is not the first one, hovering shows the first.</summary>
    private void Set(TextNode? node, Vector4 color, string[] texts)
    {
        if (node == null) return;
        if (shown.TryGetValue(node, out var last) && last.Item1 == texts[0] && last.Item2 == color) return;
        shown[node] = (texts[0], color);
        var text = Fitting(node, texts);
        SetText(node, text, text == texts[0] ? null : texts[0]);
        node.TextColor = color;
    }

    private static void Enable(TextButtonNode? button, bool on)
    {
        if (button != null && button.IsEnabled != on) button.IsEnabled = on;
    }
}
