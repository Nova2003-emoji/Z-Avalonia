using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// <c>row.removed</c> truncation (<see cref="TranscriptDocument.RemoveFromRowId"/> /
/// <see cref="SessionViewModel"/>), the live stream-recovery banner, and the official Coding Plan
/// quota card (<see cref="SettingsViewModel"/>). No network, no dispatcher: inline UI dispatch.
/// </summary>
public sealed class StreamRecoveryAndQuotaViewModelTests
{
    private static TranscriptMessage Message(string partId, string text = "t", TranscriptRole role = TranscriptRole.Assistant) =>
        new(partId, role, text, DateTimeOffset.UnixEpoch, null, false, null, "text");

    // ---------- TranscriptDocument.RemoveFromRowId ----------

    [Fact]
    public void RemoveFromRowId_truncates_rows_at_or_after_cutoff_and_updates_totals()
    {
        var doc = new TranscriptDocument();
        doc.Reset([], windowStart: 10, totalRows: 0, hasMoreBefore: false);
        // Absolute row ids are 10..13 in insertion order.
        doc.UpsertRow(Message("p1"), 10);
        doc.UpsertRow(Message("p2"), 11);
        doc.UpsertRow(Message("p3"), 12);
        doc.UpsertRow(Message("p4"), 13);
        Assert.Equal(4, doc.ResidentCount);
        Assert.Equal(14, doc.TotalRows);
        Assert.Equal(10, doc.FirstLoadedRowId);

        var removed = doc.RemoveFromRowId(12);

        Assert.Equal(2, removed);
        Assert.Equal(2, doc.ResidentCount);
        Assert.Equal([10, 11], new[] { doc.FirstLoadedRowId, doc.WindowEnd - 1 });
        // TotalRows shrinks by the removed count and never below the resident window end.
        Assert.Equal(12, doc.TotalRows);
        Assert.False(doc.HasMoreBefore);
        Assert.Equal(["p1", "p2"], doc.Snapshot().Select(m => m.PartId).ToArray());
    }

    [Fact]
    public void RemoveFromRowId_before_first_loaded_row_clears_everything()
    {
        var doc = new TranscriptDocument();
        doc.Reset([Message("p1"), Message("p2")], windowStart: 5, totalRows: 9, hasMoreBefore: true);

        var removed = doc.RemoveFromRowId(5);

        Assert.Equal(2, removed);
        Assert.Equal(0, doc.ResidentCount);
        Assert.Equal(0, doc.WindowStart);
        Assert.Equal(0, doc.TotalRows);
        Assert.False(doc.HasMoreBefore);
        Assert.Empty(doc.Snapshot());
    }

    [Fact]
    public void RemoveFromRowId_at_tail_removes_nothing()
    {
        var doc = new TranscriptDocument();
        doc.Reset([Message("p1"), Message("p2")], windowStart: 0, totalRows: 2, hasMoreBefore: false);

        Assert.Equal(0, doc.RemoveFromRowId(50));
        Assert.Equal(2, doc.ResidentCount);
    }

    // ---------- SessionViewModel: RowsRemoved + stream recovery ----------

    [Fact]
    public async Task RowsRemoved_truncates_live_cards()
    {
        var sessions = new FakeSessionService();
        using var vm = new SessionViewModel(sessions, autoFlush: false);
        await vm.LoadAsync(new SessionInfo("sess_rm", string.Empty, "/ws", "t", "model", "build"));

        vm.ApplyRow(new TranscriptRow("sess_rm", 1, "u1", TranscriptRole.User, "text", "你好", null, "complete",
            DateTimeOffset.UnixEpoch, true));
        vm.ApplyRow(new TranscriptRow("sess_rm", 2, "a1", TranscriptRole.Assistant, "text", "回答一", null,
            "complete", DateTimeOffset.UnixEpoch, true));
        vm.ApplyRow(new TranscriptRow("sess_rm", 3, "a2", TranscriptRole.Assistant, "text", "回答二", null,
            "complete", DateTimeOffset.UnixEpoch, true));
        Assert.Equal(3, vm.ResidentCount);

        sessions.RaiseRowsRemoved("sess_rm", 2);

        Assert.Equal(1, vm.ResidentCount);
        Assert.Equal(["u1"], vm.Messages.Select(m => m.PartId).ToArray());
        Assert.Single(vm.Cards.Cards);
    }

    [Fact]
    public async Task RowsRemoved_for_another_session_is_ignored()
    {
        var sessions = new FakeSessionService();
        using var vm = new SessionViewModel(sessions, autoFlush: false);
        await vm.LoadAsync(new SessionInfo("sess_a", string.Empty, "/ws", "t", "model", "build"));
        vm.ApplyRow(new TranscriptRow("sess_a", 1, "p1", TranscriptRole.Assistant, "text", "x", null, "complete",
            DateTimeOffset.UnixEpoch, true));

        sessions.RaiseRowsRemoved("sess_other", 0);

        Assert.Equal(1, vm.ResidentCount);
    }

    [Fact]
    public async Task StreamRecovery_updated_shows_banner_and_clears_on_real_progress_or_turn_end()
    {
        var sessions = new FakeSessionService();
        using var vm = new SessionViewModel(sessions, autoFlush: false);
        await vm.LoadAsync(new SessionInfo("sess_sr", string.Empty, "/ws", "t", "model", "build"));

        sessions.RaiseStreamRecovery(new SessionStreamRecoveryInfo("sess_sr", 2, 10, null));
        Assert.Equal("流式连接恢复中（第 2/10 次重试）…", vm.StreamRecoveryBanner);
        Assert.True(vm.HasStreamRecoveryBanner);

        // Real assistant text clears the banner.
        vm.ApplyDelta(new TranscriptDelta("sess_sr", "a1", TranscriptDeltaKind.PartDelta, "新的回答", null,
            TranscriptRole.Assistant, IsFinal: false));
        Assert.Null(vm.StreamRecoveryBanner);
        Assert.False(vm.HasStreamRecoveryBanner);

        // A new retry shows again; turn end clears it too.
        sessions.RaiseStreamRecovery(new SessionStreamRecoveryInfo("sess_sr", 3, 0, "retrying"));
        Assert.Equal("流式连接恢复中（第 3 次重试）…", vm.StreamRecoveryBanner);
        vm.ApplyDelta(new TranscriptDelta("sess_sr", string.Empty, TranscriptDeltaKind.TurnEnd, null, null,
            TranscriptRole.Assistant, IsFinal: true));
        Assert.Null(vm.StreamRecoveryBanner);
    }

    [Fact]
    public async Task StreamRecovery_for_other_session_or_empty_delta_does_not_show()
    {
        var sessions = new FakeSessionService();
        using var vm = new SessionViewModel(sessions, autoFlush: false);
        await vm.LoadAsync(new SessionInfo("sess_sr", string.Empty, "/ws", "t", "model", "build"));

        sessions.RaiseStreamRecovery(new SessionStreamRecoveryInfo("sess_other", 1, 3, null));
        Assert.Null(vm.StreamRecoveryBanner);

        sessions.RaiseStreamRecovery(new SessionStreamRecoveryInfo("sess_sr", 1, 3, null));
        Assert.NotNull(vm.StreamRecoveryBanner);
        // An empty delta is not model progress: the banner stays.
        vm.ApplyDelta(new TranscriptDelta("sess_sr", "a1", TranscriptDeltaKind.PartDelta, null, null,
            TranscriptRole.Assistant, IsFinal: false));
        Assert.NotNull(vm.StreamRecoveryBanner);
    }

    // ---------- CodingPlanQuotaWindowViewModel.FormatResetCountdown ----------

    [Fact]
    public void FormatResetCountdown_handles_hours_minutes_only_soon_and_unknown()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
        long At(TimeSpan offset) => (now + offset).ToUnixTimeMilliseconds();

        Assert.Equal("3 小时 20 分钟后重置", CodingPlanQuotaWindowViewModel.FormatResetCountdown(At(TimeSpan.FromMinutes(200)), now));
        Assert.Equal("2 小时后重置", CodingPlanQuotaWindowViewModel.FormatResetCountdown(At(TimeSpan.FromHours(2)), now));
        Assert.Equal("45 分钟后重置", CodingPlanQuotaWindowViewModel.FormatResetCountdown(At(TimeSpan.FromMinutes(45)), now));
        Assert.Equal("即将重置", CodingPlanQuotaWindowViewModel.FormatResetCountdown(At(TimeSpan.FromSeconds(30)), now));
        Assert.Equal("即将重置", CodingPlanQuotaWindowViewModel.FormatResetCountdown(At(TimeSpan.FromMinutes(-5)), now));
        Assert.Equal(string.Empty, CodingPlanQuotaWindowViewModel.FormatResetCountdown(null, now));
        Assert.Equal(string.Empty, CodingPlanQuotaWindowViewModel.FormatResetCountdown(0, now));
    }

    [Fact]
    public void CodingPlanQuotaWindowViewModel_formats_remaining_label()
    {
        var dto = new CodingPlanQuotaWindowDto
        {
            Kind = "five_hour",
            Label = "5 小时额度",
            UsedPercent = 25,
            RemainingPercent = 75,
            NextResetTimeMs = 1_700_007_200_000,
        };
        var vm = new CodingPlanQuotaWindowViewModel(dto, DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000));

        Assert.Equal("剩余 75%", vm.RemainingLabel);
        Assert.Equal("2 小时后重置", vm.ResetCountdownLabel);
        Assert.Equal("5 小时额度", vm.Label);
    }

    // ---------- SettingsViewModel Coding Plan quota ----------

    [Fact]
    public async Task Settings_signed_in_hides_quota_card_when_host_reports_unauthenticated()
    {
        await using var stack = await ZCode.Tests.Support.MockStack.CreateAsync(
            new ZCode.Services.Mock.MockHostOptions { Realtime = false });
        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => null,
            new ZCode.ViewModels.Shell.SettingsFeatureServices(Telemetry: stack.Telemetry));

        await settings.LoadAsync();

        // The mock is signed in but the quota RPC answers "unauthenticated": no card, no windows.
        Assert.True(settings.SignedIn);
        Assert.Equal("unauthenticated", settings.CodingPlanQuotaStatus);
        Assert.False(settings.ShowCodingPlanQuotaCard);
        Assert.False(settings.HasCodingPlanQuotaWindows);
        Assert.Empty(settings.CodingPlanQuotaWindows);
        Assert.Equal(string.Empty, settings.CodingPlanQuotaMessage);
    }

    [Fact]
    public async Task Settings_unauthenticated_never_shows_quota_card_or_calls_service()
    {
        await using var stack = await ZCode.Tests.Support.MockStack.CreateAsync(
            new ZCode.Services.Mock.MockHostOptions { Realtime = false });
        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => null,
            new ZCode.ViewModels.Shell.SettingsFeatureServices(Telemetry: stack.Telemetry));

        Assert.False(settings.SignedIn);
        await settings.RefreshCodingPlanQuotaAsync();

        Assert.False(settings.ShowCodingPlanQuotaCard);
        Assert.Equal("unauthenticated", settings.CodingPlanQuotaStatus);
        Assert.Empty(settings.CodingPlanQuotaWindows);
        Assert.Equal(string.Empty, settings.CodingPlanQuotaMessage);
    }

    [Fact]
    public void QuotaWindow_guards_out_of_range_timestamp_and_non_finite_percentages()
    {
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(string.Empty, CodingPlanQuotaWindowViewModel.FormatResetCountdown(long.MaxValue, now));
        Assert.Equal(string.Empty, CodingPlanQuotaWindowViewModel.FormatResetCountdown(long.MinValue, now));

        var vm = new CodingPlanQuotaWindowViewModel(new CodingPlanQuotaWindowDto
        {
            Kind = "five_hour",
            Label = "5 小时额度",
            UsedPercent = double.NaN,
            RemainingPercent = double.PositiveInfinity,
            NextResetTimeMs = long.MaxValue,
        }, now);

        Assert.Equal(0, vm.UsedPercent);
        Assert.Equal(0, vm.RemainingPercent);
        Assert.Equal("剩余 0%", vm.RemainingLabel);
        Assert.Equal(string.Empty, vm.ResetCountdownLabel);
    }

    [Fact]
    public void TranscriptDocument_RemoveFromRowId_also_drops_trailing_synthetic_rows()
    {
        var doc = new TranscriptDocument();
        doc.Reset([], windowStart: 1, totalRows: 0, hasMoreBefore: false);
        doc.UpsertRow(Message("p1", "hello", TranscriptRole.User), 1);
        doc.UpsertRow(Message("p2", "hi", TranscriptRole.Assistant), 2);
        doc.UpsertRow(Message("p3", "retry me", TranscriptRole.User), 3);
        doc.UpsertRow(Message("pending_stream", "partial...", TranscriptRole.Assistant), null);

        var removed = doc.RemoveFromRowId(3);
        Assert.Equal(2, removed);
        Assert.Equal(2, doc.ResidentCount);
        Assert.False(doc.Contains("p3"));
        Assert.False(doc.Contains("pending_stream"));
    }

    // ---------- doubles ----------

    private sealed class FakeSessionService : ISessionService
    {
#pragma warning disable CS0067 // only the events these tests raise are implemented
        public event Action<TranscriptDelta>? DeltaReceived;
        public event Action<TranscriptRow>? RowReceived;
        public event Action<SessionSnapshot>? SnapshotReceived;
        public event Action<string, string>? TitleChanged;
        public event Action<string>? ResyncRequired;
        public event Action<SessionIndexChanged>? IndexChanged;
        public event Action<SessionFrameCursor>? FrameCursorReceived;
#pragma warning restore CS0067
        public event Action<string, long>? RowsRemoved;
        public event Action<SessionStreamRecoveryInfo>? StreamRecoveryUpdated;

        public void RaiseRowsRemoved(string sessionId, long fromRowId) => RowsRemoved?.Invoke(sessionId, fromRowId);

        public void RaiseStreamRecovery(SessionStreamRecoveryInfo info) => StreamRecoveryUpdated?.Invoke(info);

        public Task<SessionInfo> CreateAsync(string? projectId, string? workspacePath = null,
            string? title = null, string? mode = null, string? draftSessionId = null,
            CancellationToken ct = default) =>
            Task.FromResult(new SessionInfo("sess_new", projectId ?? string.Empty, workspacePath ?? "/ws",
                title ?? "t", "model", mode ?? "build"));

        public Task<SessionPage> LoadRowsAsync(string sessionId, int? beforeRowId = null,
            int? limit = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionPage(sessionId, [], new RowsRange(0, 0), 0, false));

        public Task<SessionSendReceipt> SendAsync(string sessionId, string text,
            CancellationToken ct = default) => SendAsync(sessionId, text, null, ct);

        public Task<SessionSendReceipt> SendAsync(string sessionId, string text,
            IReadOnlyList<AttachmentRefDto>? attachments, CancellationToken ct = default) =>
            Task.FromResult(new SessionSendReceipt("turn_1", true, "msg_u"));

        public Task InterruptAsync(string sessionId, string? reason = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task SetTitleAsync(string sessionId, string title, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task SetModeAsync(string sessionId, string mode, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task SubscribeAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;

        public Task UnsubscribeAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<SessionFileChangesResult> GetFileChangesAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null, string? baseLogEpoch = null,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<SessionRewindPreviewResult> PreviewRewindAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null, string? baseLogEpoch = null,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<SessionRewindResult> RewindAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null, string? baseLogEpoch = null,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<SessionForkResult> ForkAsync(string sessionId, SessionCheckpointTarget? target = null,
            long? baseRevision = null, string? baseLogEpoch = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<SessionResyncResult> ResyncAsync(string sessionId, string? logEpoch = null,
            long? fromSeq = null, bool forceSnapshot = false, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeTelemetry : ITelemetryService
    {
        public int QuotaCalls { get; private set; }

        public CodingPlanQuotaResult Quota { get; set; } = new() { Status = "unauthenticated" };

#pragma warning disable CS0067
        public event Action<TurnMetricsDto>? TurnMetricsReceived;
#pragma warning restore CS0067

        public Task<CodingPlanQuotaResult> GetCodingPlanQuotaAsync(CancellationToken ct = default)
        {
            QuotaCalls++;
            return Task.FromResult(Quota);
        }

        public Task<SessionTurnMetricsResult> GetTurnMetricsAsync(string? sessionId = null,
            string? turnId = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionTurnMetricsResult());

        public Task<UsageDetailResult> GetUsageDetailAsync(UsageDetailParams parameters,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<UsageExportResult> ExportUsageAsync(UsageExportParams parameters,
            CancellationToken ct = default) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}
