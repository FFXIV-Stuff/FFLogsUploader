using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using FFLogsPlugin.Helpers;
using FFLogsPlugin.Models;
using FFLogsPlugin.Services;
using Dalamud.Game;
using Dalamud.Interface;
using ContentFinderCondition = Lumina.Excel.Sheets.ContentFinderCondition;
using ContentUICategory = Lumina.Excel.Sheets.ContentUICategory;
using TerritoryType = Lumina.Excel.Sheets.TerritoryType;

namespace FFLogsPlugin.Windows;

public class MainWindow : Window, IDisposable
{
    private readonly Plugin plugin;

    private readonly FileDialogManager fileDialogManager = new();

    private string logPath = string.Empty;
    private int selectedGuildIndex = 0;
    private int selectedRegion = 0;
    private int selectedVisibility = 1;
    private string description = string.Empty;
    private bool uploadPreviousFights = true;

    private volatile string statusMessage = string.Empty;
    private volatile bool isProcessing = false;
    private readonly System.Threading.SemaphoreSlim instanceExitLock = new(1, 1);
    private readonly System.Threading.CancellationTokenSource instanceExitCancellation = new();

    private readonly string[] visibilities = { "Public", "Private", "Unlisted" };

    public MainWindow(Plugin plugin)
        : base("FFLogs Uploader##FFLogsMain")
    {
        this.plugin = plugin;

        TitleBarButtons.Add(new TitleBarButton
        {
            Icon = FontAwesomeIcon.Cog,
            IconOffset = new Vector2(2, 2),
            Click = mouseButton =>
            {
                if (mouseButton == ImGuiMouseButton.Left)
                    plugin.ShowSettingsWindow();
            },
            ShowTooltip = () => ImGui.SetTooltip("Open settings window")
        });

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(500, 400),
            MaximumSize = new Vector2(800, 700)
        };

        logPath = !string.IsNullOrEmpty(plugin.Configuration.DefaultLogDirectory)
                  && System.IO.Directory.Exists(plugin.Configuration.DefaultLogDirectory)
            ? plugin.Configuration.DefaultLogDirectory
            : plugin.Configuration.LogDirectory;

        // Auto-detect if empty OR if saved path is invalid
        if (string.IsNullOrEmpty(logPath) || !LogFileHelper.IsValidLogPath(logPath))
        {
            logPath = LogFileHelper.AutoDetectLogDirectory();
            if (!string.IsNullOrEmpty(logPath))
            {
                plugin.Configuration.LogDirectory = logPath;
                plugin.Configuration.Save();
            }
        }

        // Auto-populate with the latest log file for easier manual upload
        if (!string.IsNullOrEmpty(logPath) && System.IO.Directory.Exists(logPath))
        {
            var latestFile = LogFileHelper.GetLatestLogFileFromPath(logPath);
            if (latestFile != logPath)
            {
                logPath = latestFile;
            }
        }

        fileDialogManager.GetDefaultSortOrder = () => (FileDialog.SortingField)plugin.Configuration.FileDialogSort;
        fileDialogManager.SetDefaultSortOrder = field =>
        {
            plugin.Configuration.FileDialogSort = (int)field;
            plugin.Configuration.Save();
        };

        selectedRegion = FFLogsRegionExtensions.ApiValueToComboIndex(plugin.Configuration.Region);
        selectedVisibility = plugin.Configuration.Visibility;
    }

    public void Dispose()
    {
        instanceExitCancellation.Cancel();
    }

    private bool HasDefaultFolder =>
        System.IO.Directory.Exists(plugin.Configuration.DefaultLogDirectory);

    public override void OnOpen()
    {
        if (HasDefaultFolder && !isProcessing && !isScanning && scannedRaids == null)
            logPath = LogFileHelper.GetLatestLogFileFromPath(plugin.Configuration.DefaultLogDirectory);
    }

    public override void Draw()
    {
        fileDialogManager.Draw();

        DrawHeader();
        ImGui.Separator();

        if (ImGui.BeginTabBar("FFLogsTabs"))
        {
            if (ImGui.BeginTabItem("Live Log"))
            {
                DrawLiveLogTab();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Upload a Log"))
            {
                DrawUploadTab();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawHeader()
    {
        var displayName = plugin.FFLogsService.Username ?? plugin.Configuration.Email ?? "Unknown";
        ImGui.Text($"Logged in as: {displayName}");
        ImGui.SameLine(ImGui.GetWindowWidth() - 80);
        if (ImGui.Button("Log Out"))
        {
            plugin.FFLogsService.Logout();
            plugin.ShowLoginWindow();
        }
    }

    private void DrawLiveLogTab()
    {
        ImGui.Spacing();
        ImGui.Text("Choose the directory that the ACT FFXIV plug-in writes logs to:");
        ImGui.SetNextItemWidth(-80);
        
        if (plugin.FFLogsService.IsLiveLogging)
            ImGui.BeginDisabled();
        
        ImGui.InputText("##logdir", ref logPath, 512);
        ImGui.SameLine();
        if (ImGui.Button("Browse##dir"))
        {
            fileDialogManager.OpenFolderDialog(
                "Select Log Directory",
                (success, path) =>
                {
                    if (success && !string.IsNullOrEmpty(path))
                        logPath = path;
                },
                GetDialogStartPath());
        }

        if (plugin.FFLogsService.IsLiveLogging)
            ImGui.EndDisabled();

        ImGui.Spacing();

        if (plugin.FFLogsService.IsLiveLogging)
            ImGui.BeginDisabled();

        DrawSharedOptions();
        ImGui.Spacing();

        ImGui.Checkbox("Include the Entire File in the Report", ref uploadPreviousFights);

        var autoStart = plugin.Configuration.AutoStartLiveLog;
        if (ImGui.Checkbox("Start live logging automatically when the game opens", ref autoStart))
        {
            plugin.Configuration.AutoStartLiveLog = autoStart;
            SaveConfig();
        }
        
        if (plugin.FFLogsService.IsLiveLogging)
            ImGui.EndDisabled();
            
        ImGui.Spacing();

        if (plugin.FFLogsService.IsLiveLogging)
        {
            ImGui.TextColored(new Vector4(0.2f, 0.8f, 0.2f, 1.0f), 
                $"● Live logging active - {plugin.FFLogsService.LiveFightCount} fight(s) uploaded");
            ImGui.Text($"Report: {plugin.FFLogsService.CurrentReportCode ?? "unknown"}");
            ImGui.Spacing();
            
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.7f, 0.2f, 0.2f, 1.0f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.8f, 0.3f, 0.3f, 1.0f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.9f, 0.1f, 0.1f, 1.0f));
            
            if (ImGui.Button("Stop Live Logging", new Vector2(-1, 40)))
            {
                plugin.FFLogsService.StopLiveLog();
            }
            
            ImGui.PopStyleColor(3);
            
            if (plugin.FFLogsService.LiveFightCount > 0 && !string.IsNullOrEmpty(plugin.FFLogsService.CurrentReportCode))
            {
                ImGui.Spacing();
                if (ImGui.Button("View Parses", new Vector2(-1, 30)))
                {
                    plugin.ShowParseViewer(plugin.FFLogsService.CurrentReportCode);
                }
            }
        }
        else
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.2f, 0.5f, 0.2f, 1.0f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.3f, 0.6f, 0.3f, 1.0f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.1f, 0.7f, 0.1f, 1.0f));
            
            if (ImGui.Button("Start Live Logging", new Vector2(-1, 40)))
            {
                StartLiveLog();
            }
            
            ImGui.PopStyleColor(3);
        }
    }

    private void DrawUploadTab()
    {
        ImGui.Spacing();
        ImGui.Text("Choose the file you want to upload:");
        ImGui.SetNextItemWidth(-80);
        ImGui.InputText("##logfile", ref logPath, 512);
        ImGui.SameLine();
        if (ImGui.Button("Browse##file"))
        {
            fileDialogManager.OpenFileDialog(
                "Select Log File",
                "Log files{.log},All files{.*}",
                (success, paths) =>
                {
                    if (success && paths.Count > 0)
                        logPath = paths[0];
                },
                1,
                GetDialogStartPath());
        }

        DrawLogList();

        lock (scanStateLock)
        {
            if (logPath != scannedPath)
            {
                scannedRaids = null;
                selectedRaidIdx.Clear();
            }
        }

        ImGui.Spacing();
        DrawSharedOptions();
        ImGui.Spacing();

        var autoUpload = plugin.Configuration.AutoUploadNewLogs;
        if (ImGui.Checkbox("Automatically upload new unfiltered fights after leaving an instance", ref autoUpload))
        {
            plugin.Configuration.AutoUploadNewLogs = autoUpload;
            plugin.Configuration.Save();
        }

        ImGui.Spacing();

        DrawRaidSelection();
        ImGui.Spacing();

        DrawGoButton("Go!", StartUpload);

        DrawStatus();
    }

    private List<ParserService.ScannedRaid>? scannedRaids;
    private string scannedPath = string.Empty;
    private HashSet<int> selectedRaidIdx = new();
    private readonly object scanStateLock = new();
    private bool isScanning = false;

    private static string FormatRaidTime(long ms)
        => ms > 100_000_000_000
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("MMM d HH:mm:ss")
            : $"{ms / 1000}s";

    private List<(long Start, long End)> remoteFights = new();

    private int PullsOnFFLogs(ParserService.ScannedRaid r)
        => r.PullStarts.Count(t => remoteFights.Any(f => t >= f.Start - 15000 && t <= f.End));

    private int SegmentState(string path, ParserService.ScannedRaid r)
    {
        var found = PullsOnFFLogs(r);
        if (found > 0 && found >= r.PullStarts.Count)
            return 2;
        var fromSite = found > 0 || remoteFights.Any(f => f.Start < r.EndMs && f.End > r.StartMs) ? 1 : 0;

        if (!plugin.Configuration.UploadedLogs.TryGetValue(System.IO.Path.GetFileName(path), out var rec))
            return fromSite;
        if (rec.Ranges.Any(u => r.StartMs >= u.StartMs - 1000 && r.EndMs <= u.EndMs + 1000))
            return 2;
        return rec.Ranges.Any(u => r.StartMs < u.EndMs && r.EndMs > u.StartMs) ? 1 : fromSite;
    }

    private static readonly string[] FightTypes = { "Ultimate", "Savage", "Extreme", "Unreal", "Chaotic", "Criterion", "Deep Dungeon", "Other" };

    private static readonly string[] DeepDungeons = { "Palace of the Dead", "Heaven-on-High", "Eureka Orthos", "Pilgrim's Traverse" };
    private static readonly Dictionary<uint, string?> FightTypeCache = new();
    private static readonly object FightTypeCacheLock = new();

    private static string? FightTypeFromGameData(ParserService.ScannedRaid r)
    {
        if (r.TerritoryId == 0)
            return null;

        lock (FightTypeCacheLock)
        {
            if (FightTypeCache.TryGetValue(r.TerritoryId, out var cached))
                return cached;

            var territory = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(r.TerritoryId);
            if (territory == null || territory.Value.ContentFinderCondition.RowId == 0)
                return FightTypeCache[r.TerritoryId] = null;

            var duty = Plugin.DataManager.GetExcelSheet<ContentFinderCondition>(ClientLanguage.English)
                .GetRow(territory.Value.ContentFinderCondition.RowId);
            var category = Plugin.DataManager.GetExcelSheet<ContentUICategory>(ClientLanguage.English)
                .GetRowOrDefault(duty.ContentUICategory.RowId);
            if (category != null && category.Value.Name.ExtractText()
                    .StartsWith("High-end Trials", StringComparison.OrdinalIgnoreCase))
                return FightTypeCache[r.TerritoryId] = duty.Name.ExtractText().Contains("(Unreal)", StringComparison.OrdinalIgnoreCase)
                    ? "Unreal"
                    : "Extreme";

            return FightTypeCache[r.TerritoryId] = null;
        }
    }

    private static string FightType(ParserService.ScannedRaid r)
    {
        var gameDataType = FightTypeFromGameData(r);
        if (gameDataType != null)
            return gameDataType;
        if (DeepDungeons.Any(d => r.Label.Contains(d, StringComparison.OrdinalIgnoreCase)))
            return "Deep Dungeon";
        if (r.Label.StartsWith("Another ", StringComparison.OrdinalIgnoreCase))
            return "Criterion";
        return FightTypes.FirstOrDefault(t => r.Label.Contains($"({t})", StringComparison.OrdinalIgnoreCase)) ?? "Other";
    }

    private bool IsShown(ParserService.ScannedRaid r)
        => !plugin.Configuration.HiddenFightTypes.Contains(FightType(r));

    private void DrawTypeFilter()
    {
        ImGui.Text("Show:");
        foreach (var type in FightTypes)
        {
            if (type != "Chaotic")
                ImGui.SameLine();
            var shown = !plugin.Configuration.HiddenFightTypes.Contains(type);
            if (!ImGui.Checkbox($"{type}##type", ref shown))
                continue;

            if (shown) plugin.Configuration.HiddenFightTypes.Remove(type);
            else plugin.Configuration.HiddenFightTypes.Add(type);
            plugin.Configuration.Save();

            if (!shown && scannedRaids != null)
                foreach (var r in scannedRaids.Where(r => FightType(r) == type))
                    selectedRaidIdx.Remove(r.Index);
        }
    }

    private void DrawRaidSelection()
    {
        lock (scanStateLock)
            DrawRaidSelectionCore();
    }

    private void DrawRaidSelectionCore()
    {
        DrawTypeFilter();

        var busy = isScanning || isProcessing || plugin.FFLogsService.IsLiveLogging;
        if (busy) ImGui.BeginDisabled();
        if (ImGui.Button(isScanning ? "Scanning..." : "Scan log to choose fights"))
        {
            if (!System.IO.File.Exists(logPath))
            {
                statusMessage = "Select a log file first.";
            }
            else
            {
                isScanning = true;
                statusMessage = "Scanning log...";
                _ = DoScan(logPath, false);
            }
        }
        if (busy) ImGui.EndDisabled();

        if (scannedRaids == null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("(scan first, then tick what to upload)");
            return;
        }

        if (scannedRaids.Count == 0)
        {
            ImGui.TextDisabled("No fights found in this log.");
            return;
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("All"))
            foreach (var r in scannedRaids.Where(IsShown)) selectedRaidIdx.Add(r.Index);
        ImGui.SameLine();
        if (ImGui.SmallButton("None")) selectedRaidIdx.Clear();
        ImGui.SameLine();
        ImGui.TextDisabled($"{selectedRaidIdx.Count}/{scannedRaids.Count(IsShown)} selected");

        if (ImGui.BeginChild("##raidlist", new Vector2(-1, 130), true))
        {
            if (!scannedRaids.Any(IsShown))
                ImGui.TextDisabled("Nothing matches the types ticked above.");

            foreach (var r in scannedRaids.Where(IsShown))
            {
                bool on = selectedRaidIdx.Contains(r.Index);
                var name = string.IsNullOrEmpty(r.Label) ? $"Segment {r.Index + 1}" : r.Label;
                var time = r.StartMs > 0
                    ? $"{FormatRaidTime(r.StartMs)} ({Math.Max(0, (r.EndMs - r.StartMs) / 60000)} min)"
                    : "";
                var state = SegmentState(scannedPath, r);
                var mark = state == 2 ? "[UPLOADED]" : state == 1 ? "[partly uploaded]" : "[NEW]";
                var found = PullsOnFFLogs(r);
                if (found > 0) mark += $" {found}/{r.PullStarts.Count} pulls on FFLogs";
                var color = state == 2 ? new Vector4(0.6f, 0.6f, 0.6f, 1f)
                    : state == 1 ? new Vector4(0.95f, 0.75f, 0.2f, 1f)
                    : new Vector4(0.3f, 0.85f, 0.3f, 1f);
                ImGui.PushStyleColor(ImGuiCol.Text, color);
                if (ImGui.Checkbox($"{mark} {name}  {time}##raid{r.Index}", ref on))
                {
                    if (on) selectedRaidIdx.Add(r.Index); else selectedRaidIdx.Remove(r.Index);
                }
                ImGui.PopStyleColor();
            }
        }
        ImGui.EndChild();
    }

    public void QueueInstanceExitRefresh()
    {
        _ = RefreshAfterInstanceExitAsync();
    }

    private async System.Threading.Tasks.Task RefreshAfterInstanceExitAsync()
    {
        var token = instanceExitCancellation.Token;
        try
        {
            await System.Threading.Tasks.Task.Delay(2500, token);
            await instanceExitLock.WaitAsync(token);
            try
            {
                for (var attempt = 0; attempt < 30 && (isScanning || isProcessing); attempt++)
                    await System.Threading.Tasks.Task.Delay(1000, token);

                if (isScanning || isProcessing || !plugin.FFLogsService.IsLoggedIn)
                    return;

                var directory = System.IO.Directory.Exists(plugin.Configuration.DefaultLogDirectory)
                    ? plugin.Configuration.DefaultLogDirectory
                    : plugin.Configuration.LogDirectory;
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    var path = LogFileHelper.GetLatestLogFileFromPath(directory);
                    if (!System.IO.File.Exists(path))
                        return;

                    logPath = path;
                    isScanning = true;
                    statusMessage = attempt == 1
                        ? "Instance ended. Scanning for new fights..."
                        : $"No fights detected yet. Retrying scan ({attempt}/3)...";
                    await DoScan(path, true);

                    int raidCount;
                    lock (scanStateLock)
                        raidCount = scannedRaids?.Count ?? 0;
                    if (raidCount > 0)
                        return;

                    var file = new System.IO.FileInfo(path);
                    Plugin.Log.Warning($"Automatic scan {attempt}/3 found no fights in {file.Name} " +
                                       $"(size={file.Length}, modified={file.LastWriteTime:O}, parser={plugin.ParserService.ParserVersion})");
                    if (attempt < 3)
                        await System.Threading.Tasks.Task.Delay(5000, token);
                }
            }
            finally
            {
                instanceExitLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async System.Threading.Tasks.Task DoScan(string path, bool automatic)
    {
        try
        {
            var region = FFLogsRegionExtensions.ComboIndexToApiValue(selectedRegion);
            var raids = await plugin.ParserService.ScanLogAsync(path, region);
            var lookupNote = "";
            var fetchedRemoteFights = new List<(long Start, long End)>();
            if (!plugin.FFLogsApiService.IsConfigured)
                lookupNote = " Add an API client (View Parses) to check FFLogs for earlier uploads.";
            else if (raids.Count > 0)
            {
                const long day = 86_400_000;
                var times = await plugin.FFLogsApiService.FetchUserFightTimesAsync(plugin.FFLogsService.UserId,
                    raids.Min(r => r.StartMs) - day, raids.Max(r => r.EndMs) + day);
                if (times == null) lookupNote = " Could not check FFLogs; marks use local history only.";
                else
                {
                    fetchedRemoteFights = times;
                    lookupNote = " Private reports can't be checked.";
                }
            }

            // Publish the completed scan as one snapshot. The UI never observes a
            // half-populated list while the worker is still scanning.
            lock (scanStateLock)
            {
                scannedRaids = raids;
                scannedPath = path;
                remoteFights = fetchedRemoteFights;
                selectedRaidIdx = new HashSet<int>();

                if (automatic)
                    foreach (var raid in raids.Where(IsShown).Where(raid => SegmentState(path, raid) == 0))
                        selectedRaidIdx.Add(raid.Index);
            }

            if (!automatic)
            {
                statusMessage = $"Found {raids.Count} segment(s). Tick the ones you want, then press Go!" + lookupNote;
                return;
            }

            if (selectedRaidIdx.Count == 0)
            {
                statusMessage = raids.Count == 0
                    ? "Instance ended, but no fights were detected in the ACT log. Automatic upload could not run. Try Scan log to choose fights; if it still finds zero, keep the log and report the problem."
                    : "Instance ended. Scan complete; no new unfiltered fights found." + lookupNote;
                return;
            }

            statusMessage = $"Instance ended. Found {selectedRaidIdx.Count} new unfiltered fight(s)." + lookupNote;
            if (!plugin.Configuration.AutoUploadNewLogs || plugin.FFLogsService.IsLiveLogging)
                return;

            isScanning = false;
            isProcessing = true;
            statusMessage = $"Uploading {selectedRaidIdx.Count} new unfiltered fight(s)...";
            await DoUpload();
        }
        catch (Exception ex)
        {
            statusMessage = $"Scan failed: {ex.Message}";
            Plugin.Log.Error(ex, "Scan failed");
        }
        finally
        {
            isScanning = false;
        }
    }

    private (string Label, Vector4 Color) UploadState(string name, long size)
    {
        if (!plugin.Configuration.UploadedLogs.TryGetValue(name, out var rec))
            return ("not uploaded", new Vector4(0.6f, 0.6f, 0.6f, 1f));
        var when = rec.UploadedAt.ToString("MMM d HH:mm");
        if (size > rec.Size)
            return ($"uploaded {when}, has new data since", new Vector4(0.95f, 0.75f, 0.2f, 1f));
        if (rec.Partial)
            return ($"partly uploaded {when}", new Vector4(0.95f, 0.75f, 0.2f, 1f));
        return ($"UPLOADED {when}", new Vector4(0.3f, 0.85f, 0.3f, 1f));
    }

    private List<(string Path, string Name, long Size)> recentLogs = new();
    private DateTime recentLogsRead = DateTime.MinValue;
    private string recentLogsDir = string.Empty;

    private void DrawLogList()
    {
        var dir = System.IO.File.Exists(logPath) ? System.IO.Path.GetDirectoryName(logPath) ?? "" : logPath;

        if (dir != recentLogsDir || (DateTime.Now - recentLogsRead).TotalSeconds > 5)
        {
            recentLogsDir = dir;
            recentLogsRead = DateTime.Now;
            try
            {
                recentLogs = System.IO.Directory.Exists(dir)
                    ? new System.IO.DirectoryInfo(dir).GetFiles("*.log")
                        .OrderByDescending(f => f.LastWriteTime)
                        .Take(30)
                        .Select(f => (f.FullName, f.Name, f.Length))
                        .ToList()
                    : new();
            }
            catch (Exception ex)
            {
                recentLogs = new();
                Plugin.Log.Debug($"Could not list logs: {ex.Message}");
            }
        }

        if (recentLogs.Count == 0 || !ImGui.CollapsingHeader("Recent logs", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        if (ImGui.BeginChild("##recentlogs", new Vector2(-1, 110), true))
        {
            foreach (var log in recentLogs)
            {
                var (label, color) = UploadState(log.Name, log.Size);
                ImGui.PushStyleColor(ImGuiCol.Text, color);
                if (ImGui.Selectable($"{log.Name}  -  {label}##{log.Name}", log.Path == logPath) && !isProcessing)
                    logPath = log.Path;
                ImGui.PopStyleColor();
            }
        }
        ImGui.EndChild();
    }

    private void DrawSharedOptions()
    {
        ImGui.Text("Choose the guild you want to upload to:");
        
        var guildList = new List<(string? Id, string Name)> { (null, "Personal Logs") };
        foreach (var guild in plugin.FFLogsService.Guilds)
        {
            guildList.Add((guild.Id, guild.Name));
        }
        
        var guildNames = new string[guildList.Count];
        for (int i = 0; i < guildList.Count; i++)
            guildNames[i] = guildList[i].Name;
        
        if (selectedGuildIndex >= guildList.Count)
            selectedGuildIndex = 0;
        
        ImGui.SetNextItemWidth(150);
        ImGui.Combo("##guild", ref selectedGuildIndex, guildNames, guildNames.Length);
        ImGui.SameLine();

        if (selectedGuildIndex == 0)
        {
            ImGui.SetNextItemWidth(60);
            ImGui.Combo("##region", ref selectedRegion, FFLogsRegionExtensions.DisplayNames, FFLogsRegionExtensions.DisplayNames.Length);
            ImGui.SameLine();
        }

        ImGui.SetNextItemWidth(80);
        ImGui.Combo("##visibility", ref selectedVisibility, visibilities, visibilities.Length);

        ImGui.Spacing();
        ImGui.Text("Enter a description for the report:");
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##description", ref description, 256);
    }

    private string? GetSelectedGuildId()
    {
        if (selectedGuildIndex <= 0)
            return null;
        
        var guilds = plugin.FFLogsService.Guilds;
        if (selectedGuildIndex - 1 < guilds.Count)
            return guilds[selectedGuildIndex - 1].Id;
        
        return null;
    }

    /// <summary>
    /// Returns the best starting directory for the file dialog based on the current logPath.
    /// </summary>
    private string GetDialogStartPath()
    {
        if (HasDefaultFolder)
            return plugin.Configuration.DefaultLogDirectory;

        if (!string.IsNullOrWhiteSpace(logPath))
        {
            // If logPath is a file, use its directory
            if (System.IO.File.Exists(logPath))
            {
                var dir = System.IO.Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir))
                    return dir;
            }
            // If logPath is a directory, use it directly
            if (System.IO.Directory.Exists(logPath))
                return logPath;
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    private void DrawGoButton(string label, Action action)
    {
        var disabled = isProcessing;
        if (disabled) ImGui.BeginDisabled();

        ImGui.SetCursorPosX(ImGui.GetWindowWidth() - 115);
        if (ImGui.Button(isProcessing ? "Processing..." : label, new Vector2(100, 30)))
            action();

        if (disabled) ImGui.EndDisabled();
    }

    private string[] lastReportCodes = Array.Empty<string>();

    private void DrawStatus()
    {
        if (!string.IsNullOrEmpty(statusMessage))
        {
            ImGui.Separator();
            ImGui.TextWrapped(statusMessage);

            // Show View Parses button when upload is complete
            if (statusMessage.StartsWith("Upload complete!") && plugin.FFLogsService.RecentReportCodes.Count > 0)
            {
                ImGui.Spacing();
                var openLabel = lastReportCodes.Length > 1
                    ? $"Open all {lastReportCodes.Length} in FFLogs##status"
                    : "Open in FFLogs##status";
                if (lastReportCodes.Length > 0 && ImGui.Button(openLabel, new Vector2(-1, 30)))
                {
                    foreach (var code in lastReportCodes)
                        Dalamud.Utility.Util.OpenLink($"https://www.fflogs.com/reports/{code}");
                }
                if (lastReportCodes.Length > 0 && ImGui.Button("Copy all URLs##status", new Vector2(-1, 30)))
                {
                    ImGui.SetClipboardText(string.Join(Environment.NewLine,
                        lastReportCodes.Select(code => $"https://www.fflogs.com/reports/{code}")));
                }
                if (ImGui.Button("View Parses##status", new Vector2(-1, 30)))
                {
                    plugin.ShowParseViewer(plugin.FFLogsService.RecentReportCodes[0]);
                }
            }
        }
    }

    private void StartLiveLog()
    {
        if (string.IsNullOrWhiteSpace(logPath))
        {
            statusMessage = "Please enter a log directory path first.";
            return;
        }

        var effectivePath = LogFileHelper.GetDirectoryFromPath(logPath);
        if (effectivePath != logPath)
        {
            logPath = effectivePath;
        }

        SaveConfig();
        statusMessage = "";
        _ = DoLiveLog();
    }

    private async System.Threading.Tasks.Task DoLiveLog()
    {
        try
        {
            var guildId = GetSelectedGuildId();
            await plugin.FFLogsService.StartLiveLogAsync(logPath, FFLogsRegionExtensions.ComboIndexToApiValue(selectedRegion), selectedVisibility, guildId, description, uploadPreviousFights);
        }
        catch (Exception ex)
        {
            statusMessage = $"Error: {ex.Message}";
            Plugin.Log.Error(ex, "Live log failed");
        }
    }

    private void StartUpload()
    {
        if (plugin.FFLogsService.IsLiveLogging)
        {
            statusMessage = "Stop live logging before uploading a file.";
            return;
        }

        if (string.IsNullOrWhiteSpace(logPath))
        {
            statusMessage = "Please select a log file first.";
            return;
        }

        var effectivePath = LogFileHelper.GetLatestLogFileFromPath(logPath);
        if (effectivePath != logPath)
        {
            logPath = effectivePath;
        }

        if (!System.IO.File.Exists(logPath))
        {
            statusMessage = "No log files found in the specified directory.";
            return;
        }

        if (scannedRaids == null || scannedPath != logPath)
        {
            statusMessage = "Scan the log first, then tick the fights to upload.";
            return;
        }

        if (selectedRaidIdx.Count == 0)
        {
            statusMessage = "No fights selected.";
            return;
        }

        SaveConfig();
        foreach (var r in scannedRaids.Where(r => selectedRaidIdx.Contains(r.Index)))
            Plugin.Log.Information($"[Upload] Selected #{r.Index}: {r.Label} start={r.StartMs} end={r.EndMs} pulls={r.PullStarts.Count}");
        statusMessage = $"Uploading {selectedRaidIdx.Count} selected...";
        isProcessing = true;
        _ = DoUpload();
    }

    private async System.Threading.Tasks.Task DoUpload()
    {
        try
        {
            var guildId = GetSelectedGuildId();
            var uploadedPath = logPath;
            var uploadedSize = new System.IO.FileInfo(uploadedPath).Length;
            var partial = scannedRaids != null && scannedPath == uploadedPath
                          && selectedRaidIdx.Count < scannedRaids.Count;
            var sentRanges = scannedRaids != null && scannedPath == uploadedPath
                ? scannedRaids.Where(r => selectedRaidIdx.Contains(r.Index))
                    .Select(r => new UploadedRange { StartMs = r.StartMs, EndMs = r.EndMs }).ToList()
                : new List<UploadedRange> { new() { StartMs = 0, EndMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
            var reportCode = await plugin.FFLogsService.UploadLogAsync(logPath, FFLogsRegionExtensions.ComboIndexToApiValue(selectedRegion), selectedVisibility, guildId, description,
                (scannedRaids != null && scannedPath == logPath)
                    ? scannedRaids.Where(r => selectedRaidIdx.Contains(r.Index)).Select(r => r.RawJson).ToList()
                    : null);
            lastReportCodes = reportCode.Split(", ", StringSplitOptions.RemoveEmptyEntries);
            var fileName = System.IO.Path.GetFileName(uploadedPath);
            if (plugin.Configuration.UploadedLogs.TryGetValue(fileName, out var previous))
                sentRanges.AddRange(previous.Ranges);
            plugin.Configuration.UploadedLogs[fileName] = new UploadRecord
            {
                Ranges = sentRanges,
                Size = uploadedSize,
                UploadedAt = DateTime.Now,
                ReportCode = reportCode,
                Partial = partial
            };
            plugin.Configuration.Save();
            statusMessage = $"Upload complete! Report: {reportCode}";
        }
        catch (Exception ex)
        {
            statusMessage = $"Error: {ex.Message}";
            Plugin.Log.Error(ex, "Upload failed");
        }
        finally
        {
            isProcessing = false;
        }
    }

    private void SaveConfig()
    {
        var directoryToSave = logPath;
        if (System.IO.File.Exists(logPath))
        {
            directoryToSave = System.IO.Path.GetDirectoryName(logPath) ?? logPath;
        }
        
        plugin.Configuration.LogDirectory = directoryToSave;
        plugin.Configuration.Region = FFLogsRegionExtensions.ComboIndexToApiValue(selectedRegion);
        plugin.Configuration.Visibility = selectedVisibility;
        plugin.Configuration.SelectedGuildId = GetSelectedGuildId();
        plugin.Configuration.Save();
    }
}
