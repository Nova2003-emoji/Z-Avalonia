using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Live stream-recovery status for one session: the agent is re-establishing the model stream
/// (<paramref name="Attempt"/> of <paramref name="MaxRetries"/>; 0 means "unbounded").
/// </summary>
public sealed record SessionStreamRecoveryInfo(string SessionId, int Attempt, int MaxRetries, string? Message);

/// <summary>
/// Session lifecycle + transcript streaming over Domain RPC v1.
/// <para>
/// Wire shapes follow <c>crates/zcode-rpc</c> (single source of truth):
/// <c>session.create</c>, <c>session.rowsRange</c> (tail page when <c>beforeRowId</c> is null),
/// <c>session.send</c>, <c>session.interrupt</c>, <c>session.set</c>, <c>session.subscribe</c>.
/// </para>
/// <para>
/// Events arrive on the RPC pump thread; callers marshal to the UI thread.
/// <c>evt.session.frame</c> carries either a snapshot (first open / resubscribe after an agent
/// recycle) or v4 delta operations; both are adapted here so the ViewModel never sees v4 ops.
/// </para>
/// </summary>
public interface ISessionService
{
    /// <summary>Full-text row append (<c>row.delta</c> → <c>part.delta</c>).</summary>
    event Action<TranscriptDelta>? DeltaReceived;

    /// <summary>Whole-row state from <c>row.appended</c> / <c>row.upserted</c>.</summary>
    event Action<TranscriptRow>? RowReceived;

    /// <summary>
    /// <c>row.removed</c>: every row with <c>rowId &gt;= fromRowId</c> was revoked (edit/retry
    /// truncation). Subscribers drop the matching resident rows.
    /// </summary>
    event Action<string, long>? RowsRemoved;

    /// <summary><c>evt.session.streamRecovery</c>: the agent is retrying the model stream.</summary>
    event Action<SessionStreamRecoveryInfo>? StreamRecoveryUpdated;

    /// <summary>Snapshot frame: replaces the transcript window (first open, resume, agent restart).</summary>
    event Action<SessionSnapshot>? SnapshotReceived;

    /// <summary>(sessionId, title) — from <c>evt.session.title</c> or the snapshot/index meta.</summary>
    event Action<string, string>? TitleChanged;

    /// <summary><c>evt.session.index</c>: sessions were created/removed/reordered.</summary>
    event Action<SessionIndexChanged>? IndexChanged;

    /// <summary>
    /// The agent's <c>logEpoch</c> changed for this topic (agent restarted/reaped): resident deltas
    /// are no longer valid, re-subscribe and reload the window.
    /// </summary>
    event Action<string>? ResyncRequired;

    /// <summary>
    /// Every frame's sequence cursor. <see cref="SessionViewModel"/> uses it to heal a same-epoch
    /// <c>fromSeq</c> gap with <c>session.resync</c> instead of only logging it.
    /// </summary>
    event Action<SessionFrameCursor>? FrameCursorReceived;

    Task<SessionInfo> CreateAsync(string? projectId, string? workspacePath = null, string? title = null,
        string? mode = null, string? draftSessionId = null, CancellationToken ct = default);

    /// <summary>Fetch the tail page (<paramref name="beforeRowId"/> null) or the page before a row.</summary>
    Task<SessionPage> LoadRowsAsync(string sessionId, int? beforeRowId = null, int? limit = null,
        CancellationToken ct = default);

    Task<SessionSendReceipt> SendAsync(string sessionId, string text, CancellationToken ct = default);

    /// <summary>Send with committed attachment refs (bytes were staged by <c>attachment.upload</c>).</summary>
    Task<SessionSendReceipt> SendAsync(string sessionId, string text,
        IReadOnlyList<AttachmentRefDto>? attachments, CancellationToken ct = default);

    Task InterruptAsync(string sessionId, string? reason = null, CancellationToken ct = default);

    /// <summary>Rename via <c>session.set</c> (supersedes <c>session.rename</c>).</summary>
    Task SetTitleAsync(string sessionId, string title, CancellationToken ct = default);

    /// <summary>Switch the submission mode (build/edit/plan/guarded) via <c>session.set</c>.</summary>
    Task SetModeAsync(string sessionId, string mode, CancellationToken ct = default);

    Task SubscribeAsync(string sessionId, CancellationToken ct = default);

    Task UnsubscribeAsync(string sessionId, CancellationToken ct = default);

    /// <summary><c>session.fileChanges</c>: files written by the target turn.</summary>
    Task<SessionFileChangesResult> GetFileChangesAsync(string sessionId,
        SessionCheckpointTarget? target = null, long? baseRevision = null,
        string? baseLogEpoch = null, CancellationToken ct = default);

    /// <summary><c>session.rewindPreview</c>: what a rewind would restore/delete and what blocks it.</summary>
    Task<SessionRewindPreviewResult> PreviewRewindAsync(string sessionId,
        SessionCheckpointTarget? target = null, long? baseRevision = null,
        string? baseLogEpoch = null, CancellationToken ct = default);

    /// <summary><c>session.rewind</c>: apply the previewed file checkpoint (chat history is kept).</summary>
    Task<SessionRewindResult> RewindAsync(string sessionId,
        SessionCheckpointTarget? target = null, long? baseRevision = null,
        string? baseLogEpoch = null, CancellationToken ct = default);

    /// <summary><c>session.fork</c>: branch a new session from a checkpoint or the newest assistant row.</summary>
    Task<SessionForkResult> ForkAsync(string sessionId, SessionCheckpointTarget? target = null,
        long? baseRevision = null, string? baseLogEpoch = null, CancellationToken ct = default);

    /// <summary><c>session.resync</c>: replay a missing sequence range (or force a snapshot).</summary>
    Task<SessionResyncResult> ResyncAsync(string sessionId, string? logEpoch = null,
        long? fromSeq = null, bool forceSnapshot = false, CancellationToken ct = default);
}

public sealed class RpcSessionService : ISessionService, IDisposable
{
    private readonly RpcClient _rpc;
    private readonly IRpcLogger _log;
    private readonly IDisposable _frameSubscription;
    private readonly IDisposable _titleSubscription;
    private readonly IDisposable _indexSubscription;
    private readonly IDisposable _recoverySubscription;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _logEpochs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _subscribed = new(StringComparer.Ordinal);
    private readonly Dictionary<(string SessionId, long RowId), string> _rowParts = new();
    private readonly Dictionary<string, string> _lastTurnHeaderState = new(StringComparer.Ordinal);

    public RpcSessionService(RpcClient rpc, IRpcLogger? logger = null)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _log = logger ?? NullRpcLogger.Instance;
        _frameSubscription = _rpc.OnSessionFrame(OnFrame);
        _titleSubscription = _rpc.On(DomainProtocol.Events.SessionTitle, OnTitle);
        _indexSubscription = _rpc.On(DomainProtocol.Events.SessionIndex, OnIndex);
        _recoverySubscription = _rpc.On(DomainProtocol.Events.SessionStreamRecovery, OnStreamRecovery);
    }

    public event Action<TranscriptDelta>? DeltaReceived;
    public event Action<TranscriptRow>? RowReceived;
    public event Action<string, long>? RowsRemoved;
    public event Action<SessionStreamRecoveryInfo>? StreamRecoveryUpdated;
    public event Action<SessionSnapshot>? SnapshotReceived;
    public event Action<string, string>? TitleChanged;
    public event Action<string>? ResyncRequired;
    public event Action<SessionIndexChanged>? IndexChanged;
    public event Action<SessionFrameCursor>? FrameCursorReceived;

    /// <summary>Snapshot of active session subscriptions and row-mapping caches (for diagnostics/perf).</summary>
    public (int SubscribedCount, int RowPartMapCount, int LogEpochCount) GetCacheStats()
    {
        lock (_gate)
        {
            return (_subscribed.Count, _rowParts.Count, _logEpochs.Count);
        }
    }

    public async Task<SessionInfo> CreateAsync(
        string? projectId,
        string? workspacePath = null,
        string? title = null,
        string? mode = null,
        string? draftSessionId = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new SessionCreateParams
        {
            ProjectId = projectId,
            WorkspacePath = workspacePath,
            Title = title,
            Mode = mode,
            DraftSessionId = draftSessionId,
        });

        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionCreate,
            parameters,
            ZCodeJson.Info<SessionCreateResult>(),
            ct: ct).ConfigureAwait(false);

        return new SessionInfo(
            result.SessionId,
            projectId ?? string.Empty,
            result.WorkspacePath,
            string.IsNullOrEmpty(result.Title) ? "新会话" : result.Title,
            result.Model,
            result.Mode);
    }

    public async Task<SessionPage> LoadRowsAsync(string sessionId, int? beforeRowId = null, int? limit = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);

        var parameters = ZCodeJson.SerializeToElement(new SessionRowsRangeParams
        {
            SessionId = sessionId,
            BeforeRowId = beforeRowId,
            Limit = limit ?? 200,
        });

        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionRowsRange,
            parameters,
            ZCodeJson.Info<SessionRowsRangeResult>(),
            ct: ct).ConfigureAwait(false);

        if (result.Items.Length != result.RowsRange.Count)
        {
            _log.Log(RpcLogLevel.Debug,
                $"session.rowsRange says {result.RowsRange.Count} rows but {result.Items.Length} items came back");
        }

        TrackEpoch(sessionId, result.AtLogEpoch);

        return new SessionPage(
            result.SessionId,
            result.Items.Select(DtoMapping.ToMessage).ToArray(),
            new RowsRange(result.RowsRange.Start, result.RowsRange.Count),
            result.TotalRows,
            result.HasMoreBefore);
    }

    public Task<SessionSendReceipt> SendAsync(string sessionId, string text, CancellationToken ct = default) =>
        SendAsync(sessionId, text, null, ct);

    public async Task<SessionSendReceipt> SendAsync(string sessionId, string text,
        IReadOnlyList<AttachmentRefDto>? attachments, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        if (string.IsNullOrEmpty(text) && (attachments is null || attachments.Count == 0))
        {
            throw new ArgumentException("text or an attachment is required", nameof(text));
        }

        var parameters = ZCodeJson.SerializeToElement(new SessionSendParams
        {
            SessionId = sessionId,
            Text = text,
            ClientId = "ui-1",
            Attachments = attachments is { Count: > 0 } ? attachments.ToArray() : [],
        });

        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionSend,
            parameters,
            ZCodeJson.Info<SessionSendResult>(),
            ct: ct).ConfigureAwait(false);

        return new SessionSendReceipt(result.TurnId ?? string.Empty, result.Accepted, result.UserPartId);
    }

    public async Task<SessionFileChangesResult> GetFileChangesAsync(string sessionId,
        SessionCheckpointTarget? target = null, long? baseRevision = null,
        string? baseLogEpoch = null, CancellationToken ct = default)
    {
        var parameters = CheckpointParams(sessionId, target, baseRevision, baseLogEpoch);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionFileChanges,
            parameters,
            ZCodeJson.Info<SessionFileChangesResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SessionRewindPreviewResult> PreviewRewindAsync(string sessionId,
        SessionCheckpointTarget? target = null, long? baseRevision = null,
        string? baseLogEpoch = null, CancellationToken ct = default)
    {
        var parameters = CheckpointParams(sessionId, target, baseRevision, baseLogEpoch);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionRewindPreview,
            parameters,
            ZCodeJson.Info<SessionRewindPreviewResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SessionRewindResult> RewindAsync(string sessionId,
        SessionCheckpointTarget? target = null, long? baseRevision = null,
        string? baseLogEpoch = null, CancellationToken ct = default)
    {
        var parameters = CheckpointParams(sessionId, target, baseRevision, baseLogEpoch);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionRewind,
            parameters,
            ZCodeJson.Info<SessionRewindResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SessionForkResult> ForkAsync(string sessionId,
        SessionCheckpointTarget? target = null, long? baseRevision = null,
        string? baseLogEpoch = null, CancellationToken ct = default)
    {
        var parameters = CheckpointParams(sessionId, target, baseRevision, baseLogEpoch);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionFork,
            parameters,
            ZCodeJson.Info<SessionForkResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SessionResyncResult> ResyncAsync(string sessionId, string? logEpoch = null,
        long? fromSeq = null, bool forceSnapshot = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);

        var parameters = ZCodeJson.SerializeToElement(new SessionResyncParams
        {
            SessionId = sessionId,
            LogEpoch = logEpoch,
            FromSeq = fromSeq,
            Seq = fromSeq is { } seq ? Math.Max(0, seq - 1) : null,
            ForceSnapshot = forceSnapshot,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionResync,
            parameters,
            ZCodeJson.Info<SessionResyncResult>(),
            ct: ct).ConfigureAwait(false);
    }

    private static System.Text.Json.JsonElement CheckpointParams(string sessionId,
        SessionCheckpointTarget? target, long? baseRevision, string? baseLogEpoch)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        return ZCodeJson.SerializeToElement(new SessionCheckpointParams
        {
            SessionId = sessionId,
            Target = target,
            BaseRevision = baseRevision,
            BaseLogEpoch = baseLogEpoch,
        });
    }

    public async Task InterruptAsync(string sessionId, string? reason = null, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new SessionInterruptParams
        {
            SessionId = sessionId,
            Reason = reason,
        });

        await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionInterrupt,
            parameters,
            ZCodeJson.Info<SessionInterruptResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task SetTitleAsync(string sessionId, string title, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(title);
        var parameters = ZCodeJson.SerializeToElement(new SessionSetParams { SessionId = sessionId, Title = title });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionSet,
            parameters,
            ZCodeJson.Info<SessionSetResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task SetModeAsync(string sessionId, string mode, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(mode);
        var parameters = ZCodeJson.SerializeToElement(new SessionSetParams { SessionId = sessionId, Mode = mode });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionSet,
            parameters,
            ZCodeJson.Info<SessionSetResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task SubscribeAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        var parameters = ZCodeJson.SerializeToElement(new SessionSubscribeParams
        {
            SessionId = sessionId,
            Topic = "conversation/" + sessionId,
            Visibility = "foreground",
        });

        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionSubscribe,
            parameters,
            ZCodeJson.Info<SessionSubscribeResult>(),
            ct: ct).ConfigureAwait(false);

        lock (_gate) _subscribed.Add(sessionId);
        TrackEpoch(sessionId, result.LogEpoch, forceResync: false);
        _log.Log(RpcLogLevel.Info,
            $"subscribed {sessionId}: mode={result.Mode} epoch={result.LogEpoch} seq={result.Seq}");
    }

    public async Task UnsubscribeAsync(string sessionId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _subscribed.Remove(sessionId);
            PruneRowPartsLocked(sessionId);
        }
        var parameters = ZCodeJson.SerializeToElement(new SessionSubscribeParams { SessionId = sessionId });
        try
        {
            await _rpc.RequestAsync(
                DomainProtocol.Methods.SessionUnsubscribe,
                parameters,
                ZCodeJson.Info<AckResult>(),
                ct: ct).ConfigureAwait(false);
        }
        catch (RpcException ex)
        {
            _log.Log(RpcLogLevel.Debug, $"session.unsubscribe {sessionId} failed: {ex.Message}");
        }
    }

    /// <summary>Record the agent's logEpoch and flag a resync when it changed mid-session.</summary>
    private void TrackEpoch(string sessionId, string? logEpoch, bool forceResync = true)
    {
        if (string.IsNullOrEmpty(logEpoch)) return;

        bool changed = false;
        lock (_gate)
        {
            if (_logEpochs.TryGetValue(sessionId, out var previous) &&
                !string.Equals(previous, logEpoch, StringComparison.Ordinal))
            {
                changed = true;
            }

            _logEpochs[sessionId] = logEpoch;
        }

        if (changed && forceResync)
        {
            _log.Log(RpcLogLevel.Info, $"logEpoch changed for {sessionId} → {logEpoch}; requesting resync");
            ResyncRequired?.Invoke(sessionId);
        }
    }

    // Typed hot path: in-process frames arrive decoded (no JSON per frame); non-typed transports
    // are decoded by RpcClient's typed dispatch before reaching us.
    private void OnFrame(SessionFrameParams frame)
    {
        if (frame is null) return;
        var sessionId = ExtractSessionId(frame.Topic);
        if (string.IsNullOrEmpty(sessionId)) return;

        if (string.Equals(frame.Payload.Kind, "snapshot", StringComparison.Ordinal))
        {
            ApplySnapshot(sessionId, frame.Payload.Snapshot);
            EmitFrameCursor(sessionId, frame, isSnapshot: true);
            return;
        }

        if (!string.Equals(frame.Payload.Kind, "deltas", StringComparison.Ordinal)) return;
        if (frame.Payload.Deltas is not { Length: > 0 } deltas) return;

        foreach (var delta in deltas)
        {
            try
            {
                ApplyDelta(sessionId, delta);
            }
            catch (Exception ex)
            {
                _log.Log(RpcLogLevel.Warning, $"delta {delta.Op} failed: {ex.Message}");
            }
        }

        EmitFrameCursor(sessionId, frame, isSnapshot: false);
    }

    /// <summary>
    /// Forward the agent's sequence cursor so the ViewModel can detect a same-epoch gap. The
    /// conversation epoch is only known from a snapshot; until one arrives the cursor is empty and
    /// the ViewModel holds off (there is nothing resident to repair yet).
    /// </summary>
    private void EmitFrameCursor(string sessionId, SessionFrameParams frame, bool isSnapshot)
    {
        string? logEpoch;
        lock (_gate)
        {
            _logEpochs.TryGetValue(sessionId, out logEpoch);
        }

        FrameCursorReceived?.Invoke(new SessionFrameCursor(
            sessionId,
            logEpoch ?? string.Empty,
            frame.FromSeq ?? 0,
            frame.ToSeq ?? 0,
            isSnapshot));
    }

    private void PruneRowPartsLocked(string sessionId)
    {
        List<(string SessionId, long RowId)>? stale = null;
        foreach (var key in _rowParts.Keys)
        {
            if (string.Equals(key.SessionId, sessionId, StringComparison.Ordinal))
            {
                stale ??= new List<(string SessionId, long RowId)>();
                stale.Add(key);
            }
        }
        if (stale is null) return;
        foreach (var key in stale) _rowParts.Remove(key);
    }

    private void PruneRowPartsAtOrAfterLocked(string sessionId, long fromRowId)
    {
        List<(string SessionId, long RowId)>? stale = null;
        foreach (var key in _rowParts.Keys)
        {
            if (key.RowId >= fromRowId && string.Equals(key.SessionId, sessionId, StringComparison.Ordinal))
            {
                stale ??= [];
                stale.Add(key);
            }
        }
        if (stale is null) return;
        foreach (var key in stale) _rowParts.Remove(key);
    }

    private void ApplySnapshot(string sessionId, SessionSnapshotDto? snapshot)
    {
        if (snapshot is null) return;

        TrackEpoch(sessionId, snapshot.LogEpoch);

        lock (_gate) PruneRowPartsLocked(sessionId);

        var items = new List<TranscriptMessage>(snapshot.Rows.Window.Length);
        foreach (var row in snapshot.Rows.Window)
        {
            var adapted = DtoMapping.ToRow(sessionId, row);
            if (adapted is null) continue;
            lock (_gate) _rowParts[(sessionId, row.RowId)] = adapted.PartId;
            items.Add(new TranscriptMessage(
                adapted.PartId,
                adapted.Role,
                adapted.Text,
                adapted.CreatedAt,
                adapted.ToolName,
                !adapted.IsFinal,
                adapted.TurnId,
                adapted.Kind));
        }

        var windowStart = snapshot.Rows.FirstRowId ?? (snapshot.Rows.Window.Length > 0 ? (int)snapshot.Rows.Window[0].RowId : 0);
        var totalRows = Math.Max(snapshot.Rows.TotalCount, windowStart + items.Count);
        var hasMoreBefore = snapshot.Rows.HasMore
            ?? (snapshot.Rows.TotalCount > snapshot.Rows.Window.Length && (snapshot.Rows.FirstRowId ?? 0) > 1);
        // session.create reports the provider-qualified form; keep the snapshot consistent.
        var provider = snapshot.Config.Provider;
        var model = string.IsNullOrEmpty(snapshot.Config.Model) ? null : snapshot.Config.Model;
        if (!string.IsNullOrEmpty(model) && !string.IsNullOrEmpty(provider))
        {
            model = $"{provider}/{model}";
        }

        SnapshotReceived?.Invoke(new SessionSnapshot(
            sessionId,
            snapshot.LogEpoch,
            items,
            windowStart,
            totalRows,
            string.IsNullOrEmpty(snapshot.Meta.Title) ? null : snapshot.Meta.Title,
            model,
            snapshot.Config.Mode,
            snapshot.Control.CanStop ?? string.Equals(snapshot.Control.StopState, "stoppable", StringComparison.Ordinal),
            hasMoreBefore));

        if (!string.IsNullOrEmpty(snapshot.Meta.Title))
        {
            TitleChanged?.Invoke(sessionId, snapshot.Meta.Title);
        }
    }

    private void ApplyDelta(string sessionId, SessionDeltaDto delta)
    {
        switch (delta.Op)
        {
            case "row.appended":
            case "row.upserted":
                if (delta.Row is not { } row) return;
                if (string.Equals(row.Kind, "turnHeader", StringComparison.Ordinal))
                {
                    var turnState = !string.IsNullOrWhiteSpace(row.State) ? row.State : row.Status;
                    if (!string.IsNullOrWhiteSpace(turnState))
                    {
                        lock (_gate) _lastTurnHeaderState[sessionId] = turnState;
                    }
                    return;
                }
                var adaptedRow = DtoMapping.ToRow(sessionId, row);
                if (adaptedRow is null)
                {
                    // turnHeader / timelineMarker / other non-renderable rows: keep the id map only
                    // when the row can later stream text.
                    return;
                }

                lock (_gate) _rowParts[(sessionId, row.RowId)] = adaptedRow.PartId;
                RowReceived?.Invoke(adaptedRow);
                return;

            case "row.delta":
                if (delta.RowId is not { } rowId || string.IsNullOrEmpty(delta.Append)) return;
                var deltaPath = delta.Path ?? "text";
                if (deltaPath is not ("text" or "summaryText" or "reasoning")) return;

                string? partId;
                lock (_gate) _rowParts.TryGetValue((sessionId, rowId), out partId);
                if (string.IsNullOrEmpty(partId)) partId = $"row-{rowId}";

                DeltaReceived?.Invoke(new TranscriptDelta(
                    sessionId,
                    partId,
                    TranscriptDeltaKind.PartDelta,
                    delta.Append,
                    null,
                    TranscriptRole.Assistant,
                    IsFinal: false));
                return;

            case "state.updated":
                var control = delta.Patch?.Control;
                var errorText = ExtractControlError(control?.LastError);
                if (!string.IsNullOrWhiteSpace(errorText))
                {
                    RowReceived?.Invoke(new TranscriptRow(
                        sessionId,
                        RowId: -1,
                        PartId: $"error-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                        Role: TranscriptRole.System,
                        Kind: "error",
                        Text: errorText,
                        ToolName: null,
                        Status: "error",
                        CreatedAt: DateTimeOffset.UtcNow,
                        IsFinal: true,
                        TurnId: null));
                }

                bool? running = null;
                if (control?.Phase is { Length: > 0 } phase)
                {
                    running = phase is "running" or "prewarming" or "streaming" or "starting";
                }
                else if (control is not null)
                {
                    if (control.CanStop == false ||
                        string.Equals(control.StopState, "idle", StringComparison.Ordinal) ||
                        control.SessionEnded == true)
                    {
                        running = false;
                    }
                    else if (control.CanStop == true ||
                             string.Equals(control.StopState, "stoppable", StringComparison.Ordinal))
                    {
                        running = true;
                    }
                }
                if (running is { } isRunning)
                {
                    string? turnOutcome = null;
                    if (isRunning)
                    {
                        lock (_gate) _lastTurnHeaderState.Remove(sessionId);
                    }
                    else
                    {
                        string? headerState;
                        lock (_gate)
                        {
                            _lastTurnHeaderState.TryGetValue(sessionId, out headerState);
                            _lastTurnHeaderState.Remove(sessionId);
                        }
                        turnOutcome = ResolveTurnOutcome(errorText, control?.Phase, headerState);
                    }

                    DeltaReceived?.Invoke(new TranscriptDelta(
                        sessionId,
                        string.Empty,
                        isRunning ? TranscriptDeltaKind.TurnStart : TranscriptDeltaKind.TurnEnd,
                        null,
                        null,
                        TranscriptRole.Assistant,
                        IsFinal: !isRunning,
                        TurnOutcome: turnOutcome));
                }

                var title = delta.Patch?.Meta?.Title;
                if (!string.IsNullOrEmpty(title)) TitleChanged?.Invoke(sessionId, title);
                return;

            case "row.removed":
                // Official `apply.ts` semantics: a single truncation cutoff, not a set of row ids.
                var fromRowId = delta.FromRowId ?? delta.RowId;
                if (fromRowId is { } cutoff && cutoff >= 0)
                {
                    lock (_gate) PruneRowPartsAtOrAfterLocked(sessionId, cutoff);
                    RowsRemoved?.Invoke(sessionId, cutoff);
                }
                return;

            default:
                _log.Log(RpcLogLevel.Trace, $"ignored v4 delta op '{delta.Op}'");
                return;
        }
    }

    private void OnTitle(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        var dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<SessionTitleParams>());
        if (dto is null || string.IsNullOrEmpty(dto.Title)) return;
        TitleChanged?.Invoke(dto.SessionId, dto.Title);
    }

    private void OnIndex(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        SessionIndexParams? dto;
        try
        {
            // `revision`/`upserted`/`removed` are flattened at the top level (hostd projects the
            // agent's sessions-index frame); `frame` is kept for diagnostics only.
            dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<SessionIndexParams>());
        }
        catch (JsonException ex)
        {
            _log.Log(RpcLogLevel.Warning, "malformed evt.session.index ignored: " + ex.Message);
            return;
        }

        if (dto is null) return;
        IndexChanged?.Invoke(DtoMapping.ToSessionIndex(dto));
    }

    private void OnStreamRecovery(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        SessionStreamRecoveryParams? dto;
        try
        {
            dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<SessionStreamRecoveryParams>());
        }
        catch (JsonException ex)
        {
            _log.Log(RpcLogLevel.Warning, "malformed evt.session.streamRecovery ignored: " + ex.Message);
            return;
        }

        if (dto is null || string.IsNullOrEmpty(dto.SessionId) || dto.Attempt <= 0) return;
        StreamRecoveryUpdated?.Invoke(new SessionStreamRecoveryInfo(
            dto.SessionId,
            dto.Attempt,
            Math.Max(dto.MaxRetries, dto.Attempt),
            dto.Message));
    }

    private static string? ResolveTurnOutcome(string? errorText, string? phase, string? headerState)
    {
        if (!string.IsNullOrWhiteSpace(errorText)) return "error";

        static string? Classify(string? state) => state?.Trim() switch
        {
            "completedError" or "failed" or "error" => "error",
            "stopped" or "cancelled" or "canceled" or "interrupted" or "aborted" => "cancelled",
            _ => null,
        };

        return Classify(phase) ?? Classify(headerState);
    }

    private static string? ExtractControlError(JsonElement? element)
    {
        if (element is not { } value) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object =>
                (value.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String ? msg.GetString() : null) ??
                (value.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String ? err.GetString() : null) ??
                (value.TryGetProperty("detail", out var det) && det.ValueKind == JsonValueKind.String ? det.GetString() : null) ??
                value.GetRawText(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => value.GetRawText(),
        };
    }

    private static string ExtractSessionId(string topic)
    {
        const string prefix = "conversation/";
        return topic.StartsWith(prefix, StringComparison.Ordinal) ? topic[prefix.Length..] : topic;
    }

    public void Dispose()
    {
        _frameSubscription.Dispose();
        _titleSubscription.Dispose();
        _indexSubscription.Dispose();
        _recoverySubscription.Dispose();
    }
}
