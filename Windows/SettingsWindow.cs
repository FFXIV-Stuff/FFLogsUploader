using System;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using FFLogsPlugin.Helpers;
using FFLogsPlugin.Services;

namespace FFLogsPlugin.Windows;

public sealed class SettingsWindow : Window, IDisposable
{
    private readonly Plugin plugin;
    private readonly FileDialogManager fileDialogManager = new();
    private string defaultFolder;
    private string cleanupStatus = string.Empty;
    private bool cleanupRunning;

    public SettingsWindow(Plugin plugin)
        : base("FFLogs Uploader Settings##FFLogsSettings", ImGuiWindowFlags.NoCollapse)
    {
        this.plugin = plugin;
        defaultFolder = plugin.Configuration.DefaultLogDirectory;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(520, 260),
            MaximumSize = new Vector2(760, 520)
        };
    }

    public override void OnOpen()
    {
        defaultFolder = plugin.Configuration.DefaultLogDirectory;
    }

    public override void Draw()
    {
        fileDialogManager.Draw();

        ImGui.Text("Default ACT log folder");
        ImGui.SetNextItemWidth(-90);
        if (ImGui.InputText("##defaultLogFolder", ref defaultFolder, 512))
            SaveDefaultFolder();
        ImGui.SameLine();
        if (ImGui.Button("Browse"))
        {
            fileDialogManager.OpenFolderDialog("Select ACT Log Folder", (success, path) =>
            {
                if (!success || string.IsNullOrWhiteSpace(path))
                    return;
                defaultFolder = path;
                SaveDefaultFolder();
            }, Directory.Exists(defaultFolder) ? defaultFolder : null);
        }

        if (ImGui.Button("Auto-detect"))
        {
            var detected = LogFileHelper.AutoDetectLogDirectory();
            cleanupStatus = string.IsNullOrEmpty(detected)
                ? "Could not find an ACT FFXIVLogs or IINACT log folder."
                : $"Default folder detected: {detected}";
            if (!string.IsNullOrEmpty(detected))
            {
                defaultFolder = detected;
                SaveDefaultFolder();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Clear"))
        {
            defaultFolder = string.Empty;
            SaveDefaultFolder();
        }

        if (!string.IsNullOrWhiteSpace(defaultFolder) && !Directory.Exists(defaultFolder))
            ImGui.TextColored(new Vector4(1f, 0.35f, 0.35f, 1f), "This folder does not exist.");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.Text("Log cleanup");

        var cleanupEnabled = plugin.Configuration.CleanupOldLogs;
        if (ImGui.Checkbox("Move old ACT logs to the Recycle Bin when the plugin starts", ref cleanupEnabled))
        {
            plugin.Configuration.CleanupOldLogs = cleanupEnabled;
            plugin.Configuration.Save();
        }

        var days = plugin.Configuration.LogRetentionDays;
        ImGui.SetNextItemWidth(120);
        if (ImGui.InputInt("Keep logs for this many days", ref days))
        {
            plugin.Configuration.LogRetentionDays = Math.Clamp(days, 1, 3650);
            plugin.Configuration.Save();
        }

        ImGui.TextDisabled("Only logs older than this limit are moved; the newest log is always kept.");
        ImGui.TextDisabled($"Total moved to Recycle Bin: {FormatBytes(plugin.Configuration.TotalDeletedLogBytes)}");
        ImGui.BeginDisabled(cleanupRunning || !Directory.Exists(defaultFolder));
        if (ImGui.Button(cleanupRunning ? "Moving..." : "Move old logs to Recycle Bin"))
            ImGui.OpenPopup("Confirm log cleanup");
        ImGui.EndDisabled();

        if (ImGui.BeginPopupModal("Confirm log cleanup", ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextWrapped($"Move .log files older than {plugin.Configuration.LogRetentionDays} days to the Recycle Bin from:\n{defaultFolder}");
            ImGui.Spacing();
            if (ImGui.Button("Move old logs", new Vector2(140, 0)))
            {
                ImGui.CloseCurrentPopup();
                _ = RunCleanupAsync();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel", new Vector2(100, 0)))
                ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }

        if (!string.IsNullOrEmpty(cleanupStatus))
        {
            ImGui.Spacing();
            ImGui.TextWrapped(cleanupStatus);
        }
    }

    private void SaveDefaultFolder()
    {
        plugin.Configuration.DefaultLogDirectory = defaultFolder.Trim();
        plugin.Configuration.Save();
    }

    private async System.Threading.Tasks.Task RunCleanupAsync()
    {
        cleanupRunning = true;
        cleanupStatus = "Moving old logs to the Recycle Bin...";
        try
        {
            var result = await LogCleanupService.RecycleOldLogsAsync(
                defaultFolder, plugin.Configuration.LogRetentionDays);
            plugin.Configuration.TotalDeletedLogBytes += result.RecycledBytes;
            plugin.Configuration.Save();
            cleanupStatus = result.RecycledFiles == 0
                ? "No old logs were found."
                : $"Moved {result.RecycledFiles} log(s) ({FormatBytes(result.RecycledBytes)}) to the Recycle Bin.";
        }
        catch (Exception ex)
        {
            cleanupStatus = $"Cleanup failed: {ex.Message}";
            Plugin.Log.Error(ex, "Manual ACT log recycling failed");
        }
        finally
        {
            cleanupRunning = false;
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }

    public void Dispose()
    {
    }
}
