using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace SyncStat.Windows;

public sealed class MainWindow : Window
{
    private static readonly Vector4 Red = new(1, 0.4f, 0.4f, 1);
    private static readonly Vector4 Orange = new(1, 0.7f, 0.3f, 1);
    private static readonly Vector4 Green = new(0.5f, 1, 0.5f, 1);

    private readonly Plugin plugin;
    private readonly Action useGameUi;
    private readonly HistoryImGui history;

    public MainWindow(Plugin plugin, Action useGameUi) : base("SyncStat##SyncStat")
    {
        this.plugin = plugin;
        this.useGameUi = useGameUi;
        history = new HistoryImGui(plugin.History);
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(560, 360), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
    }

    private static string MiB(long bytes) => bytes < 0 ? "-" : $"{bytes / 1048576.0:F0}";
    private static string MiB1(long bytes) => bytes < 0 ? "-" : $"{bytes / 1048576.0:F1}";
    private static string KTris(long tris) => tris < 0 ? "-" : tris < 10_000 ? $"{tris}" : $"{tris / 1000.0:F0}k";

    public override void OnClose() => plugin.Self.AutoRefresh = false;

    public override void Draw()
    {
        plugin.Self.AutoRefresh = false;
        // Text longer than the window goes on in the next line instead of past the edge.
        ImGui.PushTextWrapPos(0);
        DrawTabs();
        ImGui.PopTextWrapPos();
    }

    private void DrawTabs()
    {
        using var bar = ImRaii.TabBar("tabs");
        if (!bar.Success) return;
        if (ImGui.TabItemButton("Game Window", ImGuiTabItemFlags.Trailing)) useGameUi();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Show SyncStat as a game-style window instead");
        using (var t = ImRaii.TabItem("Overview"))
        {
            if (t.Success) DrawLive();
        }
        using (var t = ImRaii.TabItem("Duplicates"))
        {
            if (t.Success) DrawDuplicates();
        }
        using (var t = ImRaii.TabItem("Your Character"))
        {
            if (t.Success)
            {
                plugin.Self.AutoRefresh = true;
                DrawSelf();
            }
        }
        using (var t = ImRaii.TabItem("Compress"))
        {
            if (t.Success) CompressImGui.Draw(plugin.Compressor, plugin.BrowseBackupFolder);
        }
        using (var t = ImRaii.TabItem("History"))
        {
            if (t.Success) history.Draw();
        }
    }

    // ------------------------------------------------------------------ Live

    private void DrawLive()
    {
        var cfg = plugin.Configuration;
        var s = plugin.Sampler;

        var enabled = cfg.Enabled;
        if (ImGui.Checkbox("Record samples", ref enabled)) { cfg.Enabled = enabled; cfg.Save(); }
        ImGui.SameLine();
        var skip = cfg.SkipInDuty;
        if (ImGui.Checkbox("Skip in duties", ref skip)) { cfg.SkipInDuty = skip; cfg.Save(); }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120);
        var interval = cfg.IntervalSeconds;
        if (ImGui.SliderInt("Interval (s)", ref interval, 1, 60)) { cfg.IntervalSeconds = interval; cfg.Save(); }
        ImGui.SameLine();
        if (ImGui.Button("Sample now")) s.SampleNow();

        ImGui.TextDisabled($"Output: {SyncStat.Textures.HostPath.Show(plugin.Writer.Directory)}  ({plugin.Writer.LinesWritten} lines this session)");
        if (plugin.Writer.LastError != null) ImGui.TextColored(Red, $"Write error: {plugin.Writer.LastError}");
        if (s.SkipReason != null) ImGui.TextDisabled(s.SkipReason);
        else if (s.LastSampleUtc != default)
            ImGui.TextDisabled($"Last sample {(DateTime.UtcNow - s.LastSampleUtc).TotalSeconds:F0}s ago, {s.LastPlayersInTable} other players in object table");

        ImGui.Separator();
        if (s.LastGpu is { } g)
        {
            var spill = g.NonLocalUsed > 0 ? $", spilled to RAM {MiB((long)g.NonLocalUsed)} MiB" : "";
            ImGui.Text($"Game VRAM (driver): {MiB((long)g.LocalUsed)} / {MiB((long)g.LocalBudget)} MiB budget{spill}");
        }
        else ImGui.TextDisabled($"Game VRAM: unavailable ({s.GpuError ?? "no reading yet"})");
        if (s.LastCombined is { } c)
            ImGui.Text($"Synced characters (counted once): {c.Characters}, {c.InBoth} in both plugins | est. VRAM {MiB(c.VramBytes)} MiB | tris {KTris(c.Tris)}");
        ImGui.TextDisabled($"Zone: {s.LastZone}   window focused {s.LastFocus * 100:F0}% of last interval");
        foreach (var src in s.Sources)
        {
            ImGui.TextColored(src.Bound ? Green : Orange, $"{src.Key} ({src.LoadedVersion ?? "?"}): {src.Status}");
            if (s.LastTotals.TryGetValue(src.Key, out var t))
            {
                var eff = src.Key == "lightless" ? $", after downscale {MiB(t.EffectiveVramBytes)} MiB" : "";
                ImGui.Text($"  visible {t.Visible}, applied {t.Applied}, paused {t.Paused} | VRAM {MiB(t.VramBytes)} MiB{eff} | tris {KTris(t.Tris)}");
            }
        }

        ImGui.Separator();
        using var table = ImRaii.Table("pairs", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable, new Vector2(0, -1));
        if (!table.Success) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Source");
        ImGui.TableSetupColumn("Player (not saved)");
        ImGui.TableSetupColumn("VRAM MiB");
        ImGui.TableSetupColumn("Eff. MiB");
        ImGui.TableSetupColumn("Tris");
        ImGui.TableSetupColumn("State");
        ImGui.TableHeadersRow();

        var rows = s.LastReadings.SelectMany(kv => kv.Value.Select(p => (src: kv.Key, p))).OrderByDescending(r => r.p.VramBytes);
        foreach (var (src, p) in rows)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(src);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(p.Name);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(MiB(p.VramBytes));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(MiB(p.EffectiveVramBytes));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(KTris(p.Tris));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(p.Paused ? "paused" : p.Direct ? "direct" : "");
        }
    }

    // ------------------------------------------------------------------ Duplicates

    private void DrawDuplicates()
    {
        var cfg = plugin.Configuration;
        var guard = plugin.Guard;

        var on = cfg.PauseDuplicatesInLightless;
        using (ImRaii.Disabled(guard.LeftToSyncHook))
        if (ImGui.Checkbox("Pause people synced by both plugins in Lightless (30 min, renewed)", ref on))
        {
            cfg.PauseDuplicatesInLightless = on;
            cfg.Save();
        }
        ImGui.TextWrapped(
            "When someone on screen is synced by both PlayerSync and Lightless (any pairing: direct, syncshell, zone sync), " +
            "SyncStat pauses them in Lightless for 30 minutes, so only PlayerSync syncs them. " +
            "While PlayerSync keeps syncing them the pause is renewed. If they are still around but PlayerSync stops syncing them, " +
            "Lightless is resumed within 2 minutes and they are left alone for 30 minutes. If they leave, the pause runs out by itself. " +
            "If you resume someone yourself, SyncStat leaves them alone until it is reloaded. " +
            "A Lightless pause is stored on its server, so the other person can see it.");
        ImGui.TextColored(guard.LeftToSyncHook || cfg.PauseDuplicatesInLightless ? Green : Orange, guard.Status);
        if (guard.PausedThisSession > 0) ImGui.TextDisabled($"Paused this session: {guard.PausedThisSession}");

        ImGui.Separator();
        ImGui.Text("Paused in Lightless by SyncStat");
        var managed = guard.ManagedPairs.OrderBy(m => m.ExpiresUtc).ToList();
        if (managed.Count == 0) ImGui.TextDisabled("  nobody");
        else
        {
            using var t = ImRaii.Table("managed", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable);
            if (t.Success)
            {
                ImGui.TableSetupColumn("Player");
                ImGui.TableSetupColumn("Paused");
                ImGui.TableSetupColumn("Runs out in");
                ImGui.TableSetupColumn("Renewed");
                ImGui.TableSetupColumn("");
                ImGui.TableHeadersRow();
                var now = DateTime.UtcNow;
                foreach (var m in managed)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(m.Name);
                    ImGui.TableNextColumn(); ImGui.TextUnformatted($"{(now - m.PausedUtc).TotalMinutes:F0} min ago");
                    ImGui.TableNextColumn(); ImGui.TextUnformatted($"{Math.Max(0, (m.ExpiresUtc - now).TotalMinutes):F0} min");
                    ImGui.TableNextColumn(); ImGui.TextUnformatted($"{m.Renewals}x");
                    ImGui.TableNextColumn();
                    if (ImGui.SmallButton($"Resume in Lightless##{m.LlUid}")) guard.ResumeNow(m.LlUid);
                }
            }
        }
        if (guard.UserResumed.Count > 0)
            ImGui.TextDisabled($"Left alone this session (you resumed them): {guard.UserResumed.Count}");

        ImGui.Separator();
        ImGui.Text("On screen and synced by both right now");
        var dups = guard.Duplicates;
        if (dups.Count == 0) ImGui.TextDisabled("  nobody");
        else
        {
            using var t = ImRaii.Table("dups", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable);
            if (t.Success)
            {
                ImGui.TableSetupColumn("Player (not saved)");
                ImGui.TableSetupColumn("State");
                ImGui.TableHeadersRow();
                foreach (var d in dups)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(d.Name);
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(d.State);
                }
            }
        }
    }

    // ------------------------------------------------------------------ Me

    private void DrawSelf()
    {
        var self = plugin.Self;
        if (ImGui.Button("Analyse now")) self.Request();
        ImGui.SameLine();
        ImGui.TextDisabled(self.Busy ? "analysing…" : "refreshes every 15 s while this tab is open");
        if (self.Error != null) ImGui.TextColored(Red, self.Error);

        if (self.Last is not { } r)
        {
            ImGui.TextDisabled("No analysis yet.");
            return;
        }

        ImGui.Separator();
        ImGui.TextDisabled("Counted the way sync plugins count you: modded files only (vanilla gear is shared game data).");
        DrawMeter("VRAM", r.Vram, $"{MiB(r.Vram)} MiB", r.PlayerSync, r.Lightless, true);
        DrawMeter("Triangles (PlayerSync: every triangle)", r.TrisAll, KTris(r.TrisAll), r.PlayerSync, null, false);
        DrawMeter("Triangles (Lightless: only shown parts)", r.TrisDrawn, KTris(r.TrisDrawn), null, r.Lightless, false);
        var hidden = r.TrisAll - r.TrisDrawn;
        if (hidden > 0)
            ImGui.TextDisabled($"  {KTris(hidden)} triangles sit in parts your mod options hide: PlayerSync still counts them.");
        ImGui.TextDisabled($"  Vanilla models on you: {KTris(r.VanillaTris)} triangles (not counted by sync plugins).");
        if (r.SaveAsBc7 > 0)
            ImGui.TextColored(Orange, $"Uncompressed textures: {MiB(r.SaveAsBc7)} MiB would be saved as BC7 (the Compress tab converts them).");
        if (r.Errors > 0) ImGui.TextColored(Orange, $"{r.Errors} files could not be read (hover the rows marked !).");

        var nearby = NearbyVram();
        if (nearby.Count >= 5)
        {
            var heavier = nearby.Count(v => v < r.Vram) * 100 / nearby.Count;
            ImGui.TextDisabled($"Synced players around you now: {nearby.Count}, median {MiB(Median(nearby))} MiB. You use more VRAM than {heavier}% of them.");
        }

        ImGui.Separator();
        using var bar = ImRaii.TabBar("selftabs");
        if (!bar.Success) return;
        using (var t = ImRaii.TabItem("By Item")) { if (t.Success) DrawSlots(r); }
        using (var t = ImRaii.TabItem("By Mod")) { if (t.Success) DrawMods(r); }
        using (var t = ImRaii.TabItem("Textures")) { if (t.Success) DrawTextures(r); }
        using (var t = ImRaii.TabItem("Models")) { if (t.Success) DrawModels(r); }
    }

    private static void DrawMeter(string label, long value, string shown, Thresholds? ps, Thresholds? ll, bool vram)
    {
        var parts = new List<string>();
        var color = Green;
        void Check(string who, Thresholds t)
        {
            if (!t.Found) return;
            var w = vram ? t.WarnMiB : t.WarnKTris;
            var p = vram ? t.PauseMiB : t.PauseKTris;
            var scale = vram ? 1048576L : 1000L;
            var unit = vram ? " MiB" : "k";
            string verdict;
            if (p > 0 && value > p * scale) { verdict = "over pause"; color = Red; }
            else if (w > 0 && value > w * scale) { verdict = "over warn"; if (color != Red) color = Orange; }
            else verdict = p > 0 ? $"{value * 100 / (p * scale)}% of pause" : "ok";
            parts.Add($"{who} warn {w}{unit} / pause {p}{unit}: {verdict}");
        }
        if (ps != null) Check("your PlayerSync", ps);
        if (ll != null) Check("your Lightless", ll);
        ImGui.TextColored(color, $"{label}: {shown}");
        if (parts.Count > 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled($"  ({string.Join("; ", parts)})");
        }
    }

    private List<long> NearbyVram()
    {
        // Counted once per character (largest of the two plugins' figures).
        var byChar = new Dictionary<long, long>();
        foreach (var list in plugin.Sampler.LastReadings.Values)
        {
            foreach (var p in list)
            {
                if (!p.Visible || p.Paused || p.VramBytes < 0 || p.Address == 0) continue;
                byChar[p.Address] = Math.Max(byChar.GetValueOrDefault(p.Address), p.VramBytes);
            }
        }
        return byChar.Values.ToList();
    }

    private static long Median(List<long> v)
    {
        var s = v.OrderBy(x => x).ToList();
        return s[s.Count / 2];
    }

    private static void FileTooltip(SelfFile f)
    {
        if (!ImGui.IsItemHovered()) return;
        var extra = f.Error != null ? $"\nError: {f.Error}" : "";
        ImGui.SetTooltip($"{f.GamePath}\n{f.ActualPath}{extra}");
    }

    private static void DrawSlots(SelfReport r)
    {
        using var table = ImRaii.Table("slots", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable, new Vector2(0, -1));
        if (!table.Success) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Item / part", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("VRAM MiB");
        ImGui.TableSetupColumn("Tris all");
        ImGui.TableSetupColumn("Tris shown");
        ImGui.TableSetupColumn("Vanilla tris");
        ImGui.TableSetupColumn("Mods", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        var i = 0;
        foreach (var slot in r.Slots)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var label = slot.Owner == "You" ? slot.Name : $"{slot.Name} ({slot.Owner})";
            using var node = ImRaii.TreeNode($"{label}##slot{i++}", ImGuiTreeNodeFlags.SpanFullWidth);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(MiB1(slot.Vram));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(KTris(slot.TrisAll));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(KTris(slot.TrisDrawn));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(KTris(slot.VanillaTris));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(string.Join(", ", slot.Mods));
            if (!node.Success) continue;

            foreach (var f in slot.Files.Where(f => f.Ext is "tex" or "mdl").OrderByDescending(f => Math.Max(f.VramBytes, 0)).ThenByDescending(f => f.TrisAll))
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var tag = f.Error != null ? "! " : "";
                var desc = f.Ext == "tex" && f.Width > 0 ? $" {f.Width}x{f.Height} {f.Format}" : "";
                ImGui.TextDisabled($"    {tag}{System.IO.Path.GetFileName(f.GamePath)}{desc}");
                FileTooltip(f);
                ImGui.TableNextColumn(); ImGui.TextDisabled(f.Modded && f.VramBytes >= 0 ? MiB1(f.VramBytes) : "");
                ImGui.TableNextColumn(); ImGui.TextDisabled(f.Modded && f.TrisAll >= 0 ? KTris(f.TrisAll) : "");
                ImGui.TableNextColumn(); ImGui.TextDisabled(f.Modded && f.TrisDrawn >= 0 ? KTris(f.TrisDrawn) : "");
                ImGui.TableNextColumn(); ImGui.TextDisabled(!f.Modded && f.TrisAll >= 0 ? KTris(f.TrisAll) : "");
                ImGui.TableNextColumn(); ImGui.TextDisabled(f.Mod);
            }
        }
    }

    private static void DrawMods(SelfReport r)
    {
        using var table = ImRaii.Table("mods", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable, new Vector2(0, -1));
        if (!table.Success) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Mod", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("VRAM MiB");
        ImGui.TableSetupColumn("Tris all");
        ImGui.TableSetupColumn("Tris shown");
        ImGui.TableSetupColumn("Textures");
        ImGui.TableSetupColumn("Models");
        ImGui.TableSetupColumn("BC7 saves");
        ImGui.TableHeadersRow();
        foreach (var m in r.Mods)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(m.Mod);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(MiB1(m.Vram));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(KTris(m.TrisAll));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(KTris(m.TrisDrawn));
            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{m.Textures}");
            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{m.Models}");
            ImGui.TableNextColumn(); ImGui.TextUnformatted(m.SaveAsBc7 > 0 ? $"{MiB(m.SaveAsBc7)} MiB" : "");
        }
    }

    private static void DrawTextures(SelfReport r)
    {
        using var table = ImRaii.Table("tex", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable, new Vector2(0, -1));
        if (!table.Success) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Texture", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Size");
        ImGui.TableSetupColumn("Format");
        ImGui.TableSetupColumn("MiB");
        ImGui.TableSetupColumn("BC7 saves");
        ImGui.TableSetupColumn("Mod", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();
        foreach (var f in r.Files.Where(f => f.Modded && f.Ext == "tex").OrderByDescending(f => f.VramBytes))
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted((f.Error != null ? "! " : "") + f.GamePath); FileTooltip(f);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(f.Width > 0 ? $"{f.Width}x{f.Height}" : "");
            ImGui.TableNextColumn(); ImGui.TextUnformatted(f.Format);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(MiB1(f.VramBytes));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(f.KeptForQuality ? "Kept" : f.SaveAsBc7 > 0 ? MiB1(f.SaveAsBc7) : "");
            ImGui.TableNextColumn(); ImGui.TextUnformatted(f.Mod);
        }
    }

    private static void DrawModels(SelfReport r)
    {
        using var table = ImRaii.Table("mdl", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable, new Vector2(0, -1));
        if (!table.Success) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Model", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Tris all");
        ImGui.TableSetupColumn("Tris shown");
        ImGui.TableSetupColumn("Hidden");
        ImGui.TableSetupColumn("Mod", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();
        foreach (var f in r.Files.Where(f => f.Ext == "mdl").OrderByDescending(f => f.Modded).ThenByDescending(f => f.TrisAll))
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var text = (f.Error != null ? "! " : "") + f.GamePath;
            if (f.Modded) ImGui.TextUnformatted(text); else ImGui.TextDisabled(text);
            FileTooltip(f);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(KTris(f.TrisAll));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(KTris(f.TrisDrawn));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(f.TrisAll > f.TrisDrawn && f.TrisDrawn >= 0 ? KTris(f.TrisAll - f.TrisDrawn) : "");
            ImGui.TableNextColumn(); ImGui.TextUnformatted(f.Mod);
        }
    }
}
