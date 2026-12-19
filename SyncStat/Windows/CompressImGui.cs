using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace SyncStat.Windows;

/// <summary>The Compress tab of the ImGui window. Same content as the game-style page, plus the settings.</summary>
internal static class CompressImGui
{
    private static readonly Vector4 Red = new(1, 0.4f, 0.4f, 1);
    private static readonly Vector4 Orange = new(1, 0.7f, 0.3f, 1);

    private static string? backupEdit;

    public static void Draw(TextureCompressor c, System.Action browse)
    {
        var (status, level) = CompressText.Status(c);
        if (level == 2) ImGui.TextColored(Red, status);
        else if (level == 1) ImGui.TextColored(Orange, status);
        else ImGui.TextUnformatted(status);

        if (c.Summary is { } s)
        {
            var kept = CompressText.Kept(s)[0];
            if (kept.Length > 0) ImGui.TextDisabled(kept);
            var (where, problem) = CompressText.Backup(s);
            if (problem == 2) ImGui.TextColored(Red, where[0]);
            else ImGui.TextDisabled(where[0]);
        }

        using (ImRaii.Disabled(c.Busy || !c.Available))
        {
            if (ImGui.Button("Scan")) c.Scan();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("Count the uncompressed textures in your mods. Nothing is changed.");
            ImGui.SameLine();
            if (ImGui.Button("Compress All")) c.CompressAll();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(CompressText.CompressHelp);
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(!c.CanStop))
        {
            if (ImGui.Button("Stop")) c.Stop();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(CompressText.StopHelp);
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(!c.CanUndo))
        {
            if (ImGui.Button("Undo Last Run")) c.UndoLastRun();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(CompressText.UndoHelp);
        }
        if (c.Busy)
        {
            ImGui.ProgressBar(c.Progress?.Fraction ?? 0, new Vector2(-1, 0), "");
            ImGui.TextUnformatted(CompressText.Progress(c));
        }
        else
        {
            ImGui.TextDisabled(CompressText.Progress(c));
        }

        ImGui.Separator();
        var settings = c.Settings;
        var automatic = settings.Automatic;
        if (ImGui.Checkbox("Compress new mods automatically.", ref automatic)) c.SetAutomatic(automatic);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(CompressText.AutomaticHelp);
        var redraw = settings.RedrawWhenDone;
        if (ImGui.Checkbox("Redraw characters when done.", ref redraw))
        {
            settings.RedrawWhenDone = redraw;
            c.SaveSettings();
        }

        backupEdit ??= settings.BackupFolder;
        if (ImGui.Button("Browse")) browse();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##backup", "Backup folder (empty: default)", ref backupEdit, 512);
        if (ImGui.IsItemDeactivatedAfterEdit()) c.SetBackupFolder(backupEdit);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(CompressText.BackupHelp);
        if (!ImGui.IsItemActive()) backupEdit = settings.BackupFolder;
        if (c.BackupAnswer is { } answer)
        {
            if (answer.Level == 2) ImGui.TextColored(Red, answer.Text);
            else ImGui.TextDisabled(answer.Text);
        }

        ImGui.Separator();
        if (c.LastRun is not { } run)
        {
            ImGui.TextDisabled("Nothing has been compressed this session.");
            return;
        }
        ImGui.TextUnformatted(CompressText.RunLine(run));
        using var table = ImRaii.Table("compressed", CompressText.RunHeaders.Length,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable, new Vector2(0, -1));
        if (!table.Success) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        foreach (var h in CompressText.RunHeaders) ImGui.TableSetupColumn(h);
        ImGui.TableHeadersRow();
        foreach (var m in run.Results)
        {
            ImGui.TableNextRow();
            foreach (var cell in CompressText.RunCells(m))
            {
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(cell);
            }
            if (m.Note.Length > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(m.Note);
        }
    }
}
