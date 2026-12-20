using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SyncStat.Ui;

/// <summary>One bar of a chart: its height, the line through it (low to high) and what hovering shows.</summary>
internal sealed record ChartBar(double? Value, double? Low, double? High, string Tip);

/// <summary>What a chart shows: the bars, how to write a value on the axis and the labels under it.</summary>
internal sealed record ChartData(List<ChartBar> Bars, Func<double, string> Axis, string Left, string Middle, string Right, string Empty);

/// <summary>Wording, numbers and table rows of the History page, shared by both windows.</summary>
internal static class HistoryText
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static readonly string[] RangeNames = ["Today", "Last 7 Days", "Last 30 Days", "All Time"];
    public static readonly string[] ViewNames = ["Averages", "Over Time", "By Zone", "Synced Players"];

    /// <summary>What the Over Time chart can show, in the order of its list.</summary>
    public static readonly (HistoryMetric Metric, string Name)[] ChartMetrics =
    [
        (HistoryMetric.FrameRate, "Frame Rate"),
        (HistoryMetric.GameVram, "Game VRAM"),
        (HistoryMetric.PlayersNearby, "Players Nearby"),
        (HistoryMetric.Synced, "Synced Players Nearby"),
        (HistoryMetric.SyncedVram, "VRAM of Synced Players"),
        (HistoryMetric.SyncedTris, "Triangles of Synced Players"),
    ];

    public static readonly string[] PlayerMetricNames = ["VRAM per Player", "Triangles per Player"];

    public static readonly string[] AverageHeaders = ["Reading", "Average", "Usual Range", "Lowest", "Highest"];
    public static readonly float[] AverageWidths = [156, 80, 170, 80, 90];
    public static readonly bool[] AverageRight = [false, true, true, true, true];

    public static readonly string[] ZoneHeaders = ["Area", "Time", "Players", "Synced", "Game VRAM", "FPS"];
    public static readonly float[] ZoneWidths = [190, 100, 60, 60, 90, 60];
    public static readonly bool[] ZoneRight = [false, true, true, true, true, true];

    public const string RangeNote = "Usual range: where 90% of the samples fall.";
    public const string FrameNote = "Frame rate counts only time with the game window active.";
    public const string ChartNote = "Bars are averages. The thin line is the usual range, where 90% of the samples fall.";
    public const string ZoneNote = "Averages while you were there. Time is how long SyncStat recorded there.";
    public const string PlayersNote = "Each synced player counts once per plugin, with their largest reading.";

    public static string Number(double v) => v.ToString("N0", Invariant);

    /// <summary>A value of a reading in its unit: fps, MiB, players or triangles.</summary>
    public static string Value(HistoryMetric m, double v) => m switch
    {
        HistoryMetric.FrameRate => $"{Number(v)} fps",
        HistoryMetric.GameVram or HistoryMetric.SyncedVram => $"{Number(v)} MiB",
        HistoryMetric.SyncedTris => $"{Number(v)} triangles",
        HistoryMetric.PlayersNearby or HistoryMetric.Synced => v.ToString(v < 10 && v != Math.Floor(v) ? "N1" : "N0", Invariant),
        _ => Number(v),
    };

    /// <summary>"16 hr. 32 min.", "45 min.", the game's way.</summary>
    public static string Duration(TimeSpan t)
        => t.TotalMinutes < 1 ? $"{Math.Max(0, (int)t.TotalSeconds)} sec."
            : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min."
            : t.Minutes == 0 || t.TotalHours >= 100 ? $"{Number(Math.Floor(t.TotalHours))} hr."
            : $"{(int)t.TotalHours} hr. {t.Minutes} min.";

    public static string Status(History h, HistoryReport? r)
    {
        if (h.Error != null) return $"The sample files could not be read: {h.Error}";
        if (r == null) return "Reading the sample files.";
        if (r.Samples == 0) return "No samples in this period.";
        var days = r.Days == 1 ? "1 day" : $"{r.Days} days";
        return $"{Number(r.Samples)} samples over {days}, {Duration(r.Recorded)} recorded.";
    }

    // ------------------------------------------------------------------ averages

    public static List<Views.Row> Averages(HistoryReport r)
    {
        var rows = new List<Views.Row>
        {
            Row("Frame Rate (fps)", r.Overall[HistoryMetric.FrameRate],
                "Frames per second while the game window was active. In the background the game holds it down."),
            Row("Game VRAM (MiB)", r.Overall[HistoryMetric.GameVram], "Video memory the whole game used, as the graphics driver reports it."),
            Row("Players Nearby", r.Overall[HistoryMetric.PlayersNearby], "Other players around you."),
            Row("Synced Players Nearby", r.Overall[HistoryMetric.Synced],
                "Players around you synced by PlayerSync or Lightless, each counted once."),
            Row("Their VRAM (MiB)", r.Overall[HistoryMetric.SyncedVram],
                "Estimated video memory of all synced players around you together."),
            Row("Their Triangles", r.Overall[HistoryMetric.SyncedTris], "Triangles of all synced players around you together."),
            Row("VRAM per Player (MiB)", r.PlayerVram, PlayersNote),
            Row("Triangles per Player", r.PlayerTris, PlayersNote),
            Row("Your VRAM (MiB)", r.YourVram,
                "Your own modded files, as the Your Character tab counts them. Saved each time they change."),
            Row("Your Triangles", r.YourTris,
                "Every triangle in your modded models, as the Your Character tab counts them. Saved each time they change."),
        };
        return rows;
    }

    private static Views.Row Row(string name, Stat? s, string tip)
        => s == null
            ? new Views.Row([name, "-", "-", "-", "-"], tip)
            : new Views.Row([name, Number(s.Mean), $"{Number(s.Low)} – {Number(s.High)}", Number(s.Min), Number(s.Max)],
                $"{tip}\n{Number(s.Count)} values.");

    // ------------------------------------------------------------------ zones

    public static List<Views.Row> Zones(HistoryReport r)
        => r.Zones.Select(z => new Views.Row(
        [
            z.Name, Duration(z.Recorded), Number(z.Players),
            z.Synced is { } s ? Number(s) : "-",
            z.GameVram is { } g ? Number(g) : "-",
            z.FrameRate is { } f ? Number(f) : "-",
        ], $"{z.Name}\n{Duration(z.Recorded)} recorded, {Number(z.Samples)} samples.")).ToList();

    // ------------------------------------------------------------------ charts

    public static ChartData OverTime(HistoryReport r, HistoryMetric m)
    {
        var buckets = r.Series[m];
        var bars = buckets.Select(b => new ChartBar(b.Stat?.Mean, b.Stat?.Low, b.Stat?.High, BucketTip(r.Range, m, b))).ToList();
        string Label(int i) => i < 0 || i >= buckets.Count ? "" : BucketLabel(r.Range, buckets[i].Start);
        // The list above the chart names the reading; triangles on the axis need no unit.
        Func<double, string> axis = m == HistoryMetric.SyncedTris ? Number : v => Value(m, v);
        return new ChartData(bars, axis, Label(0), buckets.Count > 2 ? Label(buckets.Count / 2) : "", Label(buckets.Count - 1),
            "No samples in this period.");
    }

    private static string BucketLabel(HistoryRange range, DateTime t) => range switch
    {
        HistoryRange.Today => t.ToString("HH:mm", Invariant),
        HistoryRange.Week => t.ToString("ddd d", Invariant),
        _ => t.ToString("d MMM", Invariant),
    };

    private static string BucketTip(HistoryRange range, HistoryMetric m, HistoryBucket b)
    {
        var when = range switch
        {
            HistoryRange.Today => $"{b.Start.ToString("HH:mm", Invariant)} to {b.End.ToString("HH:mm", Invariant)}",
            HistoryRange.Week => $"{b.Start.ToString("ddd d MMM, HH:mm", Invariant)} to {b.End.ToString("HH:mm", Invariant)}",
            _ when b.End - b.Start > TimeSpan.FromDays(1) => $"{b.Start.ToString("d MMM", Invariant)} to {b.End.AddDays(-1).ToString("d MMM", Invariant)}",
            _ => b.Start.ToString("ddd d MMM", Invariant),
        };
        if (b.Stat is not { } s) return $"{when}\nNo samples.";
        return $"{when}\nAverage {Value(m, s.Mean)}\nUsual range {Value(m, s.Low)} to {Value(m, s.High)}\n"
               + $"Lowest {Value(m, s.Min)}, highest {Value(m, s.Max)}\n{Number(s.Count)} samples";
    }

    public const int PlayerBins = 12;

    /// <summary>How many synced players fall in each band of VRAM or triangles.</summary>
    public static ChartData Players(HistoryReport r, bool triangles)
    {
        var values = triangles ? r.PlayerTrisValues : r.PlayerVramValues;
        var bins = History.Bins(values, PlayerBins);
        string Amount(double v) => triangles ? $"{Number(v)}" : $"{Number(v)} MiB";
        var bars = bins.Counts.Select((n, i) =>
        {
            var from = i * bins.Width;
            var band = i == PlayerBins - 1 ? $"{Amount(from)} or more" : $"{Amount(from)} to {Amount(from + bins.Width)}";
            var share = values.Count > 0 ? 100.0 * n / values.Count : 0;
            return new ChartBar(n, null, null, $"{band}\n{Number(n)} {(n == 1 ? "player" : "players")} ({share:F0}%)");
        }).ToList();
        var unit = triangles ? " triangles" : " MiB";
        return new ChartData(bars, v => Number(v), "0", $"{Number(bins.Width * PlayerBins / 2)}{unit}",
            $"{Number(bins.Width * (PlayerBins - 1))}+{unit}", "No synced players measured in this period.");
    }

    /// <summary>Lines under the players chart: how they spread, and what your own limits would pause.</summary>
    public static List<(string Text, bool Warn)> PlayerLines(HistoryReport r, bool triangles, Thresholds playerSync, Thresholds lightless)
    {
        var lines = new List<(string, bool)>();
        var s = triangles ? r.PlayerTris : r.PlayerVram;
        if (s == null) return lines;
        string Amount(double v) => triangles ? $"{Number(v)} triangles" : $"{Number(v)} MiB";
        lines.Add(($"{Number(s.Count)} synced players. Half had less than {Amount(s.Median)}, 95% less than {Number(s.High)}.", false));
        var values = triangles ? r.PlayerTrisValues : r.PlayerVramValues;
        foreach (var (name, t) in new[] { ("PlayerSync", playerSync), ("Lightless", lightless) })
        {
            if (!t.Found) continue;
            var pause = triangles ? t.PauseKTris * 1000.0 : t.PauseMiB;
            var warn = triangles ? t.WarnKTris * 1000.0 : t.WarnMiB;
            string Share(double limit) => $"{100.0 * values.Count(v => v > limit) / Math.Max(1, values.Count):F0}%";
            if (warn > 0) lines.Add(($"Your {name} warning limit, {Amount(warn)}: {Share(warn)} of them are above it.", false));
            if (pause > 0) lines.Add(($"Your {name} pause limit, {Amount(pause)}: {Share(pause)} of them are above it.", true));
        }
        return lines;
    }
}
