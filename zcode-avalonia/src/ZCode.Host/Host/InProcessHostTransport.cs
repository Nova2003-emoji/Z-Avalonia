using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Host.Host;

/// <summary>
/// Pure in-process <see cref="IHostTransport"/> backed by <see cref="InProcessHostDispatcher"/>
/// and <see cref="HostEventBus"/>. Dispatches requests concurrently without blocking frame sends,
/// propagates per-request cancellation immediately, and preserves strict FIFO ordering for mutating
/// writes targeting the same <c>sessionId</c>.
/// </summary>
public sealed class InProcessHostTransport : IRequestCancellableTransport
{
    private static readonly HashSet<string> SerializedSessionWrites = new(StringComparer.Ordinal)
    {
        DomainProtocol.Methods.SessionSend,
        DomainProtocol.Methods.SessionSet,
        DomainProtocol.Methods.SessionFork,
        DomainProtocol.Methods.SessionRewind,
        DomainProtocol.Methods.SessionCompact,
        "session.rename",
        "session.delete",
        "session.archive",
    };

    private readonly InProcessHostDispatcher _dispatcher;
    private readonly IDisposable _eventSubscription;
    private readonly IAsyncDisposable? _ownedRuntime;
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionWriteGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, Task> _inFlightTasks = new();
    private readonly CancellationTokenSource _lifetime = new();
    private long _nextTaskId;
    private int _closed;
    private int _incomingDepth;
    private int _peakIncomingDepth;
    private int _peakInFlight;

    public InProcessHostTransport(
        InProcessHostDispatcher dispatcher,
        HostEventBus eventBus,
        IAsyncDisposable? ownedRuntime = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        ArgumentNullException.ThrowIfNull(eventBus);
        _ownedRuntime = ownedRuntime;
        _eventSubscription = eventBus.Subscribe(EnqueueIncoming);
    }

    public string Name => "inproc:dotnet";

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>High-water mark of queued incoming RPC/event frames.</summary>
    public int PeakIncomingQueueDepth => Volatile.Read(ref _peakIncomingDepth);

    /// <summary>High-water mark of concurrent in-flight dispatches.</summary>
    public int PeakInFlightCount => Volatile.Read(ref _peakInFlight);

    private void EnqueueIncoming(byte[] frame)
    {
        if (_incoming.Writer.TryWrite(frame))
        {
            var depth = Interlocked.Increment(ref _incomingDepth);
            UpdatePeak(ref _peakIncomingDepth, depth);
        }
    }

    private static void UpdatePeak(ref int peak, int candidate)
    {
        int current;
        while (candidate > (current = Volatile.Read(ref peak)))
        {
            if (Interlocked.CompareExchange(ref peak, candidate, current) == current)
                break;
        }
    }

    public event Action<TransportLogEntry>? Log;
    public event Action<TransportClosedInfo>? Closed;

    public ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (IsClosed)
            throw new IOException("InProcessHostTransport is closed.");

        ct.ThrowIfCancellationRequested();
        StartDispatch(requestId: null, frame.ToArray(), ct);
        return ValueTask.CompletedTask;
    }

    public ValueTask SendRequestAsync(string requestId, ReadOnlyMemory<byte> frame, CancellationToken requestCt)
    {
        if (IsClosed)
            throw new IOException("InProcessHostTransport is closed.");

        requestCt.ThrowIfCancellationRequested();
        StartDispatch(requestId, frame.ToArray(), requestCt);
        return ValueTask.CompletedTask;
    }

    private void StartDispatch(string? requestId, byte[] copy, CancellationToken callerCt)
    {
        InProcessHostDispatcher.TryPeekMethodAndSessionId(copy, out var rawMethod, out var sessionId);
        var canonicalMethod = string.IsNullOrEmpty(rawMethod)
            ? string.Empty
            : InProcessHostDispatcher.ResolveAlias(rawMethod.Trim());

        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerCt, _lifetime.Token);
        if (requestId is not null)
        {
            _activeRequests[requestId] = linked;
        }

        var taskId = Interlocked.Increment(ref _nextTaskId);
        var task = Task.Run(() => DispatchTrackedAsync(taskId, requestId, copy, canonicalMethod, sessionId, linked));
        _inFlightTasks[taskId] = task;
        UpdatePeak(ref _peakInFlight, _inFlightTasks.Count);
    }

    private async Task DispatchTrackedAsync(
        long taskId,
        string? requestId,
        byte[] frame,
        string canonicalMethod,
        string? sessionId,
        CancellationTokenSource linked)
    {
        SemaphoreSlim? gate = null;
        bool gateAcquired = false;

        try
        {
            if (linked.Token.IsCancellationRequested || IsClosed)
                return;

            if (!string.IsNullOrWhiteSpace(sessionId) && SerializedSessionWrites.Contains(canonicalMethod))
            {
                gate = _sessionWriteGates.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(linked.Token).ConfigureAwait(false);
                gateAcquired = true;

                // Re-check cancellation/deadline after acquiring the per-session gate so
                // expired or cancelled writes never invoke the handler.
                if (linked.Token.IsCancellationRequested || IsClosed)
                    return;
            }

            var response = await _dispatcher.DispatchFrameAsync(frame, linked.Token).ConfigureAwait(false);
            if (response is not null && !linked.Token.IsCancellationRequested && !IsClosed)
            {
                EnqueueIncoming(response);
            }
        }
        catch (OperationCanceledException) when (linked.Token.IsCancellationRequested || IsClosed)
        {
            // Request timed out, caller cancelled, or transport disposed.
        }
        catch (Exception ex)
        {
            Log?.Invoke(new TransportLogEntry(TransportLogLevel.Error, $"inproc dispatch error: {ex.Message}"));
        }
        finally
        {
            if (gateAcquired && gate is not null)
            {
                gate.Release();
            }

            if (requestId is not null)
            {
                _activeRequests.TryRemove(requestId, out _);
            }

            _inFlightTasks.TryRemove(taskId, out _);
            linked.Dispose();
        }
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var reader = _incoming.Reader;

        while (true)
        {
            bool hasMore;
            try
            {
                hasMore = await reader.WaitToReadAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }

            if (!hasMore)
                yield break;

            while (reader.TryRead(out var frame))
            {
                Interlocked.Decrement(ref _incomingDepth);
                yield return frame;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _eventSubscription.Dispose();
            _lifetime.Cancel();

            foreach (var (_, cts) in _activeRequests)
            {
                try { cts.Cancel(); } catch { }
            }

            _incoming.Writer.TryComplete();
            Closed?.Invoke(new TransportClosedInfo("disposed"));

            var pending = _inFlightTasks.Values.ToArray();
            if (pending.Length > 0)
            {
                try
                {
                    await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch
                {
                    // Bounded shutdown wait elapsed or tasks cancelled.
                }
            }

            _lifetime.Dispose();
            if (_ownedRuntime is not null)
            {
                await _ownedRuntime.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
