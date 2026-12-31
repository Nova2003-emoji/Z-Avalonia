using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Interaction;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

/// <summary>M7.2 conversation cards: thinking capsules, tool aggregation, bubbles, rate footers.</summary>
public sealed class M72TranscriptCardsTests
{
    private static TranscriptMessage Row(string partId, TranscriptRole role, string text,
        string? toolName = null, string? turnId = null) =>
        new(partId, role, text, DateTimeOffset.UnixEpoch, toolName, false, turnId);

    [Fact]
    public void ThinkingBlockBecomesACollapsedCapsuleAndKeepsTheAnswerBody()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync(
        [
            Row("a1", TranscriptRole.Assistant, """
                > 🧠 Thinking · 4.2s
                > first reasoning line
                > second reasoning line

                ## Answer
                body text
                """),
        ], windowStart: 0);

        Assert.Equal(2, cards.Cards.Count);
        var thinking = cards.Cards[0];
        Assert.True(thinking.IsThinking);
        Assert.Equal("思考过程", thinking.Title);
        Assert.Equal("4.2s", thinking.Meta);
        Assert.Contains("first reasoning line", thinking.Text);
        Assert.DoesNotContain("Thinking", thinking.Text);
        Assert.False(thinking.IsExpanded);

        thinking.ToggleExpandedCommand.Execute(null);
        Assert.True(thinking.IsExpanded);

        var answer = cards.Cards[1];
        Assert.True(answer.IsAssistant);
        Assert.Contains("## Answer", answer.Markdown);
        Assert.DoesNotContain("second reasoning line", answer.Markdown);
    }

    [Fact]
    public void ReasoningRowsBecomeThinkingCapsulesWithoutABlockquoteHeader()
    {
        var cards = new TranscriptCardsViewModel();
        var row = new TranscriptMessage("r1", TranscriptRole.Assistant, "先读文件，再改绑定。",
            DateTimeOffset.UnixEpoch, null, false, "turn-x", "reasoning");
        cards.Sync([row], windowStart: 0);

        var thinking = Assert.Single(cards.Cards);
        Assert.True(thinking.IsThinking);
        Assert.Equal("思考过程", thinking.Title);
        Assert.Contains("先读文件", thinking.Text);
        Assert.False(thinking.IsExpanded);
    }

    [Fact]
    public void ConsecutiveReadOnlyToolsAggregateIntoOneLine()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync(
        [
            Row("t1", TranscriptRole.Tool, """
                src/A.cs
                src/B.cs
                src/C.cs
                — 3 files, 420 lines read
                """, "Read"),
            Row("t2", TranscriptRole.Tool, "composer|ring -> 12 matches in 4 files", "Grep"),
        ], windowStart: 4);

        var group = Assert.Single(cards.Cards);
        Assert.True(group.IsToolGroup);
        Assert.Equal("探索了 3 个文件 · 1 次搜索", group.Summary);
        Assert.Equal(2, group.GroupRows.Count);
        Assert.Equal("Read", group.GroupRows[0].Name);
        Assert.Equal(4, group.RowId);
        Assert.False(group.IsExpanded);
        group.ToggleExpandedCommand.Execute(null);
        Assert.True(group.IsExpanded);
    }

    [Fact]
    public void SingleEditToolKeepsADiffBadgeAndColoredLines()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync(
        [
            Row("e1", TranscriptRole.Tool, """
                --- a/src/App.axaml
                +++ b/src/App.axaml
                @@ -1,2 +1,3 @@
                -old line
                +new line
                +another line
                """, "Edit"),
        ], windowStart: 0);

        var tool = Assert.Single(cards.Cards);
        Assert.True(tool.IsTool);
        Assert.Equal("Edit", tool.ToolName);
        Assert.True(tool.HasDiff);
        Assert.Equal("+2 -1", tool.DiffBadge);
        Assert.Contains(tool.DiffLines, line => line.IsAdded);
        Assert.Contains(tool.DiffLines, line => line.IsRemoved);
        Assert.Contains(tool.DiffLines, line => line.IsHeaderRow);
    }

    [Fact]
    public void ShellCommandsDoNotFakeADiffBadgeFromTheirOwnFlags()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync(
        [
            Row("s1", TranscriptRole.Tool, "$ cargo build --release\n-d --verbose\n+debug", "Bash"),
        ], windowStart: 0);

        var tool = Assert.Single(cards.Cards);
        Assert.True(tool.IsTool);
        Assert.False(tool.HasDiff);
        Assert.Equal(string.Empty, tool.DiffBadge);
    }

    [Fact]
    public async Task SessionIdChangeNotifiesHasSessionForTheComposerBindings()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var session = new SessionViewModel(stack.Sessions);
        var raised = false;
        session.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SessionViewModel.HasSession)) raised = true;
        };

        session.SessionId = "sess_binding";
        Assert.True(session.HasSession);
        Assert.True(raised);
    }

    [Fact]
    public void LongUserBubbleCollapsesAtOneHundredAndTwentyPixels()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync(
        [
            Row("u1", TranscriptRole.User,
                "line1\nline2\nline3\nline4\nline5\nline6\nline7"),
            Row("u2", TranscriptRole.User, "short"),
        ], windowStart: 0);

        var longBubble = cards.Cards[0];
        Assert.True(longBubble.IsUser);
        Assert.True(longBubble.CanCollapse);
        Assert.Equal(120, longBubble.UserBodyMaxHeight);
        Assert.Equal("展开", longBubble.ExpandLabel);

        longBubble.ToggleExpandedCommand.Execute(null);
        Assert.Equal(double.PositiveInfinity, longBubble.UserBodyMaxHeight);
        Assert.Equal("收起", longBubble.ExpandLabel);

        Assert.False(cards.Cards[1].CanCollapse);
    }

    [Fact]
    public void CompactionNodeRendersBeforeAfterAndDuration()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync(
        [
            Row("c1", TranscriptRole.System, "上下文压缩完成：128.4k → 41.7k tok · 3.2s"),
        ], windowStart: 0);

        var divider = Assert.Single(cards.Cards);
        Assert.True(divider.IsCompression);
        Assert.Equal("上下文已压缩", divider.Title);
        Assert.Equal("128.4k → 41.7k · 3.2s", divider.Meta);
    }

    [Fact]
    public void RateFooterBindsTurnMetricsAndStreamingReusesTheSameCard()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync([Row("a1", TranscriptRole.Assistant, "first", turnId: "turn-1")], 0);
        var card = Assert.Single(cards.Cards);

        cards.ApplyTurnMetrics(new TurnMetricsDto
        {
            SessionId = "s1",
            TurnId = "turn-1",
            Status = "completed",
            ModelId = "deepseek-v4.1",
            TokPerSec = 68.4,
            TtftMs = 800,
            OutputTokens = 1240,
            DurationMs = 18200,
            CostUsd = 0.0037,
        });
        Assert.True(card.HasRateSummary);
        Assert.Contains("68.4 tok/s", card.RateSummary);
        Assert.Contains("1,240 tok", card.RateSummary);

        cards.Sync([Row("a1", TranscriptRole.Assistant, "first and more", turnId: "turn-1")], 0);
        Assert.Same(card, Assert.Single(cards.Cards));
        Assert.Equal("first and more", card.Markdown);
        Assert.True(card.HasRateSummary);
    }

    [Fact]
    public void ModePillCyclesAndNeverRendersTheRawBuildToken()
    {
        var composer = new ComposerViewModel();
        Assert.Equal("自主模式", composer.ModeLabel);
        Assert.True(composer.IsBuildMode);
        Assert.Contains("@ 引用文件", composer.Placeholder);

        var modes = new List<string>();
        composer.ModeChanged += mode => modes.Add(mode);
        composer.CycleModeCommand.Execute(null);
        Assert.Equal("yolo", composer.Mode);
        Assert.Equal("完全访问", composer.ModeLabel);
        composer.CycleModeCommand.Execute(null);
        Assert.Equal("plan", composer.Mode);
        Assert.Equal("计划模式", composer.ModeLabel);
        composer.CycleModeCommand.Execute(null);
        Assert.Equal("guarded", composer.Mode);
        Assert.Equal("变更前确认", composer.ModeLabel);
        composer.CycleModeCommand.Execute(null);
        Assert.Equal("build", composer.Mode);
        Assert.Equal("自主模式", composer.ModeLabel);
        Assert.Equal(["yolo", "plan", "guarded", "build"], modes);

        composer.ToggleModeMenuCommand.Execute(null);
        Assert.True(composer.IsModeMenuOpen);
        composer.SelectModeCommand.Execute("plan");
        Assert.False(composer.IsModeMenuOpen);
        Assert.Equal("plan", composer.Mode);
        Assert.True(composer.IsPlanMode);

        composer.Text = "你好";
        Assert.Equal("2 字", composer.LengthLabel);

        Assert.False(composer.IsGoalEditorOpen);
        composer.ToggleGoalEditorCommand.Execute(null);
        Assert.True(composer.IsGoalEditorOpen);
    }

    [Theory]
    [InlineData(0, "0%", "sky")]
    [InlineData(69_999, "35%", "sky")]
    [InlineData(140_000, "70%", "warning")]
    [InlineData(170_000, "85%", "danger")]
    public void ContextRingUsesTheZCodeBoxOccupancyBands(long used, string label, string level)
    {
        using var context = new ContextPanelViewModel(null, () => "s1");
        context.Apply(new SessionContextCompositionResult
        {
            SessionId = "s1",
            Composition = new ContextCompositionDto
            {
                SessionId = "s1",
                Phase = "request",
                ProviderContextTokens = used,
                EstimatedTokens = used,
                FreeTokens = 200_000 - used,
                Model = new ContextCompositionModelDto
                {
                    ProviderId = "deepseek",
                    ModelId = "v4.1",
                    ContextWindow = 200_000,
                },
                Categories =
                [
                    new ContextCompositionCategoryDto { Id = "messages", Tokens = used },
                ],
            },
        });

        Assert.Equal(label, context.UsagePercentLabel);
        Assert.Equal(level, context.RingLevel);
        Assert.Equal(level == "sky", context.IsRingSky);
        Assert.Equal(level == "warning", context.IsRingWarning);
        Assert.Equal(level == "danger", context.IsRingDanger);
        Assert.Contains("点击查看详情", context.ContextTooltip);
        Assert.DoesNotContain("draft-preview", context.ContextTooltip);
        Assert.Equal("实测", context.PhaseBadge);
    }

    [Fact]
    public void UsageToolRowsDoNotRepeatTheCategoryWhenItEqualsTheName()
    {
        Assert.Equal("Bash", UsageDetailViewModel.ToolDisplayName("Bash", "Bash"));
        Assert.Equal("Edit", UsageDetailViewModel.ToolDisplayName("Edit", "edit"));
        Assert.Equal("WebSearch（Search）",
            UsageDetailViewModel.ToolDisplayName("WebSearch", "Search"));
        Assert.Equal("Other", UsageDetailViewModel.ToolDisplayName("", ""));
    }

    [Fact]
    public async Task SettingsNeverExposeTheInternalSessionId()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var withSession = new SettingsViewModel(stack.Host, stack.AuthModels, () => "sess_mock_1");
        Assert.Equal("当前会话已连接", withSession.SessionLabel);
        Assert.DoesNotContain("sess_", withSession.SessionLabel);

        using var withoutSession = new SettingsViewModel(stack.Host, stack.AuthModels, () => null);
        Assert.Equal("未创建会话", withoutSession.SessionLabel);
    }

    [Fact]
    public void InlineApprovalMapsEveryPermissionOptionToAProductLabel()
    {
        var request = new PermissionRequest(
            "int_1", "req_1", PermissionKind.Permission, "s1", "Bash", "high",
            "允许执行 Bash 命令？",
            [
                new PermissionOption("allow_once", "允许一次", "allow_once"),
                new PermissionOption("allow_always", "始终允许", "allow_always"),
                new PermissionOption("deny", "拒绝", "deny"),
            ],
            null);

        var approval = PendingApprovalViewModel.From(request);
        Assert.Equal("int_1", approval.RequestId);
        Assert.Equal("Bash", approval.ToolLabel);
        Assert.Equal("高风险", approval.RiskLabel);
        Assert.Equal(["允许一次", "始终允许", "拒绝"], approval.Options.Select(option => option.Label));
        Assert.True(approval.Options[0].IsPrimary);
        Assert.True(approval.Options[2].IsDanger);
        Assert.True(approval.Options[1].IsNeutral == false);
    }

    [Fact]
    public async Task RichTranscriptRendersCardsThroughTheSessionViewModel()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            Rich = true,
        });
        using var session = new SessionViewModel(stack.Sessions);
        var info = await stack.Sessions.CreateAsync(projectId: null, workspacePath: null);
        await session.LoadAsync(info);

        await WaitAsync(() => session.Cards.Cards.Count > 0, TimeSpan.FromSeconds(50));
        Assert.Contains(session.Cards.Cards, card => card.IsThinking);
        Assert.Contains(session.Cards.Cards, card => card.IsTool || card.IsToolGroup);
        Assert.Contains(session.Cards.Cards, card => card.IsAssistant);
        Assert.Contains(session.Cards.Cards, card => card.IsUser);
        Assert.Contains(session.Cards.Cards, card => card.IsCompression);

        var metrics = await stack.Telemetry.GetTurnMetricsAsync(info.SessionId);
        session.Cards.ApplyTurnMetrics(metrics.Turns);
        Assert.Contains(session.Cards.Cards, card => card.IsAssistant && card.HasRateSummary);
    }

    [Fact]
    public void ConsecutiveThinkingAndShellToolsAggregateIntoOneCalmGroup()
    {
        var cards = new TranscriptCardsViewModel();

        // While streaming: thinking + running Bash fold into one live group card.
        cards.Sync(
        [
            Row("u1", TranscriptRole.User, "看看文件夹里面有什么"),
            new TranscriptMessage("r1", TranscriptRole.Assistant, "先看看当前目录结构", DateTimeOffset.UnixEpoch, null, false, "t1", "reasoning"),
            new TranscriptMessage("b1", TranscriptRole.Tool, """{"command":"ls -la","description":"列出当前目录文件"}""", DateTimeOffset.UnixEpoch, "Bash", true, "t1", "toolCall"),
        ], windowStart: 0, animateNewCards: true);

        Assert.Equal(2, cards.Cards.Count);
        var liveGroup = cards.Cards[1];
        Assert.True(liveGroup.IsToolGroup);
        Assert.True(liveGroup.IsStreaming);
        Assert.True(liveGroup.IsLiveInserted);
        Assert.Equal("r1#toolgroup", liveGroup.Key);
        Assert.Contains("正在运行命令", liveGroup.Summary);
        Assert.Contains("列出当前目录文件", liveGroup.Summary);
        Assert.DoesNotContain("{\"command\"", liveGroup.Summary);

        // Additional alternating thinking + Bash steps reuse the SAME group instance in place.
        cards.Sync(
        [
            Row("u1", TranscriptRole.User, "看看文件夹里面有什么"),
            new TranscriptMessage("r1", TranscriptRole.Assistant, "先看看当前目录结构", DateTimeOffset.UnixEpoch, null, false, "t1", "reasoning"),
            new TranscriptMessage("b1", TranscriptRole.Tool, """{"command":"ls -la","description":"列出当前目录文件"}""", DateTimeOffset.UnixEpoch, "Bash", false, "t1", "toolCall"),
            new TranscriptMessage("r2", TranscriptRole.Assistant, "检查配置文件", DateTimeOffset.UnixEpoch, null, false, "t1", "reasoning"),
            new TranscriptMessage("b2", TranscriptRole.Tool, """{"command":"ls -la data"}""", DateTimeOffset.UnixEpoch, "Bash", false, "t1", "toolCall"),
            new TranscriptMessage("b3", TranscriptRole.Tool, """{"command":"cat README.md"}""", DateTimeOffset.UnixEpoch, "Bash", false, "t1", "toolCall"),
            Row("a1", TranscriptRole.Assistant, "这个文件夹包含以下内容…", null, "t1"),
        ], windowStart: 0, animateNewCards: true);

        Assert.Equal(3, cards.Cards.Count);
        Assert.Same(liveGroup, cards.Cards[1]);
        Assert.False(liveGroup.IsStreaming);
        Assert.Equal("已思考并执行 3 次命令", liveGroup.Summary);
        Assert.Equal("5 步", liveGroup.Meta);
        Assert.Equal(5, liveGroup.GroupRows.Count);
        Assert.True(liveGroup.GroupRows[0].IsThinking);
        Assert.Equal("列出当前目录文件", liveGroup.GroupRows[1].Detail);
        Assert.Equal("ls -la data", liveGroup.GroupRows[3].Detail);
    }

    [Fact]
    public void ToolSummaryExtractsReadableJsonParametersForBashAndFileTools()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync(
        [
            Row("b1", TranscriptRole.Tool, """{"command":"git status -sb","description":"查看 Git 状态"}""", "Bash"),
            Row("u1", TranscriptRole.User, "sep1"),
            Row("b2", TranscriptRole.Tool, """{"command":"dotnet test --no-build""", "Bash"),
            Row("u2", TranscriptRole.User, "sep2"),
            Row("r1", TranscriptRole.Tool, """{"file_path":"d:/Code/project/src/App.axaml"}""", "Read"),
        ], windowStart: 0);

        Assert.Equal("查看 Git 状态", cards.Cards[0].Summary);
        Assert.Equal("dotnet test --no-build", cards.Cards[2].Summary);
        Assert.Equal("src/App.axaml", cards.Cards[4].Summary);
    }

    [Fact]
    public async Task SendAsyncShowsImmediateOptimisticUserRowAndLiveActivityAndRollsBackOnFailure()
    {
        var gate = new TaskCompletionSource<SessionSendReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = new DelayedSendSessionService(gate);
        using var vm = new SessionViewModel(sessions, autoFlush: false);
        vm.SessionId = "s_live";

        var sendTask = vm.SendAsync("看看文件夹里面有什么");

        // Before the RPC even resolves: user bubble is already visible and live indicator is active.
        Assert.True(vm.IsSendingRequest);
        Assert.True(vm.ShowLiveActivityIndicator);
        Assert.Equal("正在发送消息…", vm.LiveActivityText);
        var userCard = Assert.Single(vm.Cards.Cards);
        Assert.True(userCard.IsUser);
        Assert.Equal("看看文件夹里面有什么", userCard.Text);

        // Once accepted: transitions smoothly to "正在思考…".
        gate.SetResult(new SessionSendReceipt("turn_1", true, "row_u1"));
        var receipt = await sendTask;
        Assert.True(receipt.Accepted);
        Assert.False(vm.IsSendingRequest);
        Assert.True(vm.IsStreaming);
        Assert.True(vm.ShowLiveActivityIndicator);
        Assert.Equal("正在思考…", vm.LiveActivityText);

        // While a streaming assistant answer has text, bottom bar yields to the inline cursor.
        vm.ApplyRow(new TranscriptRow("s_live", 2, "row_a1", TranscriptRole.Assistant, "text",
            "目录里包含：", null, "streaming", DateTimeOffset.UnixEpoch, IsFinal: false, TurnId: "turn_1"));
        Assert.False(vm.ShowLiveActivityIndicator);

        // Finishing the turn clears all activity indicators.
        vm.FinishStreaming();
        Assert.False(vm.IsStreaming);
        Assert.False(vm.ShowLiveActivityIndicator);

        // A failed send rolls back its optimistic user bubble cleanly.
        var failGate = new TaskCompletionSource<SessionSendReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        sessions.NextSend = failGate;
        var failedTask = vm.SendAsync("这条会失败");
        Assert.Equal(3, vm.Cards.Cards.Count);
        failGate.SetException(new InvalidOperationException("offline"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => failedTask);
        Assert.Equal(2, vm.Cards.Cards.Count);
        Assert.False(vm.IsSendingRequest);
        Assert.False(vm.ShowLiveActivityIndicator);
    }

    private sealed class DelayedSendSessionService(TaskCompletionSource<SessionSendReceipt> initial) : ZCode.Services.ISessionService
    {
        public TaskCompletionSource<SessionSendReceipt> NextSend { get; set; } = initial;

        public event Action<TranscriptDelta>? DeltaReceived { add { } remove { } }
        public event Action<TranscriptRow>? RowReceived { add { } remove { } }
        public event Action<string, long>? RowsRemoved { add { } remove { } }
        public event Action<ZCode.Services.SessionStreamRecoveryInfo>? StreamRecoveryUpdated { add { } remove { } }
        public event Action<SessionSnapshot>? SnapshotReceived { add { } remove { } }
        public event Action<string, string>? TitleChanged { add { } remove { } }
        public event Action<SessionIndexChanged>? IndexChanged { add { } remove { } }
        public event Action<string>? ResyncRequired { add { } remove { } }
        public event Action<SessionFrameCursor>? FrameCursorReceived { add { } remove { } }

        public Task<SessionInfo> CreateAsync(string? projectId, string? workspacePath = null, string? title = null,
            string? mode = null, string? draftSessionId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SessionPage> LoadRowsAsync(string sessionId, int? beforeRowId = null, int? limit = null,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SessionSendReceipt> SendAsync(string sessionId, string text, CancellationToken ct = default) => NextSend.Task;
        public Task<SessionSendReceipt> SendAsync(string sessionId, string text,
            IReadOnlyList<AttachmentRefDto>? attachments, CancellationToken ct = default) => NextSend.Task;
        public Task InterruptAsync(string sessionId, string? reason = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetTitleAsync(string sessionId, string title, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetModeAsync(string sessionId, string mode, CancellationToken ct = default) => Task.CompletedTask;
        public Task SubscribeAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;
        public Task UnsubscribeAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<SessionFileChangesResult> GetFileChangesAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null,
            string? baseLogEpoch = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SessionRewindPreviewResult> PreviewRewindAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null,
            string? baseLogEpoch = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SessionRewindResult> RewindAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null,
            string? baseLogEpoch = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SessionForkResult> ForkAsync(string sessionId, SessionCheckpointTarget? target = null,
            long? baseRevision = null, string? baseLogEpoch = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SessionResyncResult> ResyncAsync(string sessionId, string? logEpoch = null,
            long? fromSeq = null, bool forceSnapshot = false, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static async Task WaitAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20);
        }

        throw new TimeoutException("condition not met in " + timeout);
    }
}
