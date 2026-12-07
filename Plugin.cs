using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Conditions;
using FFLogsPlugin.Windows;
using FFLogsPlugin.Services;

namespace FFLogsPlugin;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;

    private const string CommandName = "/fflogsuploader";
    private const string ShortCommandName = "/fflogs";

    public Configuration Configuration { get; init; }
    public FFLogsService FFLogsService { get; init; }
    public ParserService ParserService { get; init; }
    public FFLogsApiService FFLogsApiService { get; init; }

    public readonly WindowSystem WindowSystem = new("FFLogsPlugin");
    private LoginWindow LoginWindow { get; init; }
    private MainWindow MainWindow { get; init; }
    private SettingsWindow SettingsWindow { get; init; }
    private ParseViewerWindow ParseViewerWindow { get; init; }
    private bool wasInInstance;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        // Initialize services
        FFLogsService = new FFLogsService(this);
        ParserService = new ParserService(this);
        FFLogsApiService = new FFLogsApiService(this);

        // Initialize windows
        LoginWindow = new LoginWindow(this);
        MainWindow = new MainWindow(this);
        SettingsWindow = new SettingsWindow(this);
        ParseViewerWindow = new ParseViewerWindow(this);

        WindowSystem.AddWindow(LoginWindow);
        WindowSystem.AddWindow(MainWindow);
        WindowSystem.AddWindow(SettingsWindow);
        WindowSystem.AddWindow(ParseViewerWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the FFLogs uploader window"
        });
        CommandManager.AddHandler(ShortCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the FFLogs uploader window"
        });

        PluginInterface.UiBuilder.Draw += DrawUI;
        PluginInterface.UiBuilder.OpenConfigUi += ShowSettingsWindow;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        wasInInstance = IsInInstance();
        Condition.ConditionChange += OnConditionChange;

        Log.Information("FFLogs Plugin loaded!");
        
        // Attempt auto-login if credentials are saved
        _ = CheckAutoLoginAsync();
        _ = CleanupLogsOnStartupAsync();
    }

    private async System.Threading.Tasks.Task CleanupLogsOnStartupAsync()
    {
        if (!Configuration.CleanupOldLogs)
            return;

        try
        {
            var result = await LogCleanupService.DeleteOldLogsAsync(
                Configuration.DefaultLogDirectory, Configuration.LogRetentionDays);
            if (result.DeletedFiles > 0)
            {
                Configuration.TotalDeletedLogBytes += result.DeletedBytes;
                Configuration.Save();
                Log.Information($"Deleted {result.DeletedFiles} old ACT log(s), freeing {result.DeletedBytes} bytes");
            }
        }
        catch (System.Exception ex)
        {
            Log.Warning(ex, "Automatic ACT log cleanup failed");
        }
    }

    private async System.Threading.Tasks.Task CheckAutoLoginAsync()
    {
        if (Configuration.RememberCredentials && 
            !string.IsNullOrEmpty(Configuration.Email) && 
            !string.IsNullOrEmpty(Configuration.Password))
        {
             Log.Information("Auto-login: Credentials found, attempting login...");
             await FFLogsService.LoginAsync(Configuration.Email, Configuration.Password);
             await AutoStartLiveLogAsync();
        }
    }

    private async System.Threading.Tasks.Task AutoStartLiveLogAsync()
    {
        if (!Configuration.AutoStartLiveLog || !FFLogsService.IsLoggedIn) return;

        var directory = System.IO.Directory.Exists(Configuration.DefaultLogDirectory)
            ? Configuration.DefaultLogDirectory
            : Configuration.LogDirectory;
        if (!System.IO.Directory.Exists(directory))
        {
            Log.Warning("Auto-start live log: no valid log folder set");
            return;
        }

        await FFLogsService.StartLiveLogAsync(directory, Configuration.Region, Configuration.Visibility,
            Configuration.SelectedGuildId, string.Empty, uploadPreviousFights: false);
    }

    public void Dispose()
    {
        Condition.ConditionChange -= OnConditionChange;
        PluginInterface.UiBuilder.Draw -= DrawUI;
        PluginInterface.UiBuilder.OpenConfigUi -= ShowSettingsWindow;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;

        WindowSystem.RemoveAllWindows();

        LoginWindow.Dispose();
        MainWindow.Dispose();
        SettingsWindow.Dispose();
        ParseViewerWindow.Dispose();

        FFLogsService.StopLiveLog();
        FFLogsService.WaitForLiveLogAsync().GetAwaiter().GetResult();
        FFLogsService.Shutdown();
        ParserService.Dispose();

        CommandManager.RemoveHandler(CommandName);
        CommandManager.RemoveHandler(ShortCommandName);
    }

    private void OnCommand(string command, string args)
    {
        
        if (FFLogsService.IsLoggedIn)
            MainWindow.Toggle();
        else
            LoginWindow.Toggle();
    }

    private static bool IsInInstance()
        => Condition[ConditionFlag.BoundByDuty]
           || Condition[ConditionFlag.BoundByDuty56]
           || Condition[ConditionFlag.BoundByDuty95];

    private void OnConditionChange(ConditionFlag flag, bool value)
    {
        if (flag != ConditionFlag.BoundByDuty
            && flag != ConditionFlag.BoundByDuty56
            && flag != ConditionFlag.BoundByDuty95)
            return;

        var isInInstance = IsInInstance();
        if (wasInInstance && !isInInstance)
            MainWindow.QueueInstanceExitRefresh();
        wasInInstance = isInInstance;
    }

    private void DrawUI() => WindowSystem.Draw();

    public void ToggleMainUi()
    {
        if (FFLogsService.IsLoggedIn)
            MainWindow.Toggle();
        else
            LoginWindow.Toggle();
    }

    public void ShowMainWindow()
    {
        LoginWindow.IsOpen = false;
        MainWindow.IsOpen = true;
    }

    public void ShowLoginWindow()
    {
        MainWindow.IsOpen = false;
        LoginWindow.IsOpen = true;
    }

    public void HideMainWindow() => MainWindow.IsOpen = false;

    public void ShowSettingsWindow()
    {
        SettingsWindow.IsOpen = true;
    }

    public void ShowParseViewer(string reportCode)
    {
        ParseViewerWindow.OpenWithReport(reportCode);
    }
}
