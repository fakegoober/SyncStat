using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SyncStat;

public enum HistoryRange { Today, Week, Month, All }

/// <summary>What a chart or a row of the averages can show; each is read from every sample.</summary>
public enum HistoryMetric { FrameRate, GameVram, PlayersNearby, Synced, SyncedVram, SyncedTris }

/// <summary>Average, the range 90% of the values fall in (5th to 95th percentile), and the extremes.</summary>
public sealed record Stat(int Count, double Mean, double Median, double Low, double High, double Min, double Max)
{
    public static Stat? Of(List<double> values)
    {
        if (values.Count == 0) return null;
        values.Sort();
        return new Stat(values.Count, values.Average(), Percentile(values, 50), Percentile(values, 5), Percentile(values, 95), values[0], values[^1]);
    }

    private static double Percentile(List<double> sorted, double p)
    {
        var k = (sorted.Count - 1) * p / 100;
        var (lo, hi) = ((int)k, Math.Min((int)k + 1, sorted.Count - 1));
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (k - lo);
    }
}

/// <summary>One bar of a chart over time: local start and end, and what its samples held.</summary>
public sealed record HistoryBucket(DateTime Start, DateTime End, Stat? Stat);

public sealed record HistoryZone(string Name, TimeSpan Recorded, int Samples, double Players, double? Synced, double? GameVram, double? FrameRate);

/// <summary>Synced players by how much they cost: bins of equal width, the last one open-ended.</summary>
public sealed record HistoryBins(double Width, int[] Counts);

public sealed class HistoryReport
{
    public required HistoryRange Range { get; init; }
    public required DateTime Made { get; init; }
    public required DateTime? First { get; init; }       // local time of the first and last sample
    public required DateTime? Last { get; init; }
    public required int Samples { get; init; }
    public required TimeSpan Recorded { get; init; }
    public required int Days { get; init; }
    public required Dictionary<HistoryMetric, Stat?> Overall { get; init; }
    public required Dictionary<HistoryMetric, List<HistoryBucket>> Series { get; init; }
    public required List<HistoryZone> Zones { get; init; }
    /// <summary>Distinct synced players, each counted once per plugin with their largest reading.</summary>
    public required int Players { get; init; }
    public required Stat? PlayerVram { get; init; }     // MiB
    public required Stat? PlayerTris { get; init; }
    public required List<double> PlayerVramValues { get; init; }
    public required List<double> PlayerTrisValues { get; init; }
    public required Stat? YourVram { get; init; }       // MiB
    public required Stat? YourTris { get; init; }
    public required int UnreadLines { get; init; }
}

/// <summary>
/// Reads SyncStat's own sample files (samples/yyyy-MM-dd.jsonl) and sums them up for a period.
/// Runs on a worker; a finished day is read once, today's file only from where the last read
/// stopped. Holds no player names: the files have none.
/// </summary>
public sealed class History
{
    private const double MiB = 1024 * 1024;
    /// <summary>A gap between samples longer than this was time not recorded (game closed, duty, paused).</summary>
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(60);

    private readonly string directory;
    private readonly Func<uint, string?> areaName;
    private readonly Dictionary<string, DayFile> days = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> zoneNames = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, string> areaNames = new();
    private int busy;

    public HistoryReport? Last { get; private set; }
    public string? Error { get; private set; }
    public bool Busy => Volatile.Read(ref busy) == 1;
    public DateTime LastRequest { get; private set; }

    /// <param name="areaName">The name of a territory, for samples that were saved without one.</param>
    public History(string directory, Func<uint, string?> areaName) => (this.directory, this.areaName) = (directory, areaName);

    /// <summary>Sums up <paramref name="range"/> on a worker unless that is running already.</summary>
    public void Request(HistoryRange range)
    {
        if (Interlocked.Exchange(ref busy, 1) == 1) return;
        LastRequest = DateTime.UtcNow;
        Task.Run(() =>
        {
            try
            {
                Last = Build(range, DateTime.Now);
                Error = null;
            }
            catch (Exception ex)
            {
                Error = ex.Message;
            }
            finally
            {
                Volatile.Write(ref busy, 0);
            }
        });
    }

    // ------------------------------------------------------------------ reading

    private readonly record struct Tick(DateTime Local, string Zone, int Players, double Fps, double GpuMiB,
                                        int Synced, double SyncedMiB, double SyncedTris);
    private readonly record struct Pair(DateTime Local, string Player, double VramMiB, double Tris);
    private readonly record struct Self(DateTime Local, double VramMiB, double Tris);

    private sealed class DayFile
    {
        public long Read;                   // bytes read so far; a file that shrank is read again
        public readonly List<Tick> Ticks = [];
        public readonly List<Pair> Pairs = [];
        public readonly List<Self> Selves = [];
        public int Unread;
    }

    /// <summary>The first local day of a period.</summary>
    public static DateTime Start(HistoryRange range, DateTime now) => range switch
    {
        HistoryRange.Today => now.Date,
        HistoryRange.Week => now.Date.AddDays(-6),
        HistoryRange.Month => now.Date.AddDays(-29),
        _ => DateTime.MinValue,
    };

    private void ReadFiles(DateTime from)
    {
        if (!Directory.Exists(directory)) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(directory, "*.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
            // A file holds what was written that local day; samples near midnight may belong to either.
            if (from > DateTime.MinValue && day < from.Date.AddDays(-1)) continue;
            seen.Add(path);
            if (!days.TryGetValue(path, out var file)) days[path] = file = new DayFile();
            ReadNew(path, file);
        }
        foreach (var gone in days.Keys.Where(k => !seen.Contains(k)).ToList()) days.Remove(gone);
    }

    private void ReadNew(string path, DayFile file)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < file.Read)
        {
            file.Read = 0;
            file.Ticks.Clear();
            file.Pairs.Clear();
            file.Selves.Clear();
            file.Unread = 0;
        }
        if (stream.Length == file.Read) return;
        stream.Position = file.Read;
        var bytes = new byte[stream.Length - file.Read];
        stream.ReadExactly(bytes);
        // Only whole lines: the game may be writing the last one right now.
        var end = Array.LastIndexOf(bytes, (byte)'\n');
        if (end < 0) return;
        var start = 0;
        while (start <= end)
        {
            var nl = Array.IndexOf(bytes, (byte)'\n', start, end - start + 1);
            var line = bytes.AsSpan(start, nl - start);
            start = nl + 1;
            if (line.Length == 0) continue;
            try
            {
                ParseLine(line, file);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
            {
                file.Unread++;
            }
        }
        file.Read += end + 1;
    }

    private void ParseLine(ReadOnlySpan<byte> line, DayFile file)
    {
        using var doc = JsonDocument.Parse(line.ToArray());
        var r = doc.RootElement;
        if (!r.TryGetProperty("t", out var type) || !r.TryGetProperty("ts", out var ts)) return;
        var local = ts.GetDateTime().ToLocalTime();
        switch (type.GetString())
        {
            case "tick":
            {
                var zone = r.TryGetProperty("zone", out var z) && z.ValueKind == JsonValueKind.String ? z.GetString()! : "";
                if (zone.Length == 0)
                {
                    var terr = (uint)Math.Max(0, Number(r, "terr"));
                    if (!areaNames.TryGetValue(terr, out zone!))
                    {
                        string? named = null;
                        try
                        {
                            named = terr > 0 ? areaName(terr) : null;
                        }
                        catch (Exception)
                        {
                            // The game data could not say; the number will do.
                        }
                        areaNames[terr] = zone = named is { Length: > 0 } ? named : terr > 0 ? $"Area {terr}" : "Unknown Area";
                    }
                }
                if (!zoneNames.TryGetValue(zone, out var interned)) zoneNames[zone] = interned = zone;

                // Frame rate only while the game window was active: in the background it is capped.
                double fps = -1;
                if (r.TryGetProperty("ft", out var ft) && Number(ft, "n") > 0 && Number(ft, "avg") > 0
                    && (!r.TryGetProperty("focus", out var focus) || focus.GetDouble() >= 0.9))
                    fps = 1000 / Number(ft, "avg");

                var gpu = r.TryGetProperty("gpu", out var g) && g.ValueKind == JsonValueKind.Object ? Number(g, "used") : -1;
                int synced = -1;
                double syncedVram = -1, syncedTris = -1;
                // Older samples have no per-character totals; their sums counted people in both plugins twice.
                if (r.TryGetProperty("all", out var all) && all.ValueKind == JsonValueKind.Object)
                    (synced, syncedVram, syncedTris) = ((int)Number(all, "chars"), Number(all, "vram"), Number(all, "tris"));

                file.Ticks.Add(new Tick(local, interned, (int)Number(r, "players"), fps, gpu > 0 ? gpu / MiB : -1,
                    synced, syncedVram >= 0 ? syncedVram / MiB : -1, syncedTris));
                break;
            }
            case "pair":
            {
                var player = $"{Text(r, "src")}/{Text(r, "pk")}";
                var vram = Number(r, "vram");
                file.Pairs.Add(new Pair(local, player, vram > 0 ? vram / MiB : -1, Number(r, "tris")));
                break;
            }
            case "self":
            {
                var vram = Number(r, "vram");
                file.Selves.Add(new Self(local, vram > 0 ? vram / MiB : -1, Number(r, "trisAll")));
                break;
            }
        }
    }

    private static double Number(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : -1;

    private static string Text(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    // ------------------------------------------------------------------ summing up

    /// <summary>Reads what is new and sums up the period. Public for testing outside the game.</summary>
    public HistoryReport Build(HistoryRange range, DateTime now)
    {
        var from = Start(range, now);
        ReadFiles(from);
        var ticks = days.Values.SelectMany(d => d.Ticks).Where(t => t.Local >= from).OrderBy(t => t.Local).ToList();
        var pairs = days.Values.SelectMany(d => d.Pairs).Where(p => p.Local >= from);
        var selves = days.Values.SelectMany(d => d.Selves).Where(s => s.Local >= from).ToList();

        // Time each sample stands for: until the next one, unless recording stopped in between.
        var weights = new TimeSpan[ticks.Count];
        var recorded = TimeSpan.Zero;
        for (var i = 0; i < ticks.Count; i++)
        {
            var gap = i + 1 < ticks.Count ? ticks[i + 1].Local - ticks[i].Local : TimeSpan.FromSeconds(5);
            weights[i] = gap > MaxGap || gap < TimeSpan.Zero ? TimeSpan.FromSeconds(5) : gap;
            recorded += weights[i];
        }

        var overall = Enum.GetValues<HistoryMetric>().ToDictionary(m => m, m => Stat.Of(ticks.Select(t => Value(t, m)).Where(v => v >= 0).ToList()));

        var buckets = Buckets(range, now, ticks.Count > 0 ? ticks[0].Local : now);
        var series = Enum.GetValues<HistoryMetric>().ToDictionary(m => m, m =>
        {
            var values = buckets.Select(_ => new List<double>()).ToList();
            var b = 0;
            foreach (var t in ticks)
            {
                while (b < buckets.Count && t.Local >= buckets[b].End) b++;
                if (b == buckets.Count) break;
                if (t.Local < buckets[b].Start) continue;
                var v = Value(t, m);
                if (v >= 0) values[b].Add(v);
            }
            return buckets.Select((k, i) => k with { Stat = Stat.Of(values[i]) }).ToList();
        });

        var zones = ticks.Select((t, i) => (t, w: weights[i])).GroupBy(x => x.t.Zone).Select(g =>
        {
            double? Avg(Func<Tick, double> f)
            {
                var v = g.Select(x => f(x.t)).Where(x => x >= 0).ToList();
                return v.Count > 0 ? v.Average() : null;
            }
            return new HistoryZone(g.Key, TimeSpan.FromTicks(g.Sum(x => x.w.Ticks)), g.Count(), g.Average(x => (double)Math.Max(0, x.t.Players)),
                Avg(t => t.Synced), Avg(t => t.GpuMiB), Avg(t => t.Fps));
        }).OrderByDescending(z => z.Recorded).ToList();

        // Each synced player once per plugin, with the most they were measured at in the period.
        var largest = new Dictionary<string, (double Vram, double Tris)>();
        foreach (var p in pairs)
        {
            var (v, t) = largest.GetValueOrDefault(p.Player, (-1, -1));
            largest[p.Player] = (Math.Max(v, p.VramMiB), Math.Max(t, p.Tris));
        }
        var playerVram = largest.Values.Select(x => x.Vram).Where(v => v > 0).ToList();
        var playerTris = largest.Values.Select(x => x.Tris).Where(v => v > 0).ToList();

        return new HistoryReport
        {
            Range = range,
            Made = now,
            First = ticks.Count > 0 ? ticks[0].Local : null,
            Last = ticks.Count > 0 ? ticks[^1].Local : null,
            Samples = ticks.Count,
            Recorded = recorded,
            Days = ticks.Select(t => t.Local.Date).Distinct().Count(),
            Overall = overall,
            Series = series,
            Zones = zones,
            Players = largest.Count,
            PlayerVram = Stat.Of([.. playerVram]),
            PlayerTris = Stat.Of([.. playerTris]),
            PlayerVramValues = playerVram,
            PlayerTrisValues = playerTris,
            YourVram = Stat.Of(selves.Select(s => s.VramMiB).Where(v => v > 0).ToList()),
            YourTris = Stat.Of(selves.Select(s => s.Tris).Where(v => v > 0).ToList()),
            UnreadLines = days.Values.Sum(d => d.Unread),
        };
    }

    private static double Value(Tick t, HistoryMetric m) => m switch
    {
        HistoryMetric.FrameRate => t.Fps,
        HistoryMetric.GameVram => t.GpuMiB,
        HistoryMetric.PlayersNearby => t.Players,
        HistoryMetric.Synced => t.Synced,
        HistoryMetric.SyncedVram => t.SyncedMiB,
        HistoryMetric.SyncedTris => t.SyncedTris,
        _ => -1,
    };

    /// <summary>
    /// The bars of a chart over time: hours of today, quarter days of the week, days of the month,
    /// and for all time days, or several days each when that would be more than 60 bars.
    /// </summary>
    private static List<HistoryBucket> Buckets(HistoryRange range, DateTime now, DateTime first)
    {
        var (start, size, count) = range switch
        {
            HistoryRange.Today => (now.Date, TimeSpan.FromHours(1), 24),
            HistoryRange.Week => (now.Date.AddDays(-6), TimeSpan.FromHours(6), 28),
            HistoryRange.Month => (now.Date.AddDays(-29), TimeSpan.FromDays(1), 30),
            _ => AllTime(now, first),
        };
        return Enumerable.Range(0, count).Select(i => new HistoryBucket(start + size * i, start + size * (i + 1), null)).ToList();
    }

    private static (DateTime, TimeSpan, int) AllTime(DateTime now, DateTime first)
    {
        var start = first.Date;
        var dayCount = (int)(now.Date - start).TotalDays + 1;
        var perBar = (dayCount + 59) / 60;
        return (start, TimeSpan.FromDays(perBar), (dayCount + perBar - 1) / perBar);
    }

    /// <summary>Players by cost, in <paramref name="count"/> bins of a round width; the last bin holds the rest.</summary>
    public static HistoryBins Bins(List<double> values, int count)
    {
        if (values.Count == 0) return new HistoryBins(1, new int[count]);
        // Wide enough that 95% of players land before the last bin.
        var sorted = values.OrderBy(v => v).ToList();
        var p95 = sorted[(int)((sorted.Count - 1) * 0.95)];
        var width = Nice(p95 / (count - 1));
        var counts = new int[count];
        foreach (var v in values) counts[Math.Min(count - 1, (int)(v / width))]++;
        return new HistoryBins(width, counts);
    }

    /// <summary>The next round number at or above <paramref name="v"/>: 1, 2, 2.5 or 5 times a power of ten.</summary>
    public static double Nice(double v)
    {
        if (v <= 0) return 1;
        var power = Math.Pow(10, Math.Floor(Math.Log10(v)));
        foreach (var step in new[] { 1, 2, 2.5, 5, 10 })
            if (v <= step * power + 1e-9) return step * power;
        return 10 * power;
    }
}
