using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

public sealed class InputQueueTests
{
    private sealed record RecordedSend(
        string SessionId,
        string Text,
        IReadOnlyList<AttachmentRefDto> Attachments);

    private sealed class ControlledSessionService : ISessionService
    {
        private readonly ISessionService _inner;
        private int _turnSeq;

        public ControlledSessionService(ISessionService inner)
        {
            _inner = inner;
            _inner.DeltaReceived += d => DeltaReceived?.Invoke(d);
            _inner.RowReceived += r => RowReceived?.Invoke(r);
            _inner.RowsRemoved += (sid, rowId) => RowsRemoved?.Invoke(sid, rowId);
            _inner.StreamRecoveryUpdated += info => StreamRecoveryUpdated?.Invoke(info);
            _inner.SnapshotReceived += s => SnapshotReceived?.Invoke(s);
            _inner.TitleChanged += (sid, t) => TitleChanged?.Invoke(sid, t);
            _inner.ResyncRequired += sid => ResyncRequired?.Invoke(sid);
            _inner.IndexChanged += c => IndexChanged?.Invoke(c);
            _inner.FrameCursorReceived += c => FrameCursorReceived?.Invoke(c);
        }

        public List<RecordedSend> SentMessages { get; } = [];
        public Func<string, string, IReadOnlyList<AttachmentRefDto>?, Task<SessionSendReceipt>>? SendOverride { get; set; }

        public event Action<TranscriptDelta>? DeltaReceived;
        public event Action<TranscriptRow>? RowReceived;
        public event Action<string, long>? RowsRemoved;
        public event Action<SessionStreamRecoveryInfo>? StreamRecoveryUpdated;
        public event Action<SessionSnapshot>? SnapshotReceived;
        public event Action<string, string>? TitleChanged;
        public event Action<string>? ResyncRequired;
        public event Action<SessionIndexChanged>? IndexChanged;
        public event Action<SessionFrameCursor>? FrameCursorReceived;

        public void EmitTurnEnd(string sessionId, string? outcome = null) =>
            DeltaReceived?.Invoke(new TranscriptDelta(
                sessionId,
                string.Empty,
                TranscriptDeltaKind.TurnEnd,
                null,
                null,
                TranscriptRole.Assistant,
                IsFinal: true,
                TurnOutcome: outcome));

        public void EmitErrorRow(string sessionId, string message) =>
            RowReceived?.Invoke(new TranscriptRow(
                sessionId,
                RowId: -1,
                PartId: "err-" + Guid.NewGuid().ToString("N")[..6],
                Role: TranscriptRole.System,
                Kind: "error",
                Text: message,
                ToolName: null,
                Status: "error",
                CreatedAt: DateTimeOffset.UtcNow,
                IsFinal: true,
                TurnId: null));

        public void EmitSessionRemoved(string sessionId) =>
            IndexChanged?.Invoke(new SessionIndexChanged(1, [], [sessionId]));

        public Task<SessionInfo> CreateAsync(string? projectId, string? workspacePath = null, string? title = null,
            string? mode = null, string? draftSessionId = null, CancellationToken ct = default) =>
            _inner.CreateAsync(projectId, workspacePath, title, mode, draftSessionId, ct);

        public Task<SessionPage> LoadRowsAsync(string sessionId, int? beforeRowId = null, int? limit = null,
            CancellationToken ct = default) =>
            _inner.LoadRowsAsync(sessionId, beforeRowId, limit, ct);

        public Task<SessionSendReceipt> SendAsync(string sessionId, string text, CancellationToken ct = default) =>
            SendAsync(sessionId, text, null, ct);

        public async Task<SessionSendReceipt> SendAsync(string sessionId, string text,
            IReadOnlyList<AttachmentRefDto>? attachments, CancellationToken ct = default)
        {
            var cloned = attachments is { Count: > 0 }
                ? attachments.Select(a => a with { }).ToArray()
                : Array.Empty<AttachmentRefDto>();
            SentMessages.Add(new RecordedSend(sessionId, text, cloned));

            if (SendOverride is not null)
            {
                return await SendOverride(sessionId, text, cloned);
            }

            var turnNum = Interlocked.Increment(ref _turnSeq);
            return new SessionSendReceipt($"turn-{turnNum}", true, $"user-{turnNum}");
        }

        public Task InterruptAsync(string sessionId, string? reason = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task SetTitleAsync(string sessionId, string title, CancellationToken ct = default) =>
            _inner.SetTitleAsync(sessionId, title, ct);

        public Task SetModeAsync(string sessionId, string mode, CancellationToken ct = default) =>
            _inner.SetModeAsync(sessionId, mode, ct);

        public Task SubscribeAsync(string sessionId, CancellationToken ct = default) =>
            _inner.SubscribeAsync(sessionId, ct);

        public Task UnsubscribeAsync(string sessionId, CancellationToken ct = default) =>
            _inner.UnsubscribeAsync(sessionId, ct);

        public Task<SessionFileChangesResult> GetFileChangesAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null, string? baseLogEpoch = null,
            CancellationToken ct = default) =>
            _inner.GetFileChangesAsync(sessionId, target, baseRevision, baseLogEpoch, ct);

        public Task<SessionRewindPreviewResult> PreviewRewindAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null, string? baseLogEpoch = null,
            CancellationToken ct = default) =>
            _inner.PreviewRewindAsync(sessionId, target, baseRevision, baseLogEpoch, ct);

        public Task<SessionRewindResult> RewindAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null, string? baseLogEpoch = null,
            CancellationToken ct = default) =>
            _inner.RewindAsync(sessionId, target, baseRevision, baseLogEpoch, ct);

        public Task<SessionForkResult> ForkAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null, string? baseLogEpoch = null,
            CancellationToken ct = default) =>
            _inner.ForkAsync(sessionId, target, baseRevision, baseLogEpoch, ct);

        public Task<SessionResyncResult> ResyncAsync(string sessionId, string? logEpoch = null,
            long? fromSeq = null, bool forceSnapshot = false, CancellationToken ct = default) =>
            _inner.ResyncAsync(sessionId, logEpoch, fromSeq, forceSnapshot, ct);
    }

    private sealed class RecordingAuthModelService : IAuthModelService
    {
        private readonly IAuthModelService _inner;

        public RecordingAuthModelService(IAuthModelService inner) => _inner = inner;

        public List<(string SessionId, string ProviderId, string ModelId, string? ThoughtLevel)> Selections { get; } = [];

        public Task<AuthStatus> GetStatusAsync(CancellationToken ct = default) => _inner.GetStatusAsync(ct);

        public Task<IReadOnlyList<ModelDescriptor>> ListModelsAsync(string? sessionId = null,
            CancellationToken ct = default) => _inner.ListModelsAsync(sessionId, ct);

        public Task<ModelSelection> SelectAsync(string providerId, string modelId, string scope = "session",
            string? sessionId = null, CancellationToken ct = default) =>
            SelectAsync(providerId, modelId, scope, sessionId, null, ct);

        public async Task<ModelSelection> SelectAsync(string providerId, string modelId, string scope,
            string? sessionId, string? thoughtLevel, CancellationToken ct = default)
        {
            Selections.Add((sessionId ?? string.Empty, providerId, modelId, thoughtLevel));
            return await _inner.SelectAsync(providerId, modelId, scope, sessionId, thoughtLevel, ct);
        }

        public Task<AuthFlow> StartAuthAsync(string provider, CancellationToken ct = default) =>
            _inner.StartAuthAsync(provider, ct);

        public Task<AuthPoll> PollAuthAsync(string flowId, CancellationToken ct = default) =>
            _inner.PollAuthAsync(flowId, ct);

        public Task CancelAuthAsync(string? flowId = null, CancellationToken ct = default) =>
            _inner.CancelAuthAsync(flowId, ct);

        public Task LogoutAsync(string? provider = null, CancellationToken ct = default) =>
            _inner.LogoutAsync(provider, ct);

        public Task<AuthPoll> NotifyCallbackAsync(string state, string? code = null, string? flowId = null,
            CancellationToken ct = default) => _inner.NotifyCallbackAsync(state, code, flowId, ct);
    }

    private sealed class ControlledTaskService : ITaskService
    {
        private readonly ITaskService _inner;

        public ControlledTaskService(ITaskService inner)
        {
            _inner = inner;
            _inner.IndexChanged += c => IndexChanged?.Invoke(c);
        }

        public List<string> DeletedTaskIds { get; } = [];

        public event Action<TaskIndexChanged>? IndexChanged;

        public Task<TaskPage> ListAsync(string? projectId = null, string? cursor = null, int limit = 50,
            CancellationToken ct = default) =>
            _inner.ListAsync(projectId, cursor, limit, ct);

        public Task DeleteAsync(string taskId, string? workspacePath = null, CancellationToken ct = default)
        {
            DeletedTaskIds.Add(taskId);
            return Task.CompletedTask;
        }

        public Task ArchiveAsync(string taskId, bool archived = true, string? workspacePath = null,
            CancellationToken ct = default) =>
            _inner.ArchiveAsync(taskId, archived, workspacePath, ct);

        public void Dispose() => IndexChanged = null;
    }

    private sealed class FakeTelemetryService : ITelemetryService
    {
        public event Action<TurnMetricsDto>? TurnMetricsReceived;

        public void Raise(TurnMetricsDto metrics) => TurnMetricsReceived?.Invoke(metrics);

        public Task<SessionTurnMetricsResult> GetTurnMetricsAsync(string? sessionId = null,
            string? turnId = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionTurnMetricsResult());

        public Task<UsageDetailResult> GetUsageDetailAsync(UsageDetailParams parameters,
            CancellationToken ct = default) =>
            Task.FromResult(new UsageDetailResult());

        public Task<UsageExportResult> ExportUsageAsync(UsageExportParams parameters,
            CancellationToken ct = default) =>
            Task.FromResult(new UsageExportResult());

        public void Dispose() => TurnMetricsReceived = null;
    }

    private static async Task<(MockStack Stack, ControlledSessionService Sessions, RecordingAuthModelService AuthModels, FakeTelemetryService Telemetry, MainViewModel Main)>
        CreateHarnessAsync()
    {
        var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 0,
            PromptPermissionOnFirstSend = false,
        });
        var sessions = new ControlledSessionService(stack.Sessions);
        var tasks = new ControlledTaskService(stack.Tasks);
        var authModels = new RecordingAuthModelService(stack.AuthModels);
        var telemetry = new FakeTelemetryService();
        var main = new MainViewModel(
            new CoreHostServices(stack.Host, stack.Projects, tasks, sessions, stack.Interactions, authModels),
            new FakePresenter(),
            new WorkspaceFeatureServices(Telemetry: telemetry));
        await main.EnsureInitializedAsync();

        // Seed a model with reasoning levels so reasoningLevel snapshot/restore/apply is deterministic.
        main.Composer.SetModels([
            new ModelDescriptor(
                "openai",
                "gpt-5",
                "GPT-5",
                null,
                Selected: true,
                Available: true,
                ProviderName: "OpenAI",
                ReasoningLevels: ["low", "medium", "high"],
                CurrentReasoningLevel: "medium"),
        ]);

        return (stack, sessions, authModels, telemetry, main);
    }

    [Fact]
    public async Task Enqueue_while_streaming_captures_immutable_snapshot_and_respects_ime_guard()
    {
        var (stack, sessions, _, _, main) = await CreateHarnessAsync();
        await using var _ = stack;
        using var __ = main;

        main.Composer.Text = "第一条消息";
        main.SendCommand.Execute(null);
        Assert.True(main.Session.IsStreaming);
        Assert.Single(sessions.SentMessages);

        // IME composition blocks queuing.
        main.Composer.Text = "正在输入拼音";
        main.Composer.IsComposing = true;
        main.SendCommand.Execute(null);
        Assert.False(main.Composer.HasQueuedMessages);
        Assert.Equal("正在输入拼音", main.Composer.Text);

        // Commit IME, add attachment + reasoning level, then enqueue.
        main.Composer.IsComposing = false;
        var att = new AttachmentRefDto
        {
            Ref = "att-1",
            FileName = "spec.md",
            Mime = "text/markdown",
            Bytes = 512,
        };
        main.Composer.AddAttachment(att);
        main.Composer.RestoreReasoningLevel("high");
        main.Composer.Text = "  第二条\n多行提示词  ";
        main.QueueMessageCommand.Execute(null);

        Assert.Equal(string.Empty, main.Composer.Text);
        Assert.False(main.Composer.HasAttachments);
        Assert.Single(main.Composer.QueuedMessages);
        Assert.Equal("待发送队列 (1)", main.Composer.QueueHeaderLabel);

        var item = main.Composer.QueuedMessages[0];
        Assert.False(string.IsNullOrWhiteSpace(item.Id));
        Assert.Equal(main.Session.SessionId, item.SessionId);
        Assert.Equal("第二条\n多行提示词", item.Text);
        Assert.Equal("第二条 多行提示词", item.PreviewText);
        Assert.Equal("high", item.ReasoningLevel);
        Assert.True(item.HasAttachments);
        Assert.Equal(1, item.AttachmentCount);
        Assert.Equal("spec.md", item.Attachments[0].FileName);
        Assert.Equal(1, item.OrderIndex);
        Assert.False(item.CanMoveUp);
        Assert.NotEqual(default, item.EnqueuedAtUtc);

        // Subsequent composer edits do not mutate the queued snapshot.
        main.Composer.AddAttachment(new AttachmentRefDto { Ref = "att-2", FileName = "other.txt", Mime = "text/plain", Bytes = 10 });
        main.Composer.RestoreReasoningLevel("low");
        Assert.Single(item.Attachments);
        Assert.Equal("high", item.ReasoningLevel);
        Assert.Single(sessions.SentMessages);
    }

    [Fact]
    public async Task Fifo_auto_dispatch_sends_queued_items_in_order_with_attachments_and_reasoning_level()
    {
        var (stack, sessions, authModels, _, main) = await CreateHarnessAsync();
        await using var _ = stack;
        using var __ = main;

        var sid = main.Session.SessionId!;
        main.Composer.Text = "第一轮";
        main.SendCommand.Execute(null);
        Assert.True(main.Session.IsStreaming);

        // Enqueue item 1 (with attachment + high reasoning) and item 2 (low reasoning).
        var att = new AttachmentRefDto { Ref = "att-q1", FileName = "patch.diff", Mime = "text/plain", Bytes = 256 };
        main.Composer.AddAttachment(att);
        main.Composer.RestoreReasoningLevel("high");
        main.Composer.Text = "第二轮（排队1）";
        main.SendCommand.Execute(null);

        main.Composer.RestoreReasoningLevel("low");
        main.Composer.Text = "第三轮（排队2）";
        main.QueueMessageCommand.Execute(null);

        Assert.Equal(2, main.Composer.QueuedCount);
        Assert.Single(sessions.SentMessages);

        // First turn finishes normally -> item 1 dispatches automatically (after async reasoningLevel apply).
        sessions.EmitTurnEnd(sid);
        await WaitUntilAsync(() => sessions.SentMessages.Count == 2 && main.Session.IsStreaming);
        Assert.Equal("第二轮（排队1）", sessions.SentMessages[1].Text);
        Assert.Single(sessions.SentMessages[1].Attachments);
        Assert.Equal("att-q1", sessions.SentMessages[1].Attachments[0].Ref);
        Assert.Contains(authModels.Selections, s => s.SessionId == sid && s.ThoughtLevel == "high");
        Assert.Equal(1, main.Composer.QueuedCount);
        Assert.Equal("第三轮（排队2）", main.Composer.QueuedMessages[0].Text);
        Assert.Equal(1, main.Composer.QueuedMessages[0].OrderIndex);
        Assert.True(main.Session.IsStreaming);

        // Second turn finishes normally -> item 2 dispatches automatically.
        sessions.EmitTurnEnd(sid);
        await WaitUntilAsync(() => sessions.SentMessages.Count == 3 && main.Session.IsStreaming);
        Assert.Equal("第三轮（排队2）", sessions.SentMessages[2].Text);
        Assert.Empty(sessions.SentMessages[2].Attachments);
        Assert.Contains(authModels.Selections, s => s.SessionId == sid && s.ThoughtLevel == "low");
        Assert.Equal(0, main.Composer.QueuedCount);
        Assert.False(main.Composer.HasQueuedMessages);
    }

    [Fact]
    public async Task Manual_stop_pauses_queue_preserving_items_and_resume_dispatches_head()
    {
        var (stack, sessions, _, _, main) = await CreateHarnessAsync();
        await using var _ = stack;
        using var __ = main;

        var sid = main.Session.SessionId!;
        main.Composer.Text = "回合一";
        main.SendCommand.Execute(null);

        main.Composer.Text = "排队一";
        main.SendCommand.Execute(null);
        main.Composer.Text = "排队二";
        main.SendCommand.Execute(null);

        Assert.Equal(2, main.Composer.QueuedCount);

        // User stops active turn: MUST pause queue and preserve both items without firing.
        await main.StopCommand.ExecuteAsync(null);
        Assert.False(main.Session.IsStreaming);
        Assert.True(main.Composer.IsQueuePaused);
        Assert.True(main.Composer.ShowQueuePausedBadge);
        Assert.True(main.CanResumeInputQueue);
        Assert.Equal(2, main.Composer.QueuedCount);
        Assert.Single(sessions.SentMessages);

        // Even if a late TurnEnd arrives from the interrupted turn, it must NOT auto-dispatch.
        sessions.EmitTurnEnd(sid);
        Assert.Single(sessions.SentMessages);
        Assert.Equal(2, main.Composer.QueuedCount);

        // Manual resume immediately dispatches head item ("排队一").
        main.ResumeQueueCommand.Execute(null);
        Assert.False(main.Composer.IsQueuePaused);
        Assert.Equal(2, sessions.SentMessages.Count);
        Assert.Equal("排队一", sessions.SentMessages[1].Text);
        Assert.Equal(1, main.Composer.QueuedCount);
        Assert.True(main.Session.IsStreaming);

        // Completing "排队一" now auto-dispatches "排队二".
        sessions.EmitTurnEnd(sid);
        Assert.Equal(3, sessions.SentMessages.Count);
        Assert.Equal("排队二", sessions.SentMessages[2].Text);
        Assert.Equal(0, main.Composer.QueuedCount);
    }

    [Fact]
    public async Task Turn_error_pauses_queue_without_auto_firing_and_resume_recovers()
    {
        var (stack, sessions, _, telemetry, main) = await CreateHarnessAsync();
        await using var _ = stack;
        using var __ = main;

        var sid = main.Session.SessionId!;
        main.Composer.Text = "会出错的回合";
        main.SendCommand.Execute(null);

        main.Composer.Text = "后续任务 A";
        main.SendCommand.Execute(null);

        // Error row followed by TurnEnd -> must pause queue and NOT auto-fire.
        sessions.EmitErrorRow(sid, "model rate limit exceeded");
        sessions.EmitTurnEnd(sid);

        Assert.False(main.Session.IsStreaming);
        Assert.True(main.Composer.IsQueuePaused);
        Assert.Equal(1, main.Composer.QueuedCount);
        Assert.Single(sessions.SentMessages);

        // Resume dispatches "后续任务 A", then enqueue "后续任务 B" and end turn with failed metrics.
        main.ResumeQueueCommand.Execute(null);
        Assert.Equal(2, sessions.SentMessages.Count);
        Assert.Equal("后续任务 A", sessions.SentMessages[1].Text);

        main.Composer.Text = "后续任务 B";
        main.SendCommand.Execute(null);

        telemetry.Raise(new TurnMetricsDto
        {
            SessionId = sid,
            TurnId = main.Session.ActiveTurnId ?? string.Empty,
            Status = "failed",
        });

        Assert.False(main.Session.IsStreaming);
        Assert.True(main.Composer.IsQueuePaused);
        Assert.Equal(1, main.Composer.QueuedCount);
        Assert.Equal(2, sessions.SentMessages.Count);
    }

    [Fact]
    public async Task Queuing_new_message_while_idle_and_paused_resumes_and_dispatches_head_immediately()
    {
        var (stack, sessions, _, _, main) = await CreateHarnessAsync();
        await using var _ = stack;
        using var __ = main;

        var sid = main.Session.SessionId!;
        main.Composer.Text = "初始消息";
        main.SendCommand.Execute(null);

        main.Composer.Text = "队列首条";
        main.SendCommand.Execute(null);
        await main.StopCommand.ExecuteAsync(null);

        Assert.False(main.Session.IsStreaming);
        Assert.True(main.Composer.IsQueuePaused);
        Assert.Equal(1, main.Composer.QueuedCount);

        // User submits a new message while idle and paused: resumes and dispatches head ("队列首条") first!
        main.Composer.Text = "新追加的消息";
        main.SendCommand.Execute(null);

        Assert.False(main.Composer.IsQueuePaused);
        Assert.Equal(2, sessions.SentMessages.Count);
        Assert.Equal("队列首条", sessions.SentMessages[1].Text);
        Assert.Equal(1, main.Composer.QueuedCount);
        Assert.Equal("新追加的消息", main.Composer.QueuedMessages[0].Text);

        // Finishing "队列首条" dispatches "新追加的消息" next.
        sessions.EmitTurnEnd(sid);
        Assert.Equal(3, sessions.SentMessages.Count);
        Assert.Equal("新追加的消息", sessions.SentMessages[2].Text);
        Assert.Equal(0, main.Composer.QueuedCount);
    }

    [Fact]
    public async Task Edit_move_up_remove_and_clear_queue_operations_work_cleanly()
    {
        var (stack, _, _, _, main) = await CreateHarnessAsync();
        await using var _ = stack;
        using var __ = main;

        main.Composer.Text = "正在运行的回合";
        main.SendCommand.Execute(null);

        main.Composer.RestoreReasoningLevel("low");
        main.Composer.Text = "第一条排队";
        main.SendCommand.Execute(null);

        var att = new AttachmentRefDto { Ref = "att-edit", FileName = "design.md", Mime = "text/markdown", Bytes = 1024 };
        main.Composer.AddAttachment(att);
        main.Composer.RestoreReasoningLevel("high");
        main.Composer.Text = "第二条排队（带附件）";
        main.SendCommand.Execute(null);

        main.Composer.RestoreReasoningLevel("medium");
        main.Composer.Text = "第三条排队";
        main.SendCommand.Execute(null);

        Assert.Equal(3, main.Composer.QueuedCount);
        Assert.False(main.Composer.QueuedMessages[0].CanMoveUp);
        Assert.True(main.Composer.QueuedMessages[1].CanMoveUp);
        Assert.True(main.Composer.QueuedMessages[2].CanMoveUp);

        // Move item 3 up -> order becomes [1, 3, 2].
        var third = main.Composer.QueuedMessages[2];
        main.MoveQueuedMessageUpCommand.Execute(third);
        Assert.Equal(["第一条排队", "第三条排队", "第二条排队（带附件）"],
            main.Composer.QueuedMessages.Select(q => q.Text));
        Assert.Equal([1, 2, 3], main.Composer.QueuedMessages.Select(q => q.OrderIndex));

        // Edit item 2 (now at index 2) back into composer: restores text, attachments, reasoningLevel, removes from queue.
        var toEdit = main.Composer.QueuedMessages[2];
        main.EditQueuedMessageCommand.Execute(toEdit);
        Assert.Equal("第二条排队（带附件）", main.Composer.Text);
        Assert.Single(main.Composer.PendingAttachments);
        Assert.Equal("att-edit", main.Composer.PendingAttachments[0].Ref);
        Assert.Equal("high", main.Composer.SelectedReasoningLevel);
        Assert.Equal(2, main.Composer.QueuedCount);

        // Remove single item ("第三条排队").
        main.RemoveQueuedMessageCommand.Execute(main.Composer.QueuedMessages[1]);
        Assert.Single(main.Composer.QueuedMessages);
        Assert.Equal("第一条排队", main.Composer.QueuedMessages[0].Text);
        Assert.Equal(1, main.Composer.QueuedMessages[0].OrderIndex);

        // Clear all.
        main.ClearQueueCommand.Execute(null);
        Assert.False(main.Composer.HasQueuedMessages);
        Assert.False(main.Composer.IsQueuePaused);
    }

    [Fact]
    public async Task Per_session_queue_isolation_and_cleanup_on_delete()
    {
        var (stack, sessions, _, _, main) = await CreateHarnessAsync();
        await using var _ = stack;
        using var __ = main;

        var sessionA = main.Session.SessionId!;
        main.Composer.Text = "A-主回合";
        main.SendCommand.Execute(null);

        main.Composer.Text = "A-排队1";
        main.SendCommand.Execute(null);
        main.Composer.Text = "A-排队2";
        main.SendCommand.Execute(null);
        Assert.Equal(2, main.Composer.QueuedCount);

        // Switch to a brand-new Session B: Session A's queue must NOT leak into Session B.
        await main.NewSessionCommand.ExecuteAsync(null);
        var sessionB = main.Session.SessionId!;
        Assert.NotEqual(sessionA, sessionB);
        Assert.False(main.Composer.HasQueuedMessages);
        Assert.Equal(2, main.Composer.GetQueuedCount(sessionA));

        // Start a turn in Session B and queue B-排队1.
        main.Composer.Text = "B-主回合";
        main.SendCommand.Execute(null);
        main.Composer.Text = "B-排队1";
        main.SendCommand.Execute(null);
        Assert.Single(main.Composer.QueuedMessages);
        Assert.Equal("B-排队1", main.Composer.QueuedMessages[0].Text);

        // Complete Session B's turn: ONLY B-排队1 dispatches into Session B (never Session A's items!).
        sessions.EmitTurnEnd(sessionB);
        Assert.Equal(3, sessions.SentMessages.Count);
        Assert.Equal(sessionB, sessions.SentMessages[2].SessionId);
        Assert.Equal("B-排队1", sessions.SentMessages[2].Text);
        Assert.Equal(0, main.Composer.QueuedCount);
        Assert.Equal(2, main.Composer.GetQueuedCount(sessionA));

        // Switch back to Session A: A's queued items are still preserved.
        await main.ActivateSessionAsync(sessionA, main.Projects.SelectedProject?.PrimaryRoot);
        Assert.Equal(sessionA, main.Session.SessionId);
        Assert.Equal(2, main.Composer.QueuedCount);
        Assert.Equal(["A-排队1", "A-排队2"], main.Composer.QueuedMessages.Select(q => q.Text));

        // Deleting Session A removes its queue cleanly.
        var taskA = new TaskItemViewModel(new TaskItem(
            sessionA,
            main.Projects.SelectedProject?.Id ?? string.Empty,
            "Session A",
            "idle",
            null,
            DateTimeOffset.UtcNow,
            false,
            false));
        await main.DeleteTaskAsync(taskA);
        Assert.Equal(0, main.Composer.GetQueuedCount(sessionA));

        // Removing a session via session.index event also cleans up its stored queue.
        main.Composer.EnqueueMessage("sess-orphan", "待清理消息");
        Assert.Equal(1, main.Composer.GetQueuedCount("sess-orphan"));
        sessions.EmitSessionRemoved("sess-orphan");
        Assert.Equal(0, main.Composer.GetQueuedCount("sess-orphan"));

        // Clearing an active session cleanly removes its stored queue.
        var activeSid = main.Session.SessionId!;
        main.Composer.EnqueueMessage(activeSid, "清空会话前排队消息");
        Assert.Equal(1, main.Composer.GetQueuedCount(activeSid));
        main.Session.Clear();
        Assert.Equal(0, main.Composer.GetQueuedCount(activeSid));
        Assert.False(main.Composer.HasQueuedMessages);
    }

    [Fact]
    public async Task Reentrancy_stale_metrics_and_send_failure_are_handled_safely()
    {
        var (stack, sessions, _, telemetry, main) = await CreateHarnessAsync();
        await using var _ = stack;
        using var __ = main;

        var sid = main.Session.SessionId!;
        main.Composer.Text = "Turn 1";
        main.SendCommand.Execute(null);
        var turn1Id = main.Session.ActiveTurnId!;

        main.Composer.Text = "Queued 1";
        main.SendCommand.Execute(null);
        main.Composer.Text = "Queued 2";
        main.SendCommand.Execute(null);

        // Hold Queued 1's SendAsync in-flight to verify re-entrancy protection.
        var sendGate = new TaskCompletionSource<SessionSendReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        sessions.SendOverride = (_, _, _) => sendGate.Task;

        sessions.EmitTurnEnd(sid);
        // Duplicate TurnEnd while dispatch is already in-flight must NOT double-dispatch Queued 2.
        sessions.EmitTurnEnd(sid);

        Assert.Equal(2, sessions.SentMessages.Count);
        Assert.Equal("Queued 1", sessions.SentMessages[1].Text);
        Assert.Equal(1, main.Composer.QueuedCount);
        Assert.Equal("Queued 2", main.Composer.QueuedMessages[0].Text);

        // Complete Queued 1's SendAsync -> now active turn is turn-2.
        sendGate.SetResult(new SessionSendReceipt("turn-2", true, "user-2"));
        await WaitUntilAsync(() => main.Session.IsStreaming && main.Session.ActiveTurnId == "turn-2");
        Assert.True(main.Session.IsStreaming);
        Assert.Equal("turn-2", main.Session.ActiveTurnId);

        // A late TurnMetrics for turn-1 must NOT finish turn-2 or fire Queued 2!
        telemetry.Raise(new TurnMetricsDto
        {
            SessionId = sid,
            TurnId = turn1Id,
            Status = "completed",
        });
        Assert.True(main.Session.IsStreaming);
        Assert.Equal(2, sessions.SentMessages.Count);
        Assert.Equal(1, main.Composer.QueuedCount);

        // Now fail Queued 2's SendAsync -> Queued 2 must be requeued at front and queue paused (never lost!).
        sessions.SendOverride = (_, _, _) => throw new InvalidOperationException("network boom");
        sessions.EmitTurnEnd(sid);
        await WaitUntilAsync(() => main.Composer.IsQueuePaused && sessions.SentMessages.Count == 3);

        Assert.Equal(3, sessions.SentMessages.Count);
        Assert.Equal("Queued 2", sessions.SentMessages[2].Text);
        Assert.Equal(1, main.Composer.QueuedCount);
        Assert.Equal("Queued 2", main.Composer.QueuedMessages[0].Text);
        Assert.True(main.Composer.IsQueuePaused);
    }

    [Fact]
    public async Task Switching_session_while_send_in_flight_does_not_stuck_idle_session_or_wipe_new_attachments()
    {
        var (stack, sessions, _, _, main) = await CreateHarnessAsync();
        await using var _ = stack;
        using var __ = main;

        var sessionA = main.Session.SessionId!;

        var attachSent = new AttachmentRefDto { Ref = "up-sent", FileName = "sent.txt", Mime = "text/plain", Bytes = 10 };
        var attachFollowUp = new AttachmentRefDto { Ref = "up-followup", FileName = "followup.txt", Mime = "text/plain", Bytes = 20 };

        var sendAGate = new TaskCompletionSource<SessionSendReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        sessions.SendOverride = (sid, _, _) =>
            sid == sessionA
                ? sendAGate.Task
                : Task.FromResult(new SessionSendReceipt("turn-b-1", true, "user-b-1"));

        // Start direct send on Session A with attachSent -> attachSent is consumed synchronously.
        main.Composer.AddAttachment(attachSent);
        main.Composer.Text = "Message on A";
        main.SendCommand.Execute(null);
        Assert.True(main.IsSending);
        Assert.Empty(main.Composer.PendingAttachments);

        // User adds a new attachment while Session A's send RPC is still in flight.
        main.Composer.AddAttachment(attachFollowUp);
        Assert.Single(main.Composer.PendingAttachments);

        // Switch to a brand-new idle Session B while Session A's send RPC is still in flight.
        await main.NewSessionCommand.ExecuteAsync(null);
        var sessionB = main.Session.SessionId!;
        Assert.NotEqual(sessionA, sessionB);
        Assert.False(main.IsSending);

        // Sending on idle Session B must send immediately (NOT get stuck in queue!).
        main.Composer.Text = "Immediate on B";
        main.SendCommand.Execute(null);
        await WaitUntilAsync(() => sessions.SentMessages.Any(m => m.SessionId == sessionB));

        Assert.Equal(0, main.Composer.GetQueuedCount(sessionB));
        Assert.Contains(sessions.SentMessages, m => m.SessionId == sessionB && m.Text == "Immediate on B");

        // Complete Session A's in-flight send after adding a new attachment on Session B -> must NOT wipe it.
        var attachNewOnB = new AttachmentRefDto { Ref = "up-b-new", FileName = "b.txt", Mime = "text/plain", Bytes = 30 };
        main.Composer.AddAttachment(attachNewOnB);
        sendAGate.SetResult(new SessionSendReceipt("turn-a-1", true, "user-a-1"));
        await Task.Delay(30);

        Assert.Single(main.Composer.PendingAttachments);
        Assert.Equal("up-b-new", main.Composer.PendingAttachments[0].Ref);
    }

    [Fact]
    public async Task EditQueuedMessage_swaps_existing_draft_losslessly_and_enforces_queue_cap()
    {
        var (stack, _, _, _, main) = await CreateHarnessAsync();
        await using var _ = stack;
        using var __ = main;

        var sid = main.Session.SessionId!;
        var q1 = main.Composer.EnqueueMessage(sid, "First queued");
        main.Composer.EnqueueMessage(sid, "Second queued");

        // Composer has an unsent draft when clicking Edit on q1 -> swap draft into slot 0 instead of dropping it.
        main.Composer.Text = "Unsent draft";
        Assert.True(main.Composer.EditQueuedMessage(q1));
        Assert.Equal("First queued", main.Composer.Text);
        Assert.Equal(2, main.Composer.QueuedCount);
        Assert.Equal("Unsent draft", main.Composer.QueuedMessages[0].Text);
        Assert.Equal("Second queued", main.Composer.QueuedMessages[1].Text);

        // Fill up to MaxQueuedMessagesPerSession and verify cap enforcement.
        while (main.Composer.GetQueuedCount(sid) < ComposerViewModel.MaxQueuedMessagesPerSession)
        {
            main.Composer.EnqueueMessage(sid, "Item " + main.Composer.GetQueuedCount(sid));
        }

        Assert.False(main.Composer.CanEnqueueForSession(sid));
        main.Composer.Text = "Overflow draft";
        Assert.Null(main.Composer.EnqueueCurrentInput(sid));
        Assert.Equal("Overflow draft", main.Composer.Text);
        Assert.Throws<InvalidOperationException>(() => main.Composer.EnqueueMessage(sid, "Too many"));
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Condition was not met within {timeoutMs} ms.");
            }
            await Task.Delay(10);
        }
    }
}
