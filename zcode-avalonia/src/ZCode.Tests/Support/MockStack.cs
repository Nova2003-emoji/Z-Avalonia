using ZCode.Domain.Models;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.ViewModels.Interaction;

namespace ZCode.Tests.Support;

/// <summary>Full client stack over the offline Mock host (transport → RPC → services).</summary>
public sealed class MockStack : IAsyncDisposable
{
    private MockStack(MockHostTransport transport, RpcClient rpc, HostConnection host)
    {
        Transport = transport;
        Rpc = rpc;
        Host = host;
        Projects = new RpcProjectService(rpc);
        Tasks = new RpcTaskService(rpc);
        Sessions = new RpcSessionService(rpc);
        Interactions = new RpcInteractionService(rpc);
        AuthModels = new RpcAuthModelService(rpc);
        Git = new RpcGitService(rpc);
        Worktrees = new RpcWorktreeService(rpc);
        Pty = new RpcPtyService(rpc);
        Attachments = new RpcAttachmentService(rpc);
        Usage = new RpcUsageService(rpc);
        Telemetry = new RpcTelemetryService(rpc);
        AutomationOffPeak = new RpcAutomationOffPeakService(rpc);
        Notifications = new RpcTaskNotificationFeed(rpc);
    }

    public MockHostTransport Transport { get; }
    public RpcClient Rpc { get; }
    public HostConnection Host { get; }
    public RpcProjectService Projects { get; }
    public RpcTaskService Tasks { get; }
    public RpcSessionService Sessions { get; }
    public RpcInteractionService Interactions { get; }
    public RpcAuthModelService AuthModels { get; }
    public RpcGitService Git { get; }
    public RpcWorktreeService Worktrees { get; }
    public RpcPtyService Pty { get; }
    public RpcAttachmentService Attachments { get; }
    public RpcUsageService Usage { get; }
    public RpcTelemetryService Telemetry { get; }
    public RpcAutomationOffPeakService AutomationOffPeak { get; }
    public RpcTaskNotificationFeed Notifications { get; }

    public static async Task<MockStack> CreateAsync(MockHostOptions? options = null, bool connect = true)
    {
        var transport = new MockHostTransport(options ?? new MockHostOptions { Realtime = false });
        var rpc = new RpcClient(transport);
        var host = new HostConnection(rpc, isMock: true);
        var stack = new MockStack(transport, rpc, host);
        if (connect) await host.ConnectAsync();
        return stack;
    }

    public async ValueTask DisposeAsync()
    {
        Sessions.Dispose();
        Interactions.Dispose();
        Tasks.Dispose();
        Pty.Dispose();
        Notifications.Dispose();
        Telemetry.Dispose();
        await Host.DisposeAsync();
    }
}

/// <summary>Presenter double: answers prompts without any window, records what was shown.</summary>
public sealed class FakePresenter : IInteractionPresenter
{
    public List<PermissionDialogViewModel> PermissionPrompts { get; } = [];
    public List<AskUserViewModel> AskUserPrompts { get; } = [];
    public List<string> Messages { get; } = [];

    public string? RenameResult { get; set; }
    public string? SearchResult { get; set; }

    /// <summary>OptionId to answer with, or null to simulate a dismissed window.</summary>
    public string? PermissionAnswer { get; set; } = "allow_once";

    public Task<InteractionDecision?> ShowPermissionAsync(PermissionDialogViewModel viewModel, CancellationToken ct = default)
    {
        PermissionPrompts.Add(viewModel);
        if (PermissionAnswer is null) return Task.FromResult<InteractionDecision?>(null);

        var option = viewModel.Options.FirstOrDefault(o => o.OptionId == PermissionAnswer)
                     ?? viewModel.Options.FirstOrDefault();
        return Task.FromResult<InteractionDecision?>(option is null
            ? null
            : new InteractionDecision(viewModel.Request.RequestId, viewModel.Request.Kind, option.OptionId));
    }

    public Task<InteractionDecision?> ShowAskUserAsync(AskUserViewModel viewModel, CancellationToken ct = default)
    {
        AskUserPrompts.Add(viewModel);
        var answers = new Dictionary<string, string> { [viewModel.QuestionId] = "中文回答" };
        return Task.FromResult<InteractionDecision?>(new InteractionDecision(
            viewModel.Request.RequestId, PermissionKind.UserInput, null, answers));
    }

    public Task<string?> ShowRenameAsync(string currentTitle, CancellationToken ct = default) =>
        Task.FromResult(RenameResult);

    public Task<string?> ShowSearchAsync(string initialQuery, CancellationToken ct = default) =>
        Task.FromResult(SearchResult);

    /// <summary>Deep-link confirmation double (true = open, false = cancel).</summary>
    public bool ConfirmOpenWorkspaceResult { get; set; } = true;

    public List<string> ConfirmedWorkspacePaths { get; } = [];

    public Task<bool> ConfirmOpenWorkspaceAsync(string path, CancellationToken ct = default)
    {
        ConfirmedWorkspacePaths.Add(path);
        return Task.FromResult(ConfirmOpenWorkspaceResult);
    }

    public Task ShowMessageAsync(string title, string message, CancellationToken ct = default)
    {
        Messages.Add(title + ": " + message);
        return Task.CompletedTask;
    }
}
