using ZCode.Domain.Models;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.ClientPlugins;

namespace ZCode.ViewModels.Interaction;

/// <summary>
/// Serializes permission / AskUser prompts onto the UI thread and answers the host.
/// One prompt at a time: a second request is queued so two independent windows never race for
/// IME focus (Phase 1 IME matrix, case 9/10).
/// <para>
/// M7.2 adds a non-blocking inline answer path: the transcript's approval card can resolve the
/// active request while the independent window stays open (the window is then closed for it).
/// </para>
/// </summary>
public sealed class InteractionCoordinator : IDisposable
{
    private readonly IInteractionService _interactions;
    private readonly IInteractionPresenter _presenter;
    private readonly IUiDispatcher _dispatcher;
    private readonly IRpcLogger _log;
    private readonly IPermissionAutoGate? _autoGate;
    /// <summary>Upper bound on remembered request ids so a long-lived window never leaks.</summary>
    public const int MaxSeenRequests = 512;

    private readonly Queue<PermissionRequest> _queue = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private readonly Action<PermissionRequest> _onRequested;
    private readonly Lock _gate = new();

    private bool _pumping;
    private int _disposed;
    private PermissionRequest? _active;
    private TaskCompletionSource<InteractionDecision?>? _activeDecision;

    public InteractionCoordinator(
        IInteractionService interactions,
        IInteractionPresenter presenter,
        IUiDispatcher? dispatcher = null,
        IRpcLogger? logger = null,
        IPermissionAutoGate? autoGate = null)
    {
        _interactions = interactions ?? throw new ArgumentNullException(nameof(interactions));
        _presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        _log = logger ?? NullRpcLogger.Instance;
        _autoGate = autoGate;

        _onRequested = request => _dispatcher.Post(() => Enqueue(request));
        _interactions.Requested += _onRequested;
    }

    /// <summary>Raised when a prompt is shown (for the status bar).</summary>
    public event Action<PermissionRequest>? PromptShown;

    /// <summary>Raised with (requestId, decision) after the host acknowledged the resolution.</summary>
    public event Action<string, string?>? PromptResolved;

    /// <summary>Raised when the optional autonomous decision gate plugin handled a permission request automatically.</summary>
    public event Action<PermissionRequest, PermissionGateResult>? PromptAutoResolved;

    public int QueuedCount
    {
        get
        {
            lock (_gate) return _queue.Count;
        }
    }

    /// <summary>The prompt currently awaiting an answer (inline card source).</summary>
    public PermissionRequest? ActiveRequest
    {
        get
        {
            lock (_gate) return _active;
        }
    }

    /// <summary>Thread-safe snapshot of the active prompt followed by any queued prompts.</summary>
    public IReadOnlyList<PermissionRequest> GetPendingRequestsSnapshot()
    {
        lock (_gate)
        {
            if (_active is null && _queue.Count == 0) return [];
            var list = new List<PermissionRequest>((_active is not null ? 1 : 0) + _queue.Count);
            if (_active is not null) list.Add(_active);
            foreach (var item in _queue) list.Add(item);
            return list;
        }
    }

    private void Enqueue(PermissionRequest request)
    {
        lock (_gate)
        {
            // The agent retries an unresolved request; the UI must still show it once.
            if (!_seen.Add(request.Id)) return;
            _seenOrder.Enqueue(request.Id);
            while (_seenOrder.Count > MaxSeenRequests)
            {
                _seen.Remove(_seenOrder.Dequeue());
            }

            _queue.Enqueue(request);
            if (_pumping) return;
            _pumping = true;
        }

        _ = PumpAsync();
    }

    /// <summary>
    /// Resolve and drop the active prompt (and every queued one): used when the agent crashed, the
    /// connection closed, the session switched, or the coordinator is disposed. The active
    /// <see cref="PumpAsync"/> loop resumes instead of waiting forever on a dead agent.
    /// </summary>
    public void CancelAll(string reason = "cancelled")
    {
        CancelCore(static _ => true, reason);
    }

    /// <summary>Cancel only a prompt that belongs to <paramref name="sessionId"/>.</summary>
    public void CancelForSession(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        CancelCore(req => string.Equals(req.SessionId, sessionId, StringComparison.Ordinal), "session-switched");
    }

    /// <summary>Cancel every prompt that does not belong to the session the shell is switching to.</summary>
    public void CancelForSessionExcept(string sessionId)
    {
        CancelCore(req => !string.Equals(req.SessionId, sessionId, StringComparison.Ordinal),
            "session-switch");
    }

    private void CancelCore(Func<PermissionRequest, bool> shouldCancel, string reason)
    {
        TaskCompletionSource<InteractionDecision?>? source = null;
        PermissionRequest? cancelled = null;
        int dropped;
        lock (_gate)
        {
            var active = _active;
            if (active is not null && shouldCancel(active))
            {
                source = _activeDecision;
                cancelled = active;
                _active = null;
                _activeDecision = null;
            }

            // Drop queued requests that are no longer answerable.
            var keep = _queue.Where(req => !shouldCancel(req)).ToList();
            dropped = _queue.Count - keep.Count;
            _queue.Clear();
            foreach (var req in keep) _queue.Enqueue(req);
        }

        if (dropped > 0) _log.Log(RpcLogLevel.Debug, $"{dropped} queued interaction(s) cancelled: {reason}");

        if (source is not null && source.TrySetResult(null))
        {
            _log.Log(RpcLogLevel.Info, $"interaction {cancelled!.Id} cancelled: {reason}");
        }
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            PermissionRequest request;
            lock (_gate)
            {
                if (_queue.Count == 0)
                {
                    _pumping = false;
                    return;
                }

                request = _queue.Dequeue();
            }

            try
            {
                await HandleAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Log(RpcLogLevel.Error, $"interaction {request.Id} failed", ex);
            }
        }
    }

    private async Task HandleAsync(PermissionRequest request)
    {
        // Optional autonomous decision gate plugin: when uninstalled/disabled or returning
        // PassThroughToUser, falls through immediately to the vanilla prompt path below.
        if (_autoGate is not null && request.Kind == PermissionKind.Permission)
        {
            PermissionGateResult gateResult;
            try
            {
                gateResult = await _autoGate.EvaluateAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Log(RpcLogLevel.Warning, $"permission gate failed for {request.Id}; falling back to user prompt", ex);
                gateResult = new PermissionGateResult(
                    PermissionGateOutcome.PassThroughToUser, null, ex.Message, "fallback");
            }

            if (Volatile.Read(ref _disposed) != 0) return;

            if (gateResult.Outcome == PermissionGateOutcome.AutoApprove &&
                !string.IsNullOrEmpty(gateResult.OptionId))
            {
                await _interactions.ResolveAsync(
                    new InteractionDecision(request.Id, request.Kind, gateResult.OptionId)).ConfigureAwait(false);
                PromptAutoResolved?.Invoke(request, gateResult);
                PromptResolved?.Invoke(request.Id, gateResult.OptionId);
                return;
            }

            if (gateResult.Outcome == PermissionGateOutcome.AutoDeny)
            {
                if (!string.IsNullOrEmpty(gateResult.OptionId))
                {
                    await _interactions.ResolveAsync(
                        new InteractionDecision(request.Id, request.Kind, gateResult.OptionId)).ConfigureAwait(false);
                    PromptAutoResolved?.Invoke(request, gateResult);
                    PromptResolved?.Invoke(request.Id, gateResult.OptionId);
                }
                else
                {
                    await _interactions.CancelAsync(request.Id, $"decision-gate-deny: {gateResult.Reason}").ConfigureAwait(false);
                    PromptAutoResolved?.Invoke(request, gateResult);
                    PromptResolved?.Invoke(request.Id, null);
                }
                return;
            }
        }

        PromptShown?.Invoke(request);

        var decisionSource = new TaskCompletionSource<InteractionDecision?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _active = request;
            _activeDecision = decisionSource;
        }

        InteractionDecision? decision;
        try
        {
            Task<InteractionDecision?> dialogTask;
            Action closeDialog;
            if (request.Kind == PermissionKind.UserInput)
            {
                var vm = new AskUserViewModel(request);
                dialogTask = _presenter.ShowAskUserAsync(vm);
                closeDialog = () =>
                {
                    vm.Dismiss();
                    (_presenter as IClosableInteractionPresenter)?.ClosePending();
                };
            }
            else
            {
                var vm = new PermissionDialogViewModel(request);
                dialogTask = _presenter.ShowPermissionAsync(vm);
                closeDialog = () =>
                {
                    vm.Dismiss();
                    (_presenter as IClosableInteractionPresenter)?.ClosePending();
                };
            }

            var winner = await Task.WhenAny(decisionSource.Task, dialogTask).ConfigureAwait(false);
            if (ReferenceEquals(winner, decisionSource.Task))
            {
                decision = decisionSource.Task.Result;
                closeDialog();
                // Observe the dialog completion so a later close never surfaces as an unobserved task.
                _ = dialogTask.ContinueWith(static task => _ = task.Exception,
                    TaskContinuationOptions.OnlyOnFaulted);
            }
            else
            {
                decision = await dialogTask.ConfigureAwait(false);
                decisionSource.TrySetResult(decision);
            }
        }
        finally
        {
            lock (_gate)
            {
                _active = null;
                _activeDecision = null;
            }
        }

        if (Volatile.Read(ref _disposed) != 0) return;

        if (decision is null)
        {
            // Dismissed (Esc / window close): resolve as a denial so the agent never hangs (§4.6).
            await _interactions.CancelAsync(request.Id, "dismissed-by-ui").ConfigureAwait(false);
            PromptResolved?.Invoke(request.Id, null);
            return;
        }

        await _interactions.ResolveAsync(decision).ConfigureAwait(false);
        PromptResolved?.Invoke(request.Id, decision.OptionId ?? "answers");
    }

    /// <summary>
    /// Answer the active prompt from the inline transcript card. Returns false when the request is
    /// no longer active (the user already answered it in the window).
    /// </summary>
    public bool ResolveInline(string requestId, string optionId)
    {
        TaskCompletionSource<InteractionDecision?>? source;
        PermissionRequest? request;
        lock (_gate)
        {
            source = _activeDecision;
            request = _active;
        }

        if (source is null || request is null ||
            !string.Equals(request.Id, requestId, StringComparison.Ordinal))
        {
            return false;
        }

        IReadOnlyDictionary<string, string>? answers = null;
        if (request.Kind == PermissionKind.UserInput)
        {
            var questionId = request.Questions is { Count: > 0 }
                ? request.Questions[0].QuestionId
                : "answer";
            answers = new Dictionary<string, string>(StringComparer.Ordinal) { [questionId] = optionId };
        }

        return source.TrySetResult(new InteractionDecision(request.Id, request.Kind, optionId, answers));
    }

    /// <summary>
    /// Cancel/deny the active prompt inline (closes any open modal and cancels the interaction on host).
    /// </summary>
    public bool CancelInline(string requestId)
    {
        TaskCompletionSource<InteractionDecision?>? source;
        PermissionRequest? request;
        lock (_gate)
        {
            source = _activeDecision;
            request = _active;
        }

        if (source is null || request is null ||
            !string.Equals(request.Id, requestId, StringComparison.Ordinal))
        {
            return false;
        }

        return source.TrySetResult(null);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Detach event source first so no concurrent prompt can enqueue after CancelAll runs.
        _interactions.Requested -= _onRequested;
        CancelAll("disposed");

        lock (_gate)
        {
            _queue.Clear();
            _seen.Clear();
            _seenOrder.Clear();
            _active = null;
            _activeDecision = null;
        }
    }
}

/// <summary>
/// Optional presenter capability: close the currently visible permission/AskUser window when the
/// inline card already answered the prompt.
/// </summary>
public interface IClosableInteractionPresenter
{
    void ClosePending();
}
