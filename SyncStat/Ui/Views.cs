using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SyncStat.Ui;

/// <summary>Formatting and table rows shared by the game-style window.</summary>
internal static class Views
{
    // Numbers as the game writes them: thousands separators, "-" when unknown.
    private static readonly System.Globalization.CultureInfo Invariant = System.Globalization.CultureInfo.InvariantCulture;
    public static string MiB(long bytes) => bytes < 0 ? "-" : (bytes / 1048576.0).ToString("N0", Invariant);
    public static string MiB1(long bytes) => bytes < 0 ? "-" : (bytes / 1048576.0).ToString("N1", Invariant);
    public static string Tris(long tris) => tris < 0 ? "-" : tris.ToString("N0", Invariant);

    /// <summary>How long ago, the game's way: "5 sec. ago", "12 min. ago", "2 hr. ago".</summary>
    public static string Ago(TimeSpan t) => $"{Duration(t)} ago";

    /// <summary>A length of time, the game's way: "5 sec.", "12 min.", "2 hr.".</summary>
    public static string Duration(TimeSpan t)
        => t.TotalSeconds < 60 ? $"{Math.Max(0, (int)t.TotalSeconds)} sec."
            : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes} min."
            : $"{(int)t.TotalHours} hr.";

    public sealed record Row(string[] Cells, string? Tooltip = null, string? Key = null);

    public static List<Row> LivePairs(Sampler s)
        => s.LastReadings
            .SelectMany(kv => kv.Value.Select(p => (src: kv.Key, p)))
            .OrderByDescending(r => r.p.VramBytes)
            .Select(r => new Row([
                r.src == "playersync" ? "PlayerSync" : "Lightless",
                r.p.Name,
                MiB(r.p.VramBytes),
                MiB(r.p.EffectiveVramBytes),
                Tris(r.p.Tris),
                r.p.Paused ? "Paused" : r.p.Direct ? "Direct Pair" : "",
            ]))
            .ToList();

    public static List<Row> Managed(DuplicateGuard g)
    {
        var now = DateTime.UtcNow;
        return g.ManagedPairs
            .OrderBy(m => m.ExpiresUtc)
            .Select(m => new Row([
                m.Name,
                Ago(now - m.PausedUtc),
                Duration(m.ExpiresUtc > now ? m.ExpiresUtc - now : TimeSpan.Zero),
                $"{m.Renewals}",
            ], Key: m.LlUid))
            .ToList();
    }

    public static List<Row> Duplicates(DuplicateGuard g)
        => g.Duplicates.Select(d => new Row([d.Name, d.State])).ToList();

    public enum SelfView { Items, Mods, Textures, Models }

    /// <summary>A table's columns: header texts, widths (adding up to 590) and which are right-aligned.</summary>
    public sealed record Columns(string[] Headers, float[] Widths, bool[] Right);

    /// <summary>Columns of each "Your Character" view: narrow numbers, wide names.</summary>
    public static readonly Dictionary<SelfView, Columns> SelfColumns = new()
    {
        [SelfView.Items] = new(["Item", "MiB", "Triangles", "Shown", "Unmodded", "Mods"],
            [150, 54, 74, 74, 92, 146], [false, true, true, true, true, false]),
        [SelfView.Mods] = new(["Mod", "MiB", "Triangles", "Shown", "Files", "BC7 Saves"],
            [166, 54, 74, 82, 104, 110], [false, true, true, true, false, true]),
        [SelfView.Textures] = new(["Texture", "MiB", "Size", "Format", "BC7 Saves", "Mod"],
            [170, 58, 82, 76, 82, 122], [false, true, false, false, true, false]),
        [SelfView.Models] = new(["Model", "Triangles", "Shown", "Hidden", "", "Mod"],
            [192, 74, 74, 82, 0, 168], [false, true, true, true, false, false]),
    };

    public static List<Row> Self(SelfReport r, SelfView view) => view switch
    {
        SelfView.Items => r.Slots.Select(s => new Row([
                s.Owner == "You" ? s.Name : $"{s.Name} ({s.Owner})",
                MiB1(s.Vram), Tris(s.TrisAll), Tris(s.TrisDrawn), Tris(s.VanillaTris),
                string.Join(", ", s.Mods),
            ], Tooltip: string.Join("\n", s.Files
                .Where(f => f.Ext is "tex" or "mdl")
                .OrderByDescending(f => Math.Max(f.VramBytes, 0)).ThenByDescending(f => f.TrisAll)
                .Take(12)
                .Select(f => $"{Path.GetFileName(f.GamePath)}: {(f.Ext == "tex" ? MiB1(f.VramBytes) + " MiB" : Tris(f.TrisAll) + " triangles")} ({f.Mod})"))))
            .ToList(),
        SelfView.Mods => r.Mods.Select(m => new Row([
                m.Mod, MiB1(m.Vram), Tris(m.TrisAll), Tris(m.TrisDrawn), $"{m.Textures} tex, {m.Models} mdl",
                m.SaveAsBc7 > 0 ? $"{MiB(m.SaveAsBc7)} MiB" : "",
            ], Tooltip: m.Mod))
            .ToList(),
        SelfView.Textures => r.Files.Where(f => f.Modded && f.Ext == "tex").OrderByDescending(f => f.VramBytes)
            .Select(f => new Row([
                Path.GetFileName(f.GamePath), MiB1(f.VramBytes), f.Width > 0 ? $"{f.Width}x{f.Height}" : "", f.Format,
                f.KeptForQuality ? "Kept" : f.SaveAsBc7 > 0 ? MiB1(f.SaveAsBc7) : "", f.Mod,
            ], Tooltip: FileTip(f)))
            .ToList(),
        SelfView.Models => r.Files.Where(f => f.Ext == "mdl").OrderByDescending(f => f.Modded).ThenByDescending(f => f.TrisAll)
            .Select(f => new Row([
                Path.GetFileName(f.GamePath), Tris(f.TrisAll), Tris(f.TrisDrawn),
                f.TrisAll > f.TrisDrawn && f.TrisDrawn >= 0 ? Tris(f.TrisAll - f.TrisDrawn) : "", "", f.Mod,
            ], Tooltip: FileTip(f)))
            .ToList(),
        _ => [],
    };

    private static string FileTip(SelfFile f)
        => f.Error != null ? $"{f.GamePath}\n{f.ActualPath}\nCould not be read: {f.Error}"
            : f.KeptForQuality ? $"{f.GamePath}\n{f.ActualPath}\nKept uncompressed: BC7 would cost too much quality."
            : $"{f.GamePath}\n{f.ActualPath}";

    /// <summary>
    /// Your value against one sync plugin's own warning and auto-pause limits: a short cell text
    /// ("45%", "Over Warning", "Over Limit", "No Limit"), a level (0 ok, 1 over warning, 2 over the
    /// pause limit) and that plugin's pause limit (0 when none is set).
    /// </summary>
    public static (string Text, int Level, long Pause) Limit(long value, bool vram, Thresholds t)
    {
        if (!t.Found) return ("Not Found", 0, 0);
        var scale = vram ? 1048576L : 1000L;
        var warn = (vram ? t.WarnMiB : t.WarnKTris) * scale;
        var pause = (vram ? t.PauseMiB : t.PauseKTris) * scale;
        if (pause > 0 && value > pause) return ("Over Limit", 2, pause);
        if (warn > 0 && value > warn) return ("Over Warning", 1, pause);
        return pause > 0 ? ($"{value * 100 / pause}%", 0, pause) : ("No Limit", 0, 0);
    }
}
