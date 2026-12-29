using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ZCode.App.Platform;
using ZCode.App.Views;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.ClientPlugins;
using ZCode.Services.Mock;
using ZCode.ViewModels.Interaction;
using ZCode.ViewModels.Shell;

namespace ZCode.GuiTests;

/// <summary>
/// Real-GUI test harness: boots a real <see cref="MainViewModel"/> backed by
/// <see cref="MockHostTransport"/> using <see cref="AvaloniaUiDispatcher"/>, instantiates a real
/// <see cref="MainWindow"/> on the headless Avalonia platform, and exposes visual-tree helpers.
/// </summary>
public sealed class GuiTestHarness : IAsyncDisposable
{
    private readonly List<Window> _extraWindows = [];
    private readonly string _tempPluginDir;

    private GuiTestHarness(
        string tempPluginDir,
        MockHostTransport transport,
        RpcClient rpc,
        HostConnection host,
        RpcSessionService sessions,
        RpcInteractionService interactions,
        RpcTaskService tasks,
        RpcPtyService pty,
        RpcFsService fs,
        RpcTaskNotificationFeed notifications,
        RpcTelemetryService telemetry,
        RpcRemoteService remote,
        RpcSessionContextService sessionContext,
        GuiFakePresenter presenter,
        MainViewModel viewModel,
        MainWindow window)
    {
        _tempPluginDir = tempPluginDir;
        Transport = transport;
        Rpc = rpc;
        Host = host;
        Sessions = sessions;
        Interactions = interactions;
        Tasks = tasks;
        Pty = pty;
        Fs = fs;
        Notifications = notifications;
        Telemetry = telemetry;
        Remote = remote;
        SessionContext = sessionContext;
        Presenter = presenter;
        ViewModel = viewModel;
        Window = window;
    }

    public MockHostTransport Transport { get; }
    public RpcClient Rpc { get; }
    public HostConnection Host { get; }
    public RpcSessionService Sessions { get; }
    public RpcInteractionService Interactions { get; }
    public RpcTaskService Tasks { get; }
    public RpcPtyService Pty { get; }
    public RpcFsService Fs { get; }
    public RpcTaskNotificationFeed Notifications { get; }
    public RpcTelemetryService Telemetry { get; }
    public RpcRemoteService Remote { get; }
    public RpcSessionContextService SessionContext { get; }
    public GuiFakePresenter Presenter { get; }
    public MainViewModel ViewModel { get; }
    public MainWindow Window { get; }

    public static async Task<GuiTestHarness> CreateAsync(
        MockHostOptions? options = null,
        Func<ISettingsProviderService, ISettingsProviderService>? wrapSettingsProvider = null,
        bool initialize = true,
        bool showWindow = true)
    {
        var opts = options ?? new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 0,
            PromptPermissionOnFirstSend = false,
        };

        var transport = new MockHostTransport(opts);
        var rpc = new RpcClient(transport);
        var host = new HostConnection(rpc, isMock: true);
        await host.ConnectAsync();

        var projects = new RpcProjectService(rpc);
        var tasks = new RpcTaskService(rpc);
        var sessions = new RpcSessionService(rpc);
        var interactions = new RpcInteractionService(rpc);
        var authModels = new RpcAuthModelService(rpc);
        var git = new RpcGitService(rpc);
        var worktrees = new RpcWorktreeService(rpc);
        var pty = new RpcPtyService(rpc);
        var fs = new RpcFsService(rpc);
        var projectData = new RpcProjectDataService(rpc);
        var attachments = new RpcAttachmentService(rpc);
        var automationOffPeak = new RpcAutomationOffPeakService(rpc);
        var notifications = new RpcTaskNotificationFeed(rpc);
        var commandsMentions = new RpcCommandsMentionsService(rpc);
        var sessionContext = new RpcSessionContextService(rpc);
        var trust = new RpcWorkspaceTrustService(rpc);
        var workflows = new RpcWorkflowsService(rpc);
        var goals = new RpcSessionGoalService(rpc);
        var telemetry = new RpcTelemetryService(rpc);

        ISettingsProviderService settingsProvider = new RpcSettingsProviderService(rpc);
        if (wrapSettingsProvider is not null)
        {
            settingsProvider = wrapSettingsProvider(settingsProvider);
        }

        var usage = new RpcUsageService(rpc);
        var remote = new RpcRemoteService(rpc);
        var mcp = new RpcMcpService(rpc);
        var skills = new RpcSkillsService(rpc);
        var subagents = new RpcSubagentsService(rpc);
        var plugins = new RpcPluginsService(rpc);
        var memory = new RpcMemoryService(rpc);
        var diagnostics = new RpcDiagnosticsService(rpc);
        var editors = new RpcSystemEditorsService(rpc);
        var workspacePrefs = new RpcWorkspacePreferencesService(rpc);

        var tempPluginDir = Path.Combine(Path.GetTempPath(), "zcode-gui-plugins-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempPluginDir);
        // Each harness gets a private layout file: the production default is
        // $ZCODE_HOME/avalonia-layout.json, so without this every GUI test would share (and rewrite)
        // the developer's real layout, and parallel tests would race on the same file.
        var tempLayoutPath = Path.Combine(tempPluginDir, "avalonia-layout.json");
        var clientPlugins = new ClientPluginRegistry(
            Path.Combine(tempPluginDir, "avalonia-plugins.json"),
            Path.Combine(tempPluginDir, "avalonia-plugins.secrets.json"));

        var presenter = new GuiFakePresenter();
        var vm = new MainViewModel(
            new CoreHostServices(host, projects, tasks, sessions, interactions, authModels),
            presenter,
            new WorkspaceFeatureServices(
                Git: git,
                Worktrees: worktrees,
                Pty: pty,
                Fs: fs,
                ProjectData: projectData,
                Attachments: attachments,
                AutomationOffPeak: automationOffPeak,
                Notifications: notifications,
                CommandsMentions: commandsMentions,
                SessionContext: sessionContext,
                Trust: trust,
                Workflows: workflows,
                Goals: goals,
                Telemetry: telemetry),
            new SettingsFeatureServices(
                SettingsProvider: settingsProvider,
                Mcp: mcp,
                Skills: skills,
                Subagents: subagents,
                Usage: usage,
                Remote: remote,
                Plugins: plugins,
                Memory: memory,
                Diagnostics: diagnostics,
                SystemEditors: editors,
                WorkspacePreferences: workspacePrefs,
                Telemetry: telemetry,
                ClientPlugins: clientPlugins),
            new AvaloniaUiDispatcher(),
            layoutPath: tempLayoutPath);

        vm.Layout.ThemeModeChanged += ApplyThemeMode;
        ApplyThemeMode(vm.Layout.ThemeMode);

        var window = new MainWindow(vm)
        {
            Width = 1280,
            Height = 800,
        };

        if (showWindow)
        {
            vm.Layout.SidebarVisible = true;
            window.Show();
            PumpUi();
        }

        if (initialize)
        {
            await vm.EnsureInitializedAsync();
            PumpUi();
        }

        return new GuiTestHarness(
            tempPluginDir, transport, rpc, host, sessions, interactions, tasks, pty, fs,
            notifications, telemetry, remote, sessionContext, presenter, vm, window);
    }

    /// <summary>
    /// Opens the inline settings surface inside <see cref="MainWindow"/> (the same path the user
    /// takes from the title bar) and returns the main window so callers scope visual-tree lookups
    /// to the embedded settings page.
    /// </summary>
    public MainWindow OpenSettings()
    {
        ViewModel.OpenSettingsAtCommand.Execute("basics");
        PumpUi();
        return Window;
    }

    public ModelPickerWindow OpenModelPickerWindow()
    {
        var win = new ModelPickerWindow(ViewModel.Composer) { Width = 520, Height = 560 };
        _extraWindows.Add(win);
        win.Show();
        PumpUi();
        return win;
    }

    public static void ApplyThemeMode(string mode)
    {
        if (Application.Current is null) return;
        Application.Current.RequestedThemeVariant = mode switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }

    /// <summary>Pump all pending Avalonia layout/render/dispatcher jobs.</summary>
    public static void PumpUi(int rounds = 3)
    {
        for (var i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>Wait for an async condition while pumping the UI dispatcher.</summary>
    public static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException($"Condition was not met within {timeoutMs} ms.");
            }
            PumpUi(2);
            await Task.Delay(10);
        }
        PumpUi(2);
    }

    /// <summary>Find the first descendant visual matching an <see cref="AutomationProperties.AutomationIdProperty"/>.</summary>
    public static T FindById<T>(Visual root, string automationId) where T : Visual
    {
        PumpUi(2);
        var match = root.GetVisualDescendants()
            .OfType<T>()
            .FirstOrDefault(v => string.Equals(AutomationProperties.GetAutomationId(v), automationId, StringComparison.Ordinal));
        return match ?? throw new InvalidOperationException(
            $"Could not find {typeof(T).Name} with AutomationId='{automationId}' in visual tree of {root.GetType().Name}.");
    }

    /// <summary>Find the first descendant visual matching an AutomationId, or null.</summary>
    public static T? TryFindById<T>(Visual root, string automationId) where T : Visual =>
        root.GetVisualDescendants()
            .OfType<T>()
            .FirstOrDefault(v => string.Equals(AutomationProperties.GetAutomationId(v), automationId, StringComparison.Ordinal));

    /// <summary>Find all descendants of type <typeparamref name="T"/>.</summary>
    public static List<T> FindAll<T>(Visual root) where T : Visual
    {
        PumpUi(2);
        return root.GetVisualDescendants().OfType<T>().ToList();
    }

    /// <summary>Invoke a real Avalonia button click (raises ClickEvent AND executes Command if enabled).</summary>
    public static void ClickButton(Button button)
    {
        var onClick = typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);
        if (onClick is not null)
        {
            onClick.Invoke(button, null);
        }
        else
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            if (button.Command?.CanExecute(button.CommandParameter) == true)
            {
                button.Command.Execute(button.CommandParameter);
            }
        }
        PumpUi();
    }

    /// <summary>Focus a control and type text via Avalonia headless input.</summary>
    public static void TypeText(Window window, Control target, string text)
    {
        target.Focus();
        PumpUi(1);
        window.KeyTextInput(text);
        PumpUi();
    }

    /// <summary>Inject a v4 session frame directly into <see cref="RpcSessionService.OnFrame"/>.</summary>
    public void SendSessionFrame(SessionFrameParams frame)
    {
        var onFrame = typeof(RpcSessionService).GetMethod("OnFrame", BindingFlags.Instance | BindingFlags.NonPublic)
                      ?? throw new MissingMethodException(nameof(RpcSessionService), "OnFrame");
        // OnFrame is typed (Action<SessionFrameParams>) since the Batch 3 typed hot-path migration.
        onFrame.Invoke(Sessions, [frame]);
        PumpUi();
    }

    /// <summary>Switch SessionViewModel to a snapshot's session and apply it cleanly.</summary>
    public void SwitchToSnapshot(SessionSnapshot snapshot)
    {
        var prop = typeof(ZCode.ViewModels.Session.SessionViewModel).GetProperty("SessionId");
        prop?.SetValue(ViewModel.Session, snapshot.SessionId);
        ViewModel.Session.ApplySnapshot(snapshot);
        PumpUi(3);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var win in _extraWindows)
        {
            try { win.Close(); } catch { /* ignore */ }
        }
        _extraWindows.Clear();

        try { Window.Close(); } catch { /* ignore */ }
        try { ViewModel.Layout.ThemeModeChanged -= ApplyThemeMode; } catch { /* ignore */ }
        try { ViewModel.Dispose(); } catch { /* ignore */ }

        Sessions.Dispose();
        Interactions.Dispose();
        Tasks.Dispose();
        Pty.Dispose();
        Fs.Dispose();
        Notifications.Dispose();
        Remote.Dispose();
        SessionContext.Dispose();
        Telemetry.Dispose();
        await Host.DisposeAsync();
        try { Directory.Delete(_tempPluginDir, recursive: true); } catch { /* best-effort */ }
        PumpUi(1);
    }
}

public sealed class GuiFakePresenter : IInteractionPresenter
{
    public string? RenameResult { get; set; }
    public string? SearchResult { get; set; }
    public string? PermissionAnswer { get; set; } = "allow_once";
    public bool ConfirmOpenWorkspaceResult { get; set; } = true;
    public List<string> Messages { get; } = [];

    public Task<InteractionDecision?> ShowPermissionAsync(PermissionDialogViewModel viewModel, CancellationToken ct = default)
    {
        if (PermissionAnswer is null) return Task.FromResult<InteractionDecision?>(null);
        var option = viewModel.Options.FirstOrDefault(o => o.OptionId == PermissionAnswer)
                     ?? viewModel.Options.FirstOrDefault();
        return Task.FromResult(option is null
            ? null
            : new InteractionDecision(viewModel.Request.RequestId, viewModel.Request.Kind, option.OptionId));
    }

    public Task<InteractionDecision?> ShowAskUserAsync(AskUserViewModel viewModel, CancellationToken ct = default)
    {
        var answers = new Dictionary<string, string> { [viewModel.QuestionId] = "测试回答" };
        return Task.FromResult<InteractionDecision?>(new InteractionDecision(
            viewModel.Request.RequestId, PermissionKind.UserInput, null, answers));
    }

    public Task<string?> ShowRenameAsync(string currentTitle, CancellationToken ct = default) =>
        Task.FromResult(RenameResult);

    public Task<string?> ShowSearchAsync(string initialQuery, CancellationToken ct = default) =>
        Task.FromResult(SearchResult);

    public Task<bool> ConfirmOpenWorkspaceAsync(string path, CancellationToken ct = default) =>
        Task.FromResult(ConfirmOpenWorkspaceResult);

    public Task ShowMessageAsync(string title, string message, CancellationToken ct = default)
    {
        Messages.Add(title + ": " + message);
        return Task.CompletedTask;
    }
}
