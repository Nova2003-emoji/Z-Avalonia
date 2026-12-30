using CommunityToolkit.Mvvm.ComponentModel;
using ZCode.Domain.Localization;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.ViewModels.Shell;

namespace ZCode.ViewModels.Session;

public enum TranscriptUpdateKind
{
    /// <summary>Whole document replaced (session switch, initial load, page-up refresh).</summary>
    Reset,

    /// <summary>Tail append: one merged delta batch (or a formatted local user message).</summary>
    Append,
}

public enum TurnEndReason
{
    /// <summary>The turn completed normally without cancellation or turn-level error.</summary>
    Completed,

    /// <summary>The turn was manually stopped, interrupted, or cancelled.</summary>
    Cancelled,

    /// <summary>The turn ended with an error, crash, or connection loss.</summary>
    Error,
}

/// <summary>What the view should do with the transcript renderer.</summary>
public sealed record TranscriptUpdate(
    TranscriptUpdateKind Kind,
    string? PartId,
    string? Text,
    string? Markdown,
    RowsRange Range,
    int TotalRows,
    bool HasMoreBefore,
    bool NewDocument);

/// <summary>
/// Session transcript with a bounded resident window.
/// <para>
/// Window rules (architecture §6.3 "历史页分页加载"):
/// initial load = last <see cref="PageSize"/> rows; scrolling up fetches <c>rowsRange</c> pages on demand;
/// at most <see cref="MaxResidentRows"/> rows stay resident, so a 1000-row session never holds 1000
/// Markdown entries (the Phase 1 memory spike showed the per-session cost is the whole point).
/// </para>
/// </summary>
public sealed partial class SessionViewModel : ObservableObject, IDisposable
{
    public const int DefaultPageSize = 200;
    public const int DefaultMaxResidentRows = 300;
    public const int DefaultCoalesceMs = 33;

    private readonly ISessionService _sessions;
    private readonly IUiDispatcher _dispatcher;
    private readonly TranscriptDocument _document;
    private readonly StreamingCoalescer _coalescer = new();
    private readonly bool _autoFlush;
    private readonly int _coalesceMs;
    private readonly Action<string, long> _onRowsRemoved;
    private readonly Action<SessionStreamRecoveryInfo> _onStreamRecovery;
    private readonly List<PendingUserRow> _pendingUserRows = [];
    private readonly Dictionary<string, string> _attachmentNotes = new(StringComparer.Ordinal);

    private string _frameLogEpoch = string.Empty;
    private long _nextFrameSeq = -1;
    private int _resyncing;

    private sealed record PendingUserRow(string PartId, string? TurnId, string Text);

    private readonly Lock _flushTimerGate = new();
    private readonly TimeProvider _timeProvider;
    private readonly ITimer? _flushTimer;
    private volatile bool _flushTimerDisposed;
    private readonly Lock _activityTimerGate = new();
    private ITimer? _activityTimer;
    private long _activityStartedTicks;
    private int _flushScheduled;
    private int _disposed;
    private bool _turnActive;
    private bool _turnEnded;
    private string? _activeTurnId;
    private bool _currentTurnHadError;
    private bool _currentTurnWasCancelled;
    private long _lastFlushTicks;
    private int _perfFlushCount;
    private int _perfPeakFlushBatch;
    private int _perfPeakFlushChars;
    private readonly List<double> _perfFlushDurationsMs = [];
    private bool _collectPerfSamples;

    [ObservableProperty]
    public partial string? SessionId { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    /// <summary>Human-facing session title; hides empty or <c>sess_…</c> placeholder IDs.</summary>
    public string DisplayTitle =>
        TaskItemViewModel.IsPlaceholderTitle(Title, SessionId) ? AppStrings.Pick("新会话", "New session") : Title;

    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(DisplayTitle));


    [ObservableProperty]
    public partial string WorkspacePath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Model { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Mode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsStreaming { get; set; }

    /// <summary>True while an outgoing send RPC (or pre-send reasoning sync) is in flight.</summary>
    [ObservableProperty]
    public partial bool IsSendingRequest { get; set; }

    [ObservableProperty]
    public partial bool ShowLiveActivityIndicator { get; set; }

    [ObservableProperty]
    public partial string LiveActivityText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LiveActivityDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LiveActivityElapsed { get; set; } = string.Empty;

    public bool HasLiveActivityDetail => !string.IsNullOrWhiteSpace(LiveActivityDetail);

    public bool HasLiveActivityElapsed => !string.IsNullOrWhiteSpace(LiveActivityElapsed);

    partial void OnIsStreamingChanged(bool value)
    {
        if (value) EnsureActivityTimerStarted();
        else if (!IsSendingRequest) StopActivityTimer();
        RefreshLiveActivity();
    }

    partial void OnIsSendingRequestChanged(bool value)
    {
        if (value) EnsureActivityTimerStarted();
        else if (!IsStreaming) StopActivityTimer();
        RefreshLiveActivity();
    }

    partial void OnLiveActivityDetailChanged(string value) =>
        OnPropertyChanged(nameof(HasLiveActivityDetail));

    partial void OnLiveActivityElapsedChanged(string value) =>
        OnPropertyChanged(nameof(HasLiveActivityElapsed));

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingOlder { get; set; }

    [ObservableProperty]
    public partial int DroppedLiveDeltas { get; set; }

    /// <summary>
    /// Live stream-recovery status ("流式连接恢复中（第 2/10 次重试）…"). Shown while the agent retries
    /// the model stream and cleared as soon as real model progress (text/tool row/turn end) arrives.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStreamRecoveryBanner))]
    public partial string? StreamRecoveryBanner { get; set; }

    public bool HasStreamRecoveryBanner => !string.IsNullOrEmpty(StreamRecoveryBanner);

    /// <summary>M7.2 card timeline rendered by the shell's virtualized transcript view.</summary>
    public TranscriptCardsViewModel Cards { get; } = new();

    public SessionViewModel(
        ISessionService sessions,
        IUiDispatcher? dispatcher = null,
        int pageSize = DefaultPageSize,
        int maxResidentRows = DefaultMaxResidentRows,
        bool autoFlush = true,
        int coalesceMs = DefaultCoalesceMs,
        TimeProvider? timeProvider = null)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _document = new TranscriptDocument(maxResidentRows);
        PageSize = Math.Clamp(pageSize, 1, maxResidentRows);
        _autoFlush = autoFlush;
        _coalesceMs = Math.Clamp(coalesceMs, 8, 250);

        // Streaming events arrive on the RPC pump thread: marshal every document mutation to the
        // UI dispatcher so the resident window is only ever touched from one thread.
        _onRowsRemoved = OnRowsRemoved;
        _onStreamRecovery = OnStreamRecoveryUpdated;
        _sessions.RowsRemoved += _onRowsRemoved;
        _sessions.StreamRecoveryUpdated += _onStreamRecovery;

        if (_autoFlush)
        {
            // One timer for the view model's whole life: streaming arms/disarms it 30x/s and a
            // per-flush `new Timer(...)` + closure + Dispose was pure GC pressure.
            _flushTimer = _timeProvider.CreateTimer(
                static state => ((SessionViewModel)state!).OnFlushTimer(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
        }
    }

    public int PageSize { get; }

    public int MaxResidentRows => _document.MaxResidentRows;

    public int ResidentCount => _document.ResidentCount;

    /// <summary>Reset lightweight per-flush latency counters (perf benchmark harness only).</summary>
    public void ResetPerfCounters(bool collectSamples = false)
    {
        _perfFlushCount = 0;
        _perfPeakFlushBatch = 0;
        _perfPeakFlushChars = 0;
        _perfFlushDurationsMs.Clear();
        _collectPerfSamples = collectSamples;
    }

    public (int FlushCount, int PeakBatchParts, int PeakBatchChars, IReadOnlyList<double> FlushDurationsMs) GetPerfSnapshot()
        => (_perfFlushCount, _perfPeakFlushBatch, _perfPeakFlushChars, _perfFlushDurationsMs.ToArray());

    public int WindowStart => _document.WindowStart;

    public int WindowEnd => _document.WindowEnd;

    public int TotalRows => _document.TotalRows;

    public bool HasMoreBefore => _document.HasMoreBefore;

    public string WindowLabel => $"rows {WindowStart}–{WindowEnd} / {TotalRows}";

    /// <summary>Snapshot of resident rows (tests/diagnostics; the view renders Markdown).</summary>
    public IReadOnlyList<TranscriptMessage> Messages => _document.Snapshot();

    /// <summary>
    /// Formats the resident transcript into a clean, portable Markdown document for one-click export.
    /// </summary>
    public string BuildMarkdownExport() =>
        BuildMarkdownExport(DisplayTitle, Model, _document.Snapshot(), DateTimeOffset.Now);

    /// <summary>Safe default filename (without directory) for Markdown session export.</summary>
    public string SuggestExportFileName() => SuggestExportFileName(DisplayTitle);

    public static string SuggestExportFileName(string? title)
    {
        var raw = string.IsNullOrWhiteSpace(title) ? "zcode-session" : title.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder(raw.Length + 4);
        foreach (var ch in raw)
        {
            if (Array.IndexOf(invalid, ch) >= 0
                || char.IsControl(ch)
                || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
                sb.Append('_');
            else
                sb.Append(ch);
        }
        var stem = sb.ToString().Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(stem)) stem = "zcode-session";
        if (stem.Length > 80) stem = stem[..80].TrimEnd(' ', '.');
        return stem + ".md";
    }

    public static string BuildMarkdownExport(
        string? title,
        string? model,
        IReadOnlyList<TranscriptMessage> messages,
        DateTimeOffset exportedAt)
    {
        var nonEmpty = messages.Where(m => !string.IsNullOrWhiteSpace(m.Text)).ToList();
        var sb = new System.Text.StringBuilder();
        var heading = string.IsNullOrWhiteSpace(title) ? "ZCode 会话导出" : title.Trim();
        sb.Append("# ").AppendLine(heading);
        sb.AppendLine();
        sb.Append("- **导出时间**：").AppendLine(exportedAt.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(model))
            sb.Append("- **模型**：`").Append(model.Trim()).AppendLine("`");
        sb.Append("- **消息数**：").Append(nonEmpty.Count).AppendLine();
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();

        foreach (var msg in nonEmpty)
        {
            var text = msg.Text.Trim();

            var roleHeader = msg.Role switch
            {
                TranscriptRole.User => "用户",
                TranscriptRole.Assistant => "助手",
                TranscriptRole.Tool => string.IsNullOrWhiteSpace(msg.ToolName) ? "工具" : $"工具：{msg.ToolName}",
                TranscriptRole.System => "系统",
                _ => "消息",
            };

            sb.Append("## ").Append(roleHeader);
            if (msg.CreatedAt != default)
            {
                sb.Append(" · ").Append(msg.CreatedAt.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            }
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine(text);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public bool HasSession => !string.IsNullOrEmpty(SessionId);

    partial void OnSessionIdChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSession));
        OnPropertyChanged(nameof(DisplayTitle));
        RefreshLiveActivity();
    }

    /// <summary>Show immediate sending feedback before any pre-send async work (e.g. reasoning sync).</summary>
    public void BeginSendingFeedback(string sessionId)
    {
        if (!string.Equals(SessionId, sessionId, StringComparison.Ordinal)) return;
        IsSendingRequest = true;
    }

    /// <summary>Clear sending feedback if a pre-send step failed before <see cref="SendAsync"/> ran.</summary>
    public void EndSendingFeedback(string sessionId)
    {
        if (!string.Equals(SessionId, sessionId, StringComparison.Ordinal)) return;
        IsSendingRequest = false;
    }

    public event Action<TranscriptUpdate>? TranscriptUpdated;

    public event Action<string>? TitleChanged;

    /// <summary>Diagnostic/status text for a gap heal or checkpoint action.</summary>
    public event Action<string>? RecoveryStatus;

    /// <summary>Raised once when an active turn ends, distinguishing normal completion from cancel/error.</summary>
    public event Action<string, TurnEndReason>? TurnEnded;

    /// <summary>Raised when <see cref="Clear"/> explicitly clears a loaded session.</summary>
    public event Action<string>? SessionCleared;

    /// <summary>The turn id of the currently streaming turn, if known.</summary>
    public string? ActiveTurnId => _activeTurnId;

    /// <summary>True while a same-epoch frame gap is being healed through <c>session.resync</c>.</summary>
    public bool IsResyncing => Volatile.Read(ref _resyncing) != 0;

    /// <summary>Switch to a session and load its tail page.</summary>
    public async Task LoadAsync(SessionInfo info, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(info);

        SessionId = info.SessionId;
        Title = info.Title;
        WorkspacePath = info.WorkspacePath;
        Model = info.Model;
        Mode = info.Mode;
        IsSendingRequest = false;
        IsStreaming = false;
        StopActivityTimer();
        _turnActive = false;
        _turnEnded = false;
        _activeTurnId = null;
        _currentTurnHadError = false;
        _currentTurnWasCancelled = false;
        _lastFlushTicks = 0;
        StreamRecoveryBanner = null;
        _coalescer.Clear();
        _pendingUserRows.Clear();
        _attachmentNotes.Clear();
        _frameLogEpoch = string.Empty;
        _nextFrameSeq = -1;
        await LoadInitialAsync(ct);
    }

    public async Task LoadInitialAsync(CancellationToken ct = default)
    {
        if (SessionId is not { Length: > 0 } sessionId) return;

        IsLoading = true;
        try
        {
            var page = await _sessions.LoadRowsAsync(sessionId, beforeRowId: null, limit: PageSize, ct);
            if (!string.Equals(SessionId, sessionId, StringComparison.Ordinal)) return;

            _document.Reset(page.Items, page.RowsRange.Start, page.TotalRows, page.HasMoreBefore);
            RaiseWindowChanged(newDocument: true);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Fetch the page before the window and slide it (resident cap enforced).</summary>
    public async Task<bool> LoadOlderAsync(CancellationToken ct = default)
    {
        if (SessionId is not { Length: > 0 } sessionId || !HasMoreBefore || IsLoadingOlder) return false;

        int end = WindowStart;
        if (end <= 0) return false;

        IsLoadingOlder = true;
        try
        {
            // `beforeRowId` is the absolute rowId of the first resident row: the agent serves the
            // page immediately before it, so paging needs no client-side arithmetic on row ids.
            var page = await _sessions.LoadRowsAsync(sessionId, beforeRowId: end, limit: PageSize, ct);
            if (!string.Equals(SessionId, sessionId, StringComparison.Ordinal)) return false;

            if (!_document.PrependOlder(page.Items, page.RowsRange.Start, page.HasMoreBefore)) return false;

            RaiseWindowChanged(newDocument: false);
            return true;
        }
        finally
        {
            IsLoadingOlder = false;
        }
    }

    /// <summary>Send a message, append the local user row optimistically, and start streaming.</summary>
    public Task<SessionSendReceipt> SendAsync(string text, CancellationToken ct = default) =>
        SendAsync(text, null, ct);

    /// <summary>
    /// Send with committed attachment refs. The optimistic row carries a compact attachment note
    /// so the message line identifies what was uploaded before the agent's row arrives; the note is
    /// re-applied when the server row replaces the optimistic text.
    /// </summary>
    public async Task<SessionSendReceipt> SendAsync(string text,
        IReadOnlyList<AttachmentRefDto>? attachments, CancellationToken ct = default)
    {
        if (SessionId is not { Length: > 0 } sessionId) throw new InvalidOperationException("No active session.");
        var hasAttachments = attachments is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(text) && !hasAttachments)
        {
            throw new ArgumentException("text or an attachment is required", nameof(text));
        }

        var note = AttachmentNote(attachments);
        var display = string.IsNullOrWhiteSpace(text) ? note.Trim() : text + note;
        var optimisticPartId = $"pending-user-{Guid.NewGuid():N}";
        var pendingEntry = new PendingUserRow(optimisticPartId, null, text);

        // Append the user bubble and show live sending feedback immediately on the same frame
        // so pressing Enter never feels unresponsive while the RPC round-trips.
        if (note.Length > 0) _attachmentNotes[optimisticPartId] = note;
        _document.AppendUser(optimisticPartId, display);
        _pendingUserRows.Add(pendingEntry);
        IsSendingRequest = true;
        RaiseWindowChanged(
            newDocument: false,
            forceAppend: TranscriptDocument.FormatMessage(TranscriptRole.User, display),
            animateNewCards: true);

        SessionSendReceipt receipt;
        try
        {
            receipt = await _sessions.SendAsync(sessionId, text, attachments, ct);
        }
        catch
        {
            RollbackOptimisticSend(sessionId, optimisticPartId, pendingEntry);
            throw;
        }

        if (!string.Equals(SessionId, sessionId, StringComparison.Ordinal))
        {
            return receipt;
        }

        if (!receipt.Accepted)
        {
            RollbackOptimisticSend(sessionId, optimisticPartId, pendingEntry);
            return receipt;
        }

        // Prefer the agent's user-row id so the optimistic row dedupes against the transcript
        // page; fall back to the turn id until the row lands.
        var serverPartId = string.IsNullOrEmpty(receipt.UserPartId) ? receipt.TurnId : receipt.UserPartId;
        if (!string.IsNullOrEmpty(serverPartId) &&
            !string.Equals(serverPartId, optimisticPartId, StringComparison.Ordinal))
        {
            if (note.Length > 0)
            {
                _attachmentNotes.Remove(optimisticPartId);
                _attachmentNotes[serverPartId] = note;
            }
            _document.RekeyPart(optimisticPartId, serverPartId);
            var idx = _pendingUserRows.IndexOf(pendingEntry);
            if (idx >= 0)
            {
                _pendingUserRows[idx] = new PendingUserRow(serverPartId, receipt.TurnId, text);
            }
        }
        else if (!string.IsNullOrEmpty(receipt.TurnId))
        {
            var idx = _pendingUserRows.IndexOf(pendingEntry);
            if (idx >= 0)
            {
                _pendingUserRows[idx] = new PendingUserRow(optimisticPartId, receipt.TurnId, text);
            }
        }

        _turnActive = true;
        _turnEnded = false;
        _activeTurnId = string.IsNullOrEmpty(receipt.TurnId) ? null : receipt.TurnId;
        _currentTurnHadError = false;
        _currentTurnWasCancelled = false;
        _lastFlushTicks = 0;
        IsSendingRequest = false;
        IsStreaming = true;
        SyncCards(animateNewCards: false);

        return receipt;
    }

    private void RollbackOptimisticSend(string sessionId, string optimisticPartId, PendingUserRow pendingEntry)
    {
        if (!string.Equals(SessionId, sessionId, StringComparison.Ordinal)) return;
        _pendingUserRows.Remove(pendingEntry);
        _attachmentNotes.Remove(optimisticPartId);
        var removed = _document.RemovePart(optimisticPartId);
        IsSendingRequest = false;
        if (removed)
        {
            RaiseWindowChanged(newDocument: false, animateNewCards: false);
        }
        else
        {
            RefreshLiveActivity();
        }
    }

    private static string AttachmentNote(IReadOnlyList<AttachmentRefDto>? attachments)
    {
        if (attachments is not { Count: > 0 }) return string.Empty;
        var lines = attachments.Select(attachment =>
            $"\n\n📎 {attachment.FileName} ({FormatBytes(attachment.Bytes)}, {attachment.Mime})");
        return string.Concat(lines);
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KiB",
        _ => $"{bytes / (1024.0 * 1024.0):0.##} MiB",
    };

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (SessionId is not { Length: > 0 } sessionId) return;
        _currentTurnWasCancelled = true;
        await _sessions.InterruptAsync(sessionId, "user-stop", ct);
        FinishStreaming(TurnEndReason.Cancelled);
    }

    public async Task RenameAsync(string title, CancellationToken ct = default)
    {
        if (SessionId is not { Length: > 0 } sessionId) return;
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        await _sessions.SetTitleAsync(sessionId, title, ct);
        Title = title;
        TitleChanged?.Invoke(title);
    }

    /// <summary>Files written by the newest turn (hostd derives the target when none is given).</summary>
    public Task<SessionFileChangesResult> GetFileChangesAsync(SessionCheckpointTarget? target = null,
        CancellationToken ct = default) =>
        SessionId is { Length: > 0 } sessionId
            ? _sessions.GetFileChangesAsync(sessionId, target, ct: ct)
            : throw new InvalidOperationException("No active session.");

    public Task<SessionRewindPreviewResult> PreviewRewindAsync(SessionCheckpointTarget? target = null,
        CancellationToken ct = default) =>
        SessionId is { Length: > 0 } sessionId
            ? _sessions.PreviewRewindAsync(sessionId, target, ct: ct)
            : throw new InvalidOperationException("No active session.");

    public async Task<SessionRewindResult> RewindAsync(SessionCheckpointTarget? target = null,
        CancellationToken ct = default)
    {
        if (SessionId is not { Length: > 0 } sessionId) throw new InvalidOperationException("No active session.");
        var result = await _sessions.RewindAsync(sessionId, target, ct: ct);
        // File rewind keeps chat history, but the transcript's file summaries are now stale.
        if (result.Applied) RecoveryStatus?.Invoke("已恢复文件到选定的 checkpoint");
        return result;
    }

    public async Task<SessionForkResult> ForkAsync(SessionCheckpointTarget? target = null,
        CancellationToken ct = default)
    {
        if (SessionId is not { Length: > 0 } sessionId) throw new InvalidOperationException("No active session.");
        var result = await _sessions.ForkAsync(sessionId, target, ct: ct);
        RecoveryStatus?.Invoke($"已从当前会话分叉：{result.SessionId}");
        return result;
    }

    /// <summary>
    /// Detect a sequence gap inside one agent log epoch. A gap means the hostd/agent push loop
    /// dropped frames (backpressure or a reaped pipe); <c>session.resync</c> asks the agent to
    /// replay the range, and a `snapshot` ack falls back to a full window reload.
    /// </summary>
    public void ApplyFrameCursor(SessionFrameCursor cursor)
    {
        if (cursor is null) return;
        if (!string.IsNullOrEmpty(SessionId) &&
            !string.Equals(cursor.SessionId, SessionId, StringComparison.Ordinal))
        {
            return;
        }
        if (string.IsNullOrEmpty(cursor.LogEpoch)) return;

        if (!string.Equals(_frameLogEpoch, cursor.LogEpoch, StringComparison.Ordinal))
        {
            _frameLogEpoch = cursor.LogEpoch;
            _nextFrameSeq = cursor.ToSeq + 1;
            return;
        }

        if (cursor.IsSnapshot)
        {
            _nextFrameSeq = Math.Max(_nextFrameSeq, cursor.ToSeq + 1);
            return;
        }

        // Capture the gap start BEFORE advancing the cursor: the resync must ask for the first
        // missing seq, not `cursor.FromSeq` (which is the first frame that *did* arrive).
        var expected = _nextFrameSeq;
        _nextFrameSeq = Math.Max(_nextFrameSeq, cursor.ToSeq + 1);
        if (expected < 0 || cursor.FromSeq <= expected) return;

        _ = HealGapAsync(cursor, expected);
    }

    private async Task HealGapAsync(SessionFrameCursor cursor, long expected)
    {
        if (Interlocked.CompareExchange(ref _resyncing, 1, 0) != 0) return;
        try
        {
            RecoveryStatus?.Invoke(
                $"检测到丢帧（期望 {expected}，收到 {cursor.FromSeq}），正在请求补帧…");
            var result = await _sessions.ResyncAsync(
                cursor.SessionId, cursor.LogEpoch, expected);
            if (string.Equals(result.Mode, "snapshot", StringComparison.Ordinal))
            {
                await LoadInitialAsync();
            }
            RecoveryStatus?.Invoke(
                string.Equals(result.Mode, "snapshot", StringComparison.Ordinal)
                    ? "补帧完成：已切回快照"
                    : "补帧完成：缺失帧已回放");
        }
        catch (Exception ex)
        {
            // Never break the live stream because recovery failed: the next frame tries again.
            RecoveryStatus?.Invoke("补帧失败：" + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _resyncing, 0);
        }
    }

    /// <summary>Called on the UI thread by the shell when <c>evt.session.frame</c> deltas arrive.</summary>
    public void ApplyDelta(TranscriptDelta delta)
    {
        if (delta is null) return;
        if (!string.IsNullOrEmpty(delta.SessionId) && !string.IsNullOrEmpty(SessionId) &&
            !string.Equals(delta.SessionId, SessionId, StringComparison.Ordinal))
        {
            return;
        }

        switch (delta.Kind)
        {
            case TranscriptDeltaKind.PartStart:
                FlushPending();
                _turnActive = true;
                _turnEnded = false;
                _document.StartPart(delta.PartId, delta.Role, delta.Text, delta.CreatedAt ?? DateTimeOffset.UtcNow);
                IsStreaming = true;
                RaiseWindowChanged(newDocument: false, forceAppend: "\n\n");
                break;

            case TranscriptDeltaKind.PartDelta:
                if (!string.IsNullOrEmpty(delta.Delta))
                {
                    // Real model progress: the recovery banner is obsolete.
                    ClearStreamRecovery();
                    _coalescer.Append(delta.PartId, delta.Delta);
                    _turnActive = true;
                    _turnEnded = false;
                    IsStreaming = true;
                    var now = Environment.TickCount64;
                    if (_autoFlush && (_lastFlushTicks == 0 || now - _lastFlushTicks >= _coalesceMs))
                    {
                        FlushPending();
                    }
                    else
                    {
                        ScheduleFlush();
                    }
                }

                break;

            case TranscriptDeltaKind.PartEnd:
                FlushPending();
                _document.EndPart(delta.PartId);
                break;

            case TranscriptDeltaKind.TurnStart:
                if (!_turnActive)
                {
                    _currentTurnHadError = false;
                    _currentTurnWasCancelled = false;
                }
                _turnActive = true;
                _turnEnded = false;
                _lastFlushTicks = 0;
                IsStreaming = true;
                break;

            case TranscriptDeltaKind.TurnEnd:
                ClearStreamRecovery();
                var endReason = delta.TurnOutcome switch
                {
                    "cancelled" or "interrupted" or "stopped" => TurnEndReason.Cancelled,
                    "error" or "failed" => TurnEndReason.Error,
                    _ => TurnEndReason.Completed,
                };
                FinishStreaming(endReason);
                break;
        }
    }

    /// <summary>
    /// <c>row.removed</c> (edit/retry truncation): drop every resident row at or after the cutoff and
    /// rebuild the projections. A cutoff at/before the first resident row clears the window and
    /// reloads the tail page so the UI never shows stale rows.
    /// </summary>
    private void OnRowsRemoved(string sessionId, long fromRowId)
    {
        var dispatcher = _dispatcher;
        dispatcher.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (string.IsNullOrEmpty(SessionId) ||
                !string.Equals(sessionId, SessionId, StringComparison.Ordinal))
            {
                return;
            }

            var cutoff = (int)Math.Clamp(fromRowId, 0, int.MaxValue);
            var removed = _document.RemoveFromRowId(cutoff);
            if (removed <= 0) return;

            _coalescer.Clear();
            DisarmFlushTimer();
            _pendingUserRows.RemoveAll(pending => !_document.Contains(pending.PartId));

            IsStreaming = false;
            _turnActive = false;
            _turnEnded = true;
            ClearStreamRecovery();
            RaiseWindowChanged(newDocument: _document.ResidentCount == 0 && _document.TotalRows == 0);
            OnPropertyChanged(nameof(ResidentMessages));
        });
    }

    /// <summary>Snapshot of the resident window after a truncation (same as <see cref="Messages"/>).</summary>
    public IReadOnlyList<TranscriptMessage> ResidentMessages => _document.Snapshot();

    /// <summary>Live stream-recovery: show a banner while the agent retries the model stream.</summary>
    private void OnStreamRecoveryUpdated(SessionStreamRecoveryInfo info)
    {
        if (info is null) return;
        _dispatcher.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (string.IsNullOrEmpty(SessionId) ||
                !string.Equals(info.SessionId, SessionId, StringComparison.Ordinal))
            {
                return;
            }

            StreamRecoveryBanner = info.MaxRetries > 0
                ? $"流式连接恢复中（第 {info.Attempt}/{info.MaxRetries} 次重试）…"
                : $"流式连接恢复中（第 {info.Attempt} 次重试）…";
        });
    }

    private void ClearStreamRecovery()
    {
        if (StreamRecoveryBanner is not null) StreamRecoveryBanner = null;
    }

    /// <summary>
    /// Replace the transcript window from a v4 snapshot. This is the first-open history path and
    /// the recovery path after the agent was reaped and re-subscribed.
    /// </summary>
    public void ApplySnapshot(SessionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!string.IsNullOrEmpty(SessionId) && !string.Equals(snapshot.SessionId, SessionId, StringComparison.Ordinal))
        {
            return;
        }

        SessionId = snapshot.SessionId;
        _coalescer.Clear();
        _pendingUserRows.Clear();
        _attachmentNotes.Clear();
        _frameLogEpoch = snapshot.LogEpoch;
        _nextFrameSeq = -1;
        _document.Reset(snapshot.Items, snapshot.WindowStart, snapshot.TotalRows, snapshot.HasMoreBefore);

        if (!string.IsNullOrEmpty(snapshot.Title)) Title = snapshot.Title;
        if (!string.IsNullOrEmpty(snapshot.Model)) Model = snapshot.Model;
        if (!string.IsNullOrEmpty(snapshot.Mode)) Mode = snapshot.Mode;
        _turnActive = snapshot.CanStop;
        _turnEnded = !snapshot.CanStop;
        _activeTurnId = null;
        _currentTurnHadError = false;
        _currentTurnWasCancelled = false;
        _lastFlushTicks = 0;
        IsStreaming = snapshot.CanStop;
        ClearStreamRecovery();

        RaiseWindowChanged(newDocument: true);
    }

    /// <summary>
    /// Apply one whole row from <c>row.appended</c>/<c>row.upserted</c>. New rows append to the
    /// renderer; updates replace the model text and refresh the document in place.
    /// </summary>
    public void ApplyRow(TranscriptRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!string.IsNullOrEmpty(SessionId) && !string.Equals(row.SessionId, SessionId, StringComparison.Ordinal))
        {
            return;
        }

        // A real tool/assistant row means the model stream is alive again.
        ClearStreamRecovery();

        if (string.Equals(row.Kind, "error", StringComparison.OrdinalIgnoreCase))
        {
            _currentTurnHadError = true;
        }

        MergeOptimisticUserRow(row);
        var existed = _document.Contains(row.PartId);
        var displayText = row.Text;
        if (row.Role == TranscriptRole.User && _attachmentNotes.TryGetValue(row.PartId, out var note))
        {
            displayText += note;
        }
        // Barrier: never let stale buffered deltas append onto a finalized row (tail duplication).
        if (row.IsFinal)
        {
            _coalescer.Remove(row.PartId);
        }
        else
        {
            FlushPending();
        }

        var rowStreaming = !row.IsFinal && !_turnEnded;
        var message = new TranscriptMessage(
            row.PartId,
            row.Role,
            displayText,
            row.CreatedAt,
            row.ToolName,
            rowStreaming,
            row.TurnId,
            row.Kind);

        int? rowId = row.RowId > 0 ? (int)Math.Min(row.RowId, int.MaxValue) : null;
        if (!_document.UpsertRow(message, rowId)) return;

        if (rowStreaming)
        {
            IsStreaming = true;
        }
        else if (!_turnActive)
        {
            IsStreaming = false;
        }

        if (!existed)
        {
            RaiseWindowChanged(
                newDocument: false,
                forceAppend: TranscriptDocument.FormatMessage(row.Role, row.Text, row.ToolName),
                animateNewCards: true);
        }
        else
        {
            RaiseWindowChanged(newDocument: false, animateNewCards: true);
        }
    }

    /// <summary>
    /// The optimistic user row is keyed by the send receipt id; the server row may carry a
    /// different entity id. Match by part id, turn id, then text, and rename instead of appending.
    /// </summary>
    private void MergeOptimisticUserRow(TranscriptRow row)
    {
        if (row.Role != TranscriptRole.User || _pendingUserRows.Count == 0) return;

        var index = _pendingUserRows.FindIndex(pending =>
            (!string.IsNullOrEmpty(pending.PartId) &&
             string.Equals(pending.PartId, row.PartId, StringComparison.Ordinal)) ||
            (!string.IsNullOrEmpty(pending.TurnId) &&
             !string.IsNullOrEmpty(row.TurnId) &&
             string.Equals(pending.TurnId, row.TurnId, StringComparison.Ordinal)) ||
            string.Equals(pending.Text, row.Text, StringComparison.Ordinal));
        if (index < 0) return;

        var pending = _pendingUserRows[index];
        _pendingUserRows.RemoveAt(index);

        if (!string.Equals(pending.PartId, row.PartId, StringComparison.Ordinal))
        {
            _document.RekeyPart(pending.PartId, row.PartId);
        }
    }

    /// <summary>
    /// Authoritatively end the active turn: flush buffered deltas, clear streaming flags on both
    /// the session and all resident cards, and re-sync cards so "生成中" can never stay stuck.
    /// </summary>
    public void FinishStreaming(TurnEndReason reason = TurnEndReason.Completed)
    {
        var wasActive = _turnActive || IsStreaming;
        var sessionId = SessionId;
        var effectiveReason = reason;
        if (effectiveReason == TurnEndReason.Completed)
        {
            if (_currentTurnWasCancelled) effectiveReason = TurnEndReason.Cancelled;
            else if (_currentTurnHadError) effectiveReason = TurnEndReason.Error;
        }

        FlushPending();
        _turnActive = false;
        _turnEnded = true;
        _activeTurnId = null;
        _currentTurnHadError = false;
        _currentTurnWasCancelled = false;
        _lastFlushTicks = 0;
        IsSendingRequest = false;
        IsStreaming = false;
        StopActivityTimer();
        if (_document.EndAllStreaming()) SyncCards();
        RefreshLiveActivity();

        if (wasActive && !string.IsNullOrEmpty(sessionId))
        {
            TurnEnded?.Invoke(sessionId, effectiveReason);
        }
    }

    /// <summary>Merge buffered deltas into the document and notify the renderer once.</summary>
    public void FlushPending()
    {
        // A flush posted just before Dispose ran must never touch the transcript afterwards.
        if (Volatile.Read(ref _disposed) != 0) return;

        DisarmFlushTimer();

        var drained = _coalescer.Drain();
        if (drained.Count == 0) return;

        var startTs = _collectPerfSamples ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
        int batchChars = 0;
        var appended = false;
        foreach (var (partId, text) in drained)
        {
            if (text.Length == 0) continue;
            batchChars += text.Length;
            if (!_document.AppendText(partId, text))
            {
                _document.StartPart(partId, TranscriptRole.Assistant, text, DateTimeOffset.UtcNow);
            }

            appended = true;
            TranscriptUpdated?.Invoke(new TranscriptUpdate(
                TranscriptUpdateKind.Append,
                partId,
                text,
                null,
                new RowsRange(WindowStart, ResidentCount),
                TotalRows,
                HasMoreBefore,
                NewDocument: false));
        }

        if (appended)
        {
            _lastFlushTicks = Environment.TickCount64;
            RaiseWindowCounters(animateNewCards: true);
            _perfFlushCount++;
            if (drained.Count > _perfPeakFlushBatch) _perfPeakFlushBatch = drained.Count;
            if (batchChars > _perfPeakFlushChars) _perfPeakFlushChars = batchChars;
            if (_collectPerfSamples)
            {
                var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - startTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _perfFlushDurationsMs.Add(elapsedMs);
            }
        }
    }

    private void ScheduleFlush()
    {
        if (!_autoFlush || _flushTimer is null || _flushTimerDisposed) return;
        if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) != 0) return;

        ArmFlushTimer();
    }

    private void ArmFlushTimer()
    {
        try
        {
            // Zero allocations per streamed batch: re-arm the shared timer instead of creating one.
            _flushTimer?.Change(TimeSpan.FromMilliseconds(_coalesceMs), Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            _flushScheduled = 0;
        }
    }

    private void OnFlushTimer()
    {
        try
        {
            _dispatcher.Post(FlushPending);
        }
        catch (ObjectDisposedException)
        {
            // ViewModel disposed while a flush was in flight.
        }
    }

    /// <summary>Cancel a scheduled flush without disposing the shared timer.</summary>
    private void DisarmFlushTimer()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        if (_flushTimerDisposed) return;
        try
        {
            _flushTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposed concurrently with the disarm.
        }
    }

    private void DisposeFlushTimer()
    {
        ITimer? timer;
        lock (_flushTimerGate)
        {
            _flushTimerDisposed = true;
            timer = _flushTimer;
        }
        timer?.Dispose();
    }

    private void RaiseWindowChanged(bool newDocument, string? forceAppend = null, bool animateNewCards = false)
    {
        if (forceAppend is not null)
        {
            TranscriptUpdated?.Invoke(new TranscriptUpdate(
                TranscriptUpdateKind.Append,
                null,
                forceAppend,
                null,
                new RowsRange(WindowStart, ResidentCount),
                TotalRows,
                HasMoreBefore,
                newDocument));
        }
        else
        {
            TranscriptUpdated?.Invoke(new TranscriptUpdate(
                TranscriptUpdateKind.Reset,
                null,
                null,
                _document.ToMarkdown(),
                new RowsRange(WindowStart, ResidentCount),
                TotalRows,
                HasMoreBefore,
                newDocument));
        }

        RaiseWindowCounters(animateNewCards);
    }

    private void RaiseWindowCounters(bool animateNewCards = false)
    {
        OnPropertyChanged(nameof(ResidentCount));
        OnPropertyChanged(nameof(WindowStart));
        OnPropertyChanged(nameof(WindowEnd));
        OnPropertyChanged(nameof(TotalRows));
        OnPropertyChanged(nameof(HasMoreBefore));
        OnPropertyChanged(nameof(WindowLabel));
        OnPropertyChanged(nameof(Messages));
        SyncCards(animateNewCards);
    }

    /// <summary>Rebuild the M7.2 card timeline from the resident window (cheap: drafts are cached).</summary>
    public void SyncCards() => SyncCards(animateNewCards: false);

    private void SyncCards(bool animateNewCards)
    {
        Cards.Sync(_document.Snapshot(), WindowStart, animateNewCards);
        RefreshLiveActivity();
    }

    private void RefreshLiveActivity()
    {
        if (!HasSession || (!IsSendingRequest && !IsStreaming))
        {
            ShowLiveActivityIndicator = false;
            LiveActivityText = string.Empty;
            LiveActivityDetail = string.Empty;
            return;
        }

        if (IsSendingRequest)
        {
            ShowLiveActivityIndicator = true;
            LiveActivityText = AppStrings.Pick("正在发送消息…", "Sending message…");
            LiveActivityDetail = string.Empty;
            return;
        }

        var last = Cards.Cards.Count > 0 ? Cards.Cards[^1] : null;
        if (last is not null && last.IsAssistant && last.IsStreaming && last.HasText)
        {
            // The assistant card already renders its own live streaming cursor/pulse below the text.
            ShowLiveActivityIndicator = false;
            LiveActivityText = string.Empty;
            LiveActivityDetail = string.Empty;
            return;
        }

        ShowLiveActivityIndicator = true;
        if (last is null || last.IsUser)
        {
            LiveActivityText = AppStrings.Pick("正在思考…", "Thinking…");
            LiveActivityDetail = string.Empty;
        }
        else if (last.IsThinking)
        {
            LiveActivityText = last.IsStreaming
                ? AppStrings.Pick("正在思考…", "Thinking…")
                : AppStrings.Pick("正在继续处理…", "Processing…");
            LiveActivityDetail = string.Empty;
        }
        else if (last.IsTool)
        {
            if (last.IsStreaming)
            {
                LiveActivityText = TranscriptCardsViewModel.FormatActiveToolLabel(last.ToolName, null);
                LiveActivityDetail = last.Summary;
            }
            else
            {
                LiveActivityText = AppStrings.Pick("正在分析执行结果…", "Analyzing tool output…");
                LiveActivityDetail = string.Empty;
            }
        }
        else if (last.IsToolGroup)
        {
            if (last.IsStreaming)
            {
                var activeRow = last.GroupRows.LastOrDefault(r => r.IsStreaming)
                    ?? (last.GroupRows.Count > 0 ? last.GroupRows[^1] : null);
                if (activeRow is null || activeRow.IsThinking)
                {
                    LiveActivityText = AppStrings.Pick("正在思考…", "Thinking…");
                    LiveActivityDetail = string.Empty;
                }
                else
                {
                    LiveActivityText = TranscriptCardsViewModel.FormatActiveToolLabel(activeRow.Name, null);
                    LiveActivityDetail = activeRow.Detail;
                }
            }
            else
            {
                LiveActivityText = AppStrings.Pick("正在继续思考…", "Continuing reasoning…");
                LiveActivityDetail = string.Empty;
            }
        }
        else
        {
            LiveActivityText = AppStrings.Pick("正在思考…", "Thinking…");
            LiveActivityDetail = string.Empty;
        }
    }

    public void RefreshLocalizedLabels()
    {
        OnPropertyChanged(nameof(DisplayTitle));
        RefreshLiveActivity();
    }

    private void EnsureActivityTimerStarted()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        lock (_activityTimerGate)
        {
            if (_activityStartedTicks == 0)
            {
                _activityStartedTicks = _timeProvider.GetTimestamp();
            }

            if (_autoFlush && _activityTimer is null)
            {
                _activityTimer = _timeProvider.CreateTimer(
                    static state => ((SessionViewModel)state!).OnActivityTimerTick(),
                    this,
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromSeconds(1));
            }
        }
    }

    private void OnActivityTimerTick()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        long started;
        lock (_activityTimerGate)
        {
            started = _activityStartedTicks;
        }
        if (started == 0) return;

        var elapsed = _timeProvider.GetElapsedTime(started);
        var label = elapsed.TotalSeconds < 2
            ? string.Empty
            : elapsed.TotalMinutes >= 1
                ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:D2}s"
                : $"{(int)elapsed.TotalSeconds}s";

        _dispatcher.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (!IsSendingRequest && !IsStreaming)
            {
                LiveActivityElapsed = string.Empty;
                return;
            }
            LiveActivityElapsed = label;
        });
    }

    private void StopActivityTimer()
    {
        ITimer? timer;
        lock (_activityTimerGate)
        {
            _activityStartedTicks = 0;
            timer = _activityTimer;
            _activityTimer = null;
        }
        timer?.Dispose();
        LiveActivityElapsed = string.Empty;
    }

    /// <summary>Monotonic row indices are absolute; expose for tests that assert paging math.</summary>
    public RowsRange CurrentRange => new(WindowStart, ResidentCount);

    public void Clear()
    {
        var clearedSessionId = SessionId;
        _coalescer.Clear();
        DisarmFlushTimer();
        _pendingUserRows.Clear();
        _attachmentNotes.Clear();
        _frameLogEpoch = string.Empty;
        _nextFrameSeq = -1;
        _document.Reset([], 0, 0, false);
        Cards.Clear();
        SessionId = null;
        Title = string.Empty;
        WorkspacePath = string.Empty;
        Model = string.Empty;
        Mode = string.Empty;
        _turnActive = false;
        _turnEnded = false;
        _activeTurnId = null;
        _currentTurnHadError = false;
        _currentTurnWasCancelled = false;
        _lastFlushTicks = 0;
        IsSendingRequest = false;
        IsStreaming = false;
        StopActivityTimer();
        DroppedLiveDeltas = 0;
        StreamRecoveryBanner = null;
        RaiseWindowCounters();
        if (!string.IsNullOrEmpty(clearedSessionId))
        {
            SessionCleared?.Invoke(clearedSessionId);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _sessions.RowsRemoved -= _onRowsRemoved;
        _sessions.StreamRecoveryUpdated -= _onStreamRecovery;
        StopActivityTimer();
        DisposeFlushTimer();
        _coalescer.Clear();
    }
}
