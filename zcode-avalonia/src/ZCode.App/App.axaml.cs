using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using StreamMark.Avalonia;
using ZCode.App.Composition;
using ZCode.App.Dialogs;
using ZCode.App.Platform;
using ZCode.App.Views;
using ZCode.Controls;
using ZCode.Controls.Preview;
using ZCode.Domain.Localization;
using ZCode.Domain.Models;
using ZCode.Domain.Platform;
using ZCode.Domain.Preview;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.DeepLinks;
using ZCode.ViewModels.Shell;

namespace ZCode.App;

public partial class App : Application
{
    private AppComposition? _composition;
    private MainViewModel? _viewModel;
    private ModelPickerWindow? _modelPickerWindow;
    private TrustWindow? _trustWindow;
    private WorkflowsWindow? _workflowsWindow;
    private INotificationService? _notifications;
    private IDisposable? _tray;
    private HtmlPreviewLeaseManager? _htmlPreviewManager;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ApplyLanguageResources(AppStrings.EffectiveLanguage);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var logger = new StderrRpcLogger();
            StartupProbe.Log("framework-init");

            _composition = AppComposition.Create(logger);
            _htmlPreviewManager = new HtmlPreviewLeaseManager(
                _composition.HtmlPreviewServer,
                PlatformBrowser.OpenAsync,
                ResolveHtmlPreviewCacheDir);
            HtmlPreviewRuntime.Configure(_htmlPreviewManager);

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
                    OfficialMarketplaceCatalog: _composition.OfficialMarketplaceCatalog,
                    Memory: _composition.Memory,
                    Diagnostics: _composition.Diagnostics,
                    SystemEditors: _composition.SystemEditors,
                    WorkspacePreferences: _composition.WorkspacePreferences,
                    Telemetry: _composition.Telemetry,
                    LocalWebRemote: _composition.LocalWebRemote),
                new AvaloniaUiDispatcher(),
                logger);

            _notifications = NotificationServiceFactory.Create(logger);
            _viewModel.NotificationReceived += OnTaskNotification;
            _notifications.Activated += OnNotificationActivated;

            // M7.0: theme & typography live in the persisted workbench layout; applying them here
            // keeps the Avalonia layer free of view-model references and works before/after window creation.
            _viewModel.Layout.ThemeModeChanged += ApplyThemeMode;
            _viewModel.Layout.UiLanguageChanged += ApplyUiLanguage;
            _viewModel.Layout.AppearanceChanged += ApplyAppearance;
            ActualThemeVariantChanged += OnActualThemeVariantChanged;
            ApplyUiLanguage(_viewModel.Layout.UiLanguage);
            ApplyThemeMode(_viewModel.Layout.ThemeMode);
            ApplyAppearance();

            _viewModel.Settings.OpenBrowser = PlatformBrowser.OpenAsync;
            _viewModel.ModelPickerRequested += OnModelPickerRequested;
            _viewModel.TrustRequested += OnTrustRequested;
            _viewModel.WorkflowsRequested += OnWorkflowsRequested;

            ApplyWebPreviewStudioRuntimeConfig();
            _viewModel.ClientPlugins.PluginStateChanged += OnClientPluginStateChangedForPreview;
            _viewModel.PreviewErrorsClearRequested += OnPreviewErrorsClearRequested;
            _viewModel.WebPreview.OpenExternalRequested += OnWebPreviewOpenExternalRequested;
            _htmlPreviewManager.ConsoleErrorsChanged += OnHtmlPreviewConsoleErrorsChanged;

            var window = new MainWindow(_viewModel, _composition);
            window.FontSize = _viewModel.Layout.UiFontSize;
            desktop.MainWindow = window;
            window.Activated += (_, _) => _ = _viewModel.ReportNotificationFocusAsync(true);
            window.Deactivated += (_, _) => _ = _viewModel.ReportNotificationFocusAsync(false);
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
#if ZCODE_DEV_HARNESS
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
#else
            StartupProbe.Log("main-window-created");
            _tray = TrayHost.TryAttach(this, window);
#endif
            DeepLinkQueue.SetHandler(line => Dispatcher.UIThread.Post(() => _ = HandleDeepLinkAsync(line)));

            window.Closed += OnMainWindowClosed;

#if ZCODE_DEV_HARNESS
            // M7.0 screenshot closure: ZCODE_SNAPSHOT_DIR drives the shell, renders PNGs and exits.
            if (SnapshotRunner.Enabled)
            {
                SnapshotRunner.Begin(desktop, window, _viewModel);
            }
#endif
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
        SyncActualDarkThemeAndCodePalette();
    }

    private void ApplyUiLanguage(string mode)
    {
        AppStrings.SetMode(mode);
        ApplyLanguageResources(AppStrings.EffectiveLanguage);
    }

    private void ApplyLanguageResources(string effectiveLanguage)
    {
        var isEn = string.Equals(effectiveLanguage, AppStrings.EnUs, StringComparison.Ordinal);
        foreach (var (key, pair) in AppStrings.Entries)
        {
            Resources[key] = isEn ? pair.En : pair.Zh;
        }
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e) =>
        SyncActualDarkThemeAndCodePalette();

    private void SyncActualDarkThemeAndCodePalette()
    {
        if (_viewModel is null) return;
        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        _viewModel.Layout.IsActualDarkTheme = isDark;
        ApplyCodeSurfaceResources(isDark);
    }

    /// <summary>
    /// Propagates persisted UI font size and code theme/typography settings into dynamic Avalonia
    /// resources and StreamMark's syntax highlighter without altering icon or layout geometry.
    /// </summary>
    private void ApplyAppearance()
    {
        if (_viewModel is null) return;
        var layout = _viewModel.Layout;
        var uiSize = layout.UiFontSize;
        var delta = uiSize - WorkbenchLayoutViewModel.DefaultUiFontSize;

        Resources["FontSizeXs"] = Math.Max(9.0, 10.0 + delta);
        Resources["FontSizeSm"] = Math.Max(10.0, 12.0 + delta);
        Resources["FontSizeCaption"] = Math.Max(11.0, 13.0 + delta);
        Resources["FontSizeBase"] = uiSize;
        Resources["FontSizeLg"] = uiSize + 2.0;
        Resources["FontSizeTitle"] = uiSize + 6.0;

        var codeSize = layout.CodeFontSize;
        Resources["CodeFontSize"] = codeSize;
        Resources["CodeTextWrapping"] = layout.CodeWordWrap ? TextWrapping.Wrap : TextWrapping.NoWrap;

        // StreamMark dynamic typography resources.
        Resources[MarkdownResourceKeys.FontSize] = uiSize;
        Resources[MarkdownResourceKeys.LineHeight] = Math.Round(uiSize * 1.55);
        Resources[MarkdownResourceKeys.CodeFontSize] = codeSize;
        Resources[MarkdownResourceKeys.CodeLineHeight] = Math.Round(codeSize * 1.55);

        ArcSyntaxHighlighting.ApplyCodeAppearance(
            layout.LightCodeTheme,
            layout.DarkCodeTheme,
            layout.CodeShowLineNumbers,
            layout.CodeWordWrap,
            codeSize);

        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        layout.IsActualDarkTheme = isDark;
        ApplyCodeSurfaceResources(isDark);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } mainWindow })
        {
            mainWindow.FontSize = uiSize;
        }
    }

    private void ApplyCodeSurfaceResources(bool isDark)
    {
        if (_viewModel is null) return;
        var palette = isDark
            ? CodeThemeCatalog.ResolveDark(_viewModel.Layout.DarkCodeTheme)
            : CodeThemeCatalog.ResolveLight(_viewModel.Layout.LightCodeTheme);
        Resources[MarkdownResourceKeys.CodeBackground] = new SolidColorBrush(Color.FromUInt32(palette.Background));
        Resources[MarkdownResourceKeys.CodeBorderBrush] = new SolidColorBrush(Color.FromUInt32(palette.Border));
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
            if (_viewModel is not null)
            {
                _viewModel.Layout.ThemeModeChanged -= ApplyThemeMode;
                _viewModel.Layout.AppearanceChanged -= ApplyAppearance;
                _viewModel.ClientPlugins.PluginStateChanged -= OnClientPluginStateChangedForPreview;
                _viewModel.PreviewErrorsClearRequested -= OnPreviewErrorsClearRequested;
                _viewModel.WebPreview.OpenExternalRequested -= OnWebPreviewOpenExternalRequested;
            }
            if (_htmlPreviewManager is not null)
            {
                _htmlPreviewManager.ConsoleErrorsChanged -= OnHtmlPreviewConsoleErrorsChanged;
            }
            ActualThemeVariantChanged -= OnActualThemeVariantChanged;
            _viewModel?.Dispose();
            _modelPickerWindow?.Close();
            _trustWindow?.Close();
            _workflowsWindow?.Close();
            _notifications?.Dispose();
            _notifications = null;
            HtmlPreviewRuntime.Configure(null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[shutdown] viewmodel dispose failed: " + ex.Message);
        }

        // Best effort: process exit will close the pipe anyway, but this lets hostd shut its agent
        // down gracefully (stdin EOF → 1.8 s grace → job/process-group kill).
        var htmlPreviewManager = _htmlPreviewManager;
        _htmlPreviewManager = null;
        var composition = _composition;
        if (composition is not null || htmlPreviewManager is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (htmlPreviewManager is not null)
                    {
                        await htmlPreviewManager.DisposeAsync().ConfigureAwait(false);
                    }
                    if (composition is not null)
                    {
                        await composition.DisposeAsync().ConfigureAwait(false);
                    }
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

    private void ApplyWebPreviewStudioRuntimeConfig()
    {
        if (_htmlPreviewManager is null || _viewModel is null) return;
        var isActive = _viewModel.ClientPlugins.IsActive(ClientPluginIds.WebPreviewStudio);
        var cfg = isActive ? _viewModel.ClientPlugins.GetWebPreviewStudioConfig() : null;
        _htmlPreviewManager.ApplyStudioConfig(isActive, cfg);
    }

    private void OnClientPluginStateChangedForPreview(string pluginId)
    {
        if (!string.Equals(pluginId, ClientPluginIds.WebPreviewStudio, StringComparison.Ordinal)) return;
        ApplyWebPreviewStudioRuntimeConfig();
    }

    private void OnHtmlPreviewConsoleErrorsChanged(IReadOnlyList<HtmlPreviewConsoleError> errors)
    {
        Dispatcher.UIThread.Post(() => _viewModel?.UpdatePreviewConsoleErrors(errors));
    }

    private void OnPreviewErrorsClearRequested() => _htmlPreviewManager?.ClearConsoleErrors();

    private void OnWebPreviewOpenExternalRequested(string url)
    {
        _ = _htmlPreviewManager?.OpenDirectLoopbackInExternalBrowserAsync(url);
    }

    private static string ResolveHtmlPreviewCacheDir()
    {
        var portableRoot = Environment.GetEnvironmentVariable(PortableRuntime.PortableDirEnvVar);
        if (!string.IsNullOrWhiteSpace(portableRoot))
        {
            return Path.Combine(portableRoot.Trim(), "cache", "html-preview");
        }
        return Path.Combine(Path.GetTempPath(), "zcode-html-preview");
    }
}
