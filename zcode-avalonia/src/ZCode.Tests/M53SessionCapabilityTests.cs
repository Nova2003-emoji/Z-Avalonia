using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using ZCode.Tests.Support;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// M5.3 session capabilities: attachment refs, checkpoints/rewind/fork, usage stats and the
/// same-epoch frame-gap heal. The Rust hostd owns file/agent safety; these tests lock the client
/// wire shapes and view-model behavior.
/// </summary>
public sealed class M53SessionCapabilityTests
{
    [Fact]
    public void Attachment_and_checkpoint_dtos_use_the_hostd_wire_names()
    {
        var upload = ZCodeJson.Serialize(new AttachmentUploadParams
        {
            SessionId = "s1",
            FilePath = "/tmp/a.png",
        });
        Assert.Contains("\"sessionId\":\"s1\"", upload, StringComparison.Ordinal);
        Assert.Contains("\"filePath\":\"/tmp/a.png\"", upload, StringComparison.Ordinal);

        var checkpoint = ZCodeJson.Serialize(new SessionCheckpointParams
        {
            SessionId = "s1",
            Target = new SessionCheckpointTarget { RowId = 7, EntityId = "turn_7" },
            BaseRevision = 12,
            BaseLogEpoch = "log-1",
        });
        Assert.Contains("\"rowId\":7", checkpoint, StringComparison.Ordinal);
        Assert.Contains("\"entityId\":\"turn_7\"", checkpoint, StringComparison.Ordinal);
        Assert.Contains("\"baseRevision\":12", checkpoint, StringComparison.Ordinal);
        Assert.Contains("\"baseLogEpoch\":\"log-1\"", checkpoint, StringComparison.Ordinal);

        var usage = ZCodeJson.Serialize(new UsageStatsParams { Range = "30d", TimeZone = "UTC" });
        Assert.Contains("\"range\":\"30d\"", usage, StringComparison.Ordinal);
        Assert.Contains("\"timeZone\":\"UTC\"", usage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Attachment_service_uploads_reads_and_stats_through_mock_host()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var upload = await stack.Attachments.UploadFileAsync("sess_1", "/tmp/ignored-by-mock.png");
        Assert.Equal("mock-att-1", upload.Ref);
        Assert.Equal("image/png", upload.Mime);
        Assert.Equal("mock-attachment.png", upload.ToRef().FileName);

        var read = await stack.Attachments.ReadAsync("sess_1", upload.Ref, limit: 16);
        Assert.Equal("AAEC", read.DataBase64);
        Assert.Equal(3, read.TotalBytes);

        var stat = await stack.Attachments.StatAsync("sess_1", upload.Ref);
        Assert.Equal("image/png", stat.MediaType);
        Assert.Equal(3, stat.TotalBytes);
    }

    [Fact]
    public async Task Usage_view_model_reads_real_mock_statistics()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var vm = new UsageViewModel(stack.Usage) { SelectedRange = "30d" };
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Contains("用量已更新", vm.StatusText, StringComparison.Ordinal);
        Assert.Contains("123.46K tokens", vm.TokensText, StringComparison.Ordinal);
        Assert.Contains("mock-model", vm.FavoriteModelText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Session_service_reads_changes_previews_rewinds_forks_and_resyncs()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        await stack.Sessions.SubscribeAsync("sess_1");

        var changes = await stack.Sessions.GetFileChangesAsync("sess_1");
        Assert.Equal(1, changes.Files);
        Assert.Equal("src/mock.rs", changes.Items[0].Path);

        var preview = await stack.Sessions.PreviewRewindAsync("sess_1");
        Assert.True(preview.CanApply);
        Assert.Single(preview.SafeFiles);

        var rewind = await stack.Sessions.RewindAsync("sess_1");
        Assert.True(rewind.Applied);

        var fork = await stack.Sessions.ForkAsync("sess_1");
        Assert.Equal("sess_mock_fork", fork.SessionId);

        var resync = await stack.Sessions.ResyncAsync("sess_1", "log-1", fromSeq: 9);
        Assert.Equal("resume", resync.Mode);
    }

    [Fact]
    public async Task Composer_keeps_attachment_refs_and_send_forwards_them()
    {
        var sessions = new FakeSessionService();
        var composer = new ComposerViewModel();
        var reference = new AttachmentRefDto
        {
            Ref = "att_1",
            FileName = "shot.png",
            Mime = "image/png",
            Bytes = 2048,
        };
        composer.AddAttachment(reference);
        Assert.True(composer.CanSend, "an attachment alone is sendable");
        composer.Text = "看这张图";

        var sent = new List<IReadOnlyList<AttachmentRefDto>?>();
        sessions.OnSend = (_, attachments) =>
        {
            sent.Add(attachments);
            return new SessionSendReceipt("turn_1", true, "msg_u");
        };
        var vm = new SessionViewModel(sessions, autoFlush: false);
        await vm.LoadAsync(new SessionInfo("sess_1", string.Empty, "/ws", "t", "model", "build"));

        Assert.True(composer.TryTake(out var text));
        await vm.SendAsync(text, composer.PendingAttachments.ToArray());

        Assert.Equal("看这张图", text);
        Assert.Single(sent);
        Assert.Equal("att_1", sent[0]![0].Ref);

        vm.ApplyRow(new TranscriptRow("sess_1", 1, "msg_u", TranscriptRole.User, "text", "看这张图",
            null, "complete", DateTimeOffset.UnixEpoch, true));
        Assert.Contains(vm.Messages, message => message.Text.Contains("📎 shot.png", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Same_epoch_fromSeq_gap_triggers_session_resync()
    {
        var sessions = new FakeSessionService();
        var vm = new SessionViewModel(sessions, autoFlush: false);
        await vm.LoadAsync(new SessionInfo("sess_1", string.Empty, "/ws", "t", "model", "build"));

        // Snapshot establishes epoch + cursor (next expected = 6).
        vm.ApplyFrameCursor(new SessionFrameCursor("sess_1", "log-1", 0, 5, IsSnapshot: true));
        // The caller dropped 6..8: the next frame starts at 9.
        vm.ApplyFrameCursor(new SessionFrameCursor("sess_1", "log-1", 9, 9, IsSnapshot: false));

        await WaitUntilAsync(() => sessions.ResyncCalls.Count > 0, TimeSpan.FromSeconds(3));
        var (sessionId, logEpoch, fromSeq) = sessions.ResyncCalls[0];
        Assert.Equal("sess_1", sessionId);
        Assert.Equal("log-1", logEpoch);
        Assert.Equal(9, fromSeq);

        // An epoch change is a reset, not a gap: no extra resync.
        var calls = sessions.ResyncCalls.Count;
        vm.ApplyFrameCursor(new SessionFrameCursor("sess_1", "log-2", 1, 2, IsSnapshot: false));
        await Task.Delay(50);
        Assert.Equal(calls, sessions.ResyncCalls.Count);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.True(condition(), "condition timed out");
    }

    /// <summary>Minimal session double: only the paths these view-model tests exercise do work.</summary>
    private sealed class FakeSessionService : ISessionService
    {
        public Func<string, IReadOnlyList<AttachmentRefDto>?, SessionSendReceipt>? OnSend { get; set; }

        public List<(string SessionId, string? LogEpoch, long? FromSeq)> ResyncCalls { get; } = [];

#pragma warning disable CS0067 // the view model never raises these through the double
        public event Action<TranscriptDelta>? DeltaReceived;
        public event Action<TranscriptRow>? RowReceived;
        public event Action<SessionSnapshot>? SnapshotReceived;
        public event Action<string, string>? TitleChanged;
        public event Action<string>? ResyncRequired;
        public event Action<SessionIndexChanged>? IndexChanged;
        public event Action<SessionFrameCursor>? FrameCursorReceived;
#pragma warning restore CS0067

        public Task<SessionInfo> CreateAsync(string? projectId, string? workspacePath = null,
            string? title = null, string? mode = null, string? draftSessionId = null,
            CancellationToken ct = default) =>
            Task.FromResult(new SessionInfo(draftSessionId ?? "sess_1", projectId ?? string.Empty,
                workspacePath ?? "/ws", title ?? "t", "model", mode ?? "build"));

        public Task<SessionPage> LoadRowsAsync(string sessionId, int? beforeRowId = null,
            int? limit = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionPage(sessionId, [], new RowsRange(0, 0), 0, false));

        public Task<SessionSendReceipt> SendAsync(string sessionId, string text,
            CancellationToken ct = default) => SendAsync(sessionId, text, null, ct);

        public Task<SessionSendReceipt> SendAsync(string sessionId, string text,
            IReadOnlyList<AttachmentRefDto>? attachments, CancellationToken ct = default) =>
            Task.FromResult(OnSend?.Invoke(text, attachments) ?? new SessionSendReceipt("turn_1", true, "msg_u"));

        public Task InterruptAsync(string sessionId, string? reason = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task SetTitleAsync(string sessionId, string title, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task SetModeAsync(string sessionId, string mode, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task SubscribeAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;

        public Task UnsubscribeAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<SessionFileChangesResult> GetFileChangesAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null,
            string? baseLogEpoch = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionFileChangesResult { SessionId = sessionId });

        public Task<SessionRewindPreviewResult> PreviewRewindAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null,
            string? baseLogEpoch = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionRewindPreviewResult { SessionId = sessionId, CanApply = true });

        public Task<SessionRewindResult> RewindAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null,
            string? baseLogEpoch = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionRewindResult { SessionId = sessionId, Applied = true, CanApply = true });

        public Task<SessionForkResult> ForkAsync(string sessionId,
            SessionCheckpointTarget? target = null, long? baseRevision = null,
            string? baseLogEpoch = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionForkResult { ParentSessionId = sessionId, SessionId = "sess_child" });

        public Task<SessionResyncResult> ResyncAsync(string sessionId, string? logEpoch = null,
            long? fromSeq = null, bool forceSnapshot = false, CancellationToken ct = default)
        {
            ResyncCalls.Add((sessionId, logEpoch, fromSeq));
            return Task.FromResult(new SessionResyncResult
            {
                SessionId = sessionId,
                Mode = "resume",
                LogEpoch = logEpoch,
            });
        }
    }
}
