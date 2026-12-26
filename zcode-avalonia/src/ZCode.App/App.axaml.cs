using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using ZCode.App.Composition;
using ZCode.App.Dialogs;
using ZCode.App.Platform;
using ZCode.App.Views;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.DeepLinks;
using ZCode.ViewModels.Shell;

namespace ZCode.App;

public partial class App : Application
{
    private AppComposition? _composition;
    private MainViewModel? _viewModel;
    private SettingsWindow? _settingsWindow;
    private ModelPickerWindow? _modelPickerWindow;
    private AutomationWindow? _automationWindow;
    private TrustWindow? _trustWindow;
    private WorkflowsWindow? _workflowsWindow;
    private INotificationService? _notifications;
    private IDisposable? _tray;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var logger = new StderrRpcLogger();
            StartupProbe.Log("framework-init");

            _composition = AppComposition.Create(logger);

            var presenter = new DialogPresenter(() => desktop.MainWindow, logger);
            _viewModel = new MainViewModel(
                new CoreHostServices(
                    _composition.Host,
                    _composition.Projects,
                    _composition.Tasks,
                    _composition.Sessions,
                    _composition.Interactions,
                    _composition.AuthModels),
                presenter,
                new WorkspaceFeatureServices(
                    Git: _composition.Git,
                    Worktrees: _composition.Worktrees,
                    Pty: _composition.Pty,
                    Fs: _composition.Fs,
                    TaskGroups: _composition.TaskGroups,
                    ProjectData: _composition.ProjectData,
                    Attachments: _composition.Attachments,
                    AutomationOffPeak: _composition.AutomationOffPeak,
                    Notifications: _composition.Notifications,
                    CommandsMentions: _composition.CommandsMentions,
                    SessionContext: _composition.SessionContext,
                    Trust: _composition.Trust,
                    Workflows: _composition.Workflows,
                    Goals: _composition.Goals,
                    Telemetry: _composition.Telemetry),
                new SettingsFeatureServices(
                    SettingsProvider: _composition.SettingsProvider,
                    Mcp: _composition.Mcp,
                    Skills: _composition.Skills,
                    Subagents: _composition.Subagents,
                    Usage: _composition.Usage,
                    Remote: _composition.Remote,
                    Plugins: _composition.Plugins,
                    Memory: _composition.Memory,
                    Diagnostics: _composition.Diagnostics,
                    SystemEditors: _composition.SystemEditors,
                    WorkspacePreferences: _composition.WorkspacePreferences,
                    Telemetry: _composition.Telemetry),
                new AvaloniaUiDispatcher(),
                logger);

            _notifications = NotificationServiceFactory.Create(logger);
            _viewModel.NotificationReceived += OnTaskNotification;
            _notifications.Activated += OnNotificationActivated;

            // M7.0: theme lives in the persisted workbench layout; applying it here keeps the
            // Avalonia layer free of view-model references and works before/after window creation.
            _viewModel.Layout.ThemeModeChanged += ApplyThemeMode;
            ApplyThemeMode(_viewModel.Layout.ThemeMode);

            _viewModel.Settings.OpenBrowser = PlatformBrowser.OpenAsync;
            _viewModel.ModelPickerRequested += OnModelPickerRequested;
            _viewModel.TrustRequested += OnTrustRequested;
            _viewModel.WorkflowsRequested += OnWorkflowsRequested;

            var window = new MainWindow(_viewModel, _composition);
            desktop.MainWindow = window;
            window.Activated += (_, _) => _ = _viewModel.ReportNotificationFocusAsync(true);
            window.Deactivated += (_, _) => _ = _viewModel.ReportNotificationFocusAsync(false);
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            if (SnapshotRunner.Enabled)
            {
                // The screenshot runner owns the exit so it can dispose the composition cleanly
                // even after the main window is closed.
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            }
            StartupProbe.Log("main-window-created");

            _tray = (SnapshotRunner.Enabled || E2eHarness.Enabled || PerfBenchHarness.Enabled)
                ? null
                : TrayHost.TryAttach(this, window);
            DeepLinkQueue.SetHandler(line => Dispatcher.UIThread.Post(() => _ = HandleDeepLinkAsync(line)));

            window.Closed += OnMainWindowClosed;

            // M7.0 screenshot closure: ZCODE_SNAPSHOT_DIR drives the shell, renders PNGs and exits.
            if (SnapshotRunner.Enabled)
            {
                SnapshotRunner.Begin(desktop, window, _viewModel);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Map the persisted <c>system</c>/<c>light</c>/<c>dark</c> mode onto Avalonia.</summary>
    private void ApplyThemeMode(string mode)
    {
        RequestedThemeVariant = mode switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }

    private async Task HandleDeepLinkAsync(string raw)
    {
        if (_viewModel is null) return;
        if (!DeepLinkParser.TryParse(raw, out var link, out var error) || link is null)
        {
            _viewModel.StatusText = "忽略无效深链：" + (error ?? raw);
            return;
        }

        await _viewModel.HandleDeepLinkAsync(link);
    }

    private void OnSettingsRequested()
    {
        if (_viewModel is null) return;
        if (_settingsWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_viewModel.Settings);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner })
        {
            _settingsWindow.Show(owner);
        }
        else
        {
            _settingsWindow.Show();
        }
    }

    private void OnModelPickerRequested()
    {
        if (_viewModel is null) return;
        if (_modelPickerWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        _modelPickerWindow = new ModelPickerWindow(_viewModel.Composer);
        _modelPickerWindow.Closed += (_, _) => _modelPickerWindow = null;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner })
        {
            _modelPickerWindow.Show(owner);
        }
        else
        {
            _modelPickerWindow.Show();
        }
    }

    private void OnTaskNotification(TaskNotification notification)
    {
        if (_notifications is null || _viewModel is null) return;
        if (!_viewModel.Settings.DesktopNotificationsEnabled) return;
        _ = _notifications.ShowAsync(notification);
    }

    private void OnNotificationActivated(TaskNotification notification)
    {
        if (_viewModel is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } window })
            {
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Show();
                window.Activate();
            }

            _ = _viewModel.ActivateSessionAsync(notification.SessionId, notification.WorkspacePath);
        });
    }

    private void OnAutomationRequested()
    {
        if (_viewModel is null) return;
        if (_automationWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        _automationWindow = new AutomationWindow(_viewModel.Automation);
        _automationWindow.Closed += (_, _) => _automationWindow = null;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner })
        {
            _automationWindow.Show(owner);
        }
        else
        {
            _automationWindow.Show();
        }
    }

    private void OnTrustRequested()
    {
        if (_viewModel is null) return;
        if (_trustWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        _trustWindow = new TrustWindow(_viewModel.Trust);
        _trustWindow.Closed += (_, _) => _trustWindow = null;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner })
        {
            _trustWindow.Show(owner);
        }
        else
        {
            _trustWindow.Show();
        }
    }

    private void OnWorkflowsRequested()
    {
        if (_viewModel is null) return;
        if (_workflowsWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        _workflowsWindow = new WorkflowsWindow(_viewModel.Workflows);
        _workflowsWindow.Closed += (_, _) => _workflowsWindow = null;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner })
        {
            _workflowsWindow.Show(owner);
        }
        else
        {
            _workflowsWindow.Show();
        }
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        try
        {
            _tray?.Dispose();
            _tray = null;
            if (_viewModel is not null) _viewModel.Layout.ThemeModeChanged -= ApplyThemeMode;
            _viewModel?.Dispose();
            _settingsWindow?.Close();
            _modelPickerWindow?.Close();
            _automationWindow?.Close();
            _trustWindow?.Close();
            _workflowsWindow?.Close();
            _notifications?.Dispose();
            _notifications = null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[shutdown] viewmodel dispose failed: " + ex.Message);
        }

        // Best effort: process exit will close the pipe anyway, but this lets hostd shut its agent
        // down gracefully (stdin EOF → 1.8 s grace → job/process-group kill).
        if (_composition is { } composition)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await composition.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[shutdown] composition dispose failed: " + ex.Message);
                }
                finally
                {
                    StartupProbe.Log("exit");
                }
            });
        }
    }
}
