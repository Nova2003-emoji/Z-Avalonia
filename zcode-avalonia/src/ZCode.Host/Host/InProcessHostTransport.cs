using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Host.Host;

/// <summary>
/// Pure in-process <see cref="IHostTransport"/> backed by <see cref="InProcessHostDispatcher"/>
/// and <see cref="HostEventBus"/>. Dispatches non-serialized requests concurrently without
/// blocking frame sends, propagates per-request cancellation immediately, and preserves strict
/// FIFO ordering for mutating writes targeting the same <c>sessionId</c> via synchronous enqueue
/// into a single-consumer per-session queue (eliminating ThreadPool scheduling races).
/// <para>
/// Implements <see cref="ITypedFrameTransport"/>: RPC responses, regular <c>evt.*</c> notifications
/// and hot-path typed events (<c>evt.pty.data</c>, <c>evt.pty.exit</c>, <c>evt.session.frame</c>)
/// all flow through ONE <see cref="Channel{T}"/> of <see cref="TransportFrame"/> so ordering is
/// strict FIFO while hot events skip the JSON round-trip entirely.
/// </para>
/// </summary>
public sealed class InProcessHostTransport : IRequestCancellableTransport, ITypedFrameTransport
{
    private static readonly FrozenSet<string> SerializedSessionWrites = new[]
    {
        DomainProtocol.Methods.SessionSend,
        DomainProtocol.Methods.SessionSet,
        DomainProtocol.Methods.SessionFork,
        DomainProtocol.Methods.SessionRewind,
        DomainProtocol.Methods.SessionCompact,
    }.ToFrozenSet(StringComparer.Ordinal);

    private sealed class QueuedWrite
    {
        public required string? RequestId { get; init; }
        public required byte[] Frame { get; init; }
        public required CancellationTokenSource Linked { get; init; }
    }

    private sealed class SessionWriteQueue
    {
        public readonly Queue<QueuedWrite> Items = new();
        public bool Draining;
    }

    private readonly InProcessHostDispatcher _dispatcher;
    private readonly IDisposable _eventSubscription;
    private readonly IAsyncDisposable? _ownedRuntime;
    private readonly Channel<TransportFrame> _incoming = Channel.CreateUnbounded<TransportFrame>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRequests = new(StringComparer.Ordinal);
    private readonly Lock _sessionQueueGate = new();
    private readonly Dictionary<string, SessionWriteQueue> _sessionQueues = new(StringComparer.Ordinal);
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
        _eventSubscription = eventBus.SubscribeUnified(EnqueueIncoming);
    }

    public string Name => "inproc:dotnet";

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>High-water mark of queued incoming RPC/event frames.</summary>
    public int PeakIncomingQueueDepth => Volatile.Read(ref _peakIncomingDepth);

    /// <summary>High-water mark of concurrent in-flight dispatches.</summary>
    public int PeakInFlightCount => Volatile.Read(ref _peakInFlight);

    /// <summary>Current count of active per-session write queues (idle queues are evicted).</summary>
    public int ActiveSessionQueueCount
    {
        get
        {
            lock (_sessionQueueGate) return _sessionQueues.Count;
        }
    }

    private void EnqueueIncoming(TransportFrame frame)
    {
        if (_incoming.Writer.TryWrite(frame))
        {
            var depth = Interlocked.Increment(ref _incomingDepth);
            UpdatePeak(ref _peakIncomingDepth, depth);
        }
    }

    private void EnqueueIncoming(byte[] response) => EnqueueIncoming(new TransportFrame(response));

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
        var canonicalMethod = rawMethod.Trim();

        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerCt, _lifetime.Token);
        if (requestId is not null)
        {
            _activeRequests[requestId] = linked;
        }

        if (!string.IsNullOrWhiteSpace(sessionId) && SerializedSessionWrites.Contains(canonicalMethod))
        {
            var item = new QueuedWrite
            {
                RequestId = requestId,
                Frame = copy,
                Linked = linked,
            };

            // Enqueue synchronously on the caller's thread before scheduling onto the ThreadPool
            // so back-to-back writes targeting the same sessionId execute in strict FIFO order.
            bool shouldStartConsumer = false;
            SessionWriteQueue queue;
            lock (_sessionQueueGate)
            {
                if (IsClosed)
                {
                    CleanupRequest(requestId, linked);
                    return;
                }

                if (!_sessionQueues.TryGetValue(sessionId, out queue!))
                {
                    queue = new SessionWriteQueue();
                    _sessionQueues[sessionId] = queue;
                }

                queue.Items.Enqueue(item);
                if (!queue.Draining)
                {
                    queue.Draining = true;
                    shouldStartConsumer = true;
                }
            }

            if (shouldStartConsumer)
            {
                var taskId = Interlocked.Increment(ref _nextTaskId);
                var task = Task.Run(() => DrainSessionQueueAsync(taskId, sessionId, queue));
                _inFlightTasks[taskId] = task;
                UpdatePeak(ref _peakInFlight, _inFlightTasks.Count);
            }
            return;
        }

        var singleTaskId = Interlocked.Increment(ref _nextTaskId);
        var singleTask = Task.Run(() => DispatchSingleAsync(singleTaskId, requestId, copy, linked));
        _inFlightTasks[singleTaskId] = singleTask;
        UpdatePeak(ref _peakInFlight, _inFlightTasks.Count);
    }

    private async Task DrainSessionQueueAsync(long taskId, string sessionId, SessionWriteQueue queue)
    {
        try
        {
            while (true)
            {
                QueuedWrite? item;
                lock (_sessionQueueGate)
                {
                    if (queue.Items.Count == 0)
                    {
                        queue.Draining = false;
                        _sessionQueues.Remove(sessionId);
                        return;
                    }
                    item = queue.Items.Dequeue();
                }

                await ExecuteItemAsync(item.RequestId, item.Frame, item.Linked).ConfigureAwait(false);
            }
        }
        finally
        {
            _inFlightTasks.TryRemove(taskId, out _);
        }
    }

    private async Task DispatchSingleAsync(
        long taskId,
        string? requestId,
        byte[] frame,
        CancellationTokenSource linked)
    {
        try
        {
            await ExecuteItemAsync(requestId, frame, linked).ConfigureAwait(false);
        }
        finally
        {
            _inFlightTasks.TryRemove(taskId, out _);
        }
    }

    private async Task ExecuteItemAsync(
        string? requestId,
        byte[] frame,
        CancellationTokenSource linked)
    {
        try
        {
            // Re-check cancellation/deadline right before entering the handler so expired or
            // cancelled queued writes never invoke side-effecting handlers.
            if (linked.Token.IsCancellationRequested || IsClosed)
                return;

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
            CleanupRequest(requestId, linked);
        }
    }

    private void CleanupRequest(string? requestId, CancellationTokenSource linked)
    {
        if (requestId is not null)
        {
            _activeRequests.TryRemove(requestId, out _);
        }

        linked.Dispose();
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var frame in ReadTypedFramesAsync(ct).ConfigureAwait(false))
        {
            yield return frame.IsTyped ? SerializeTypedFrame(frame) : frame.RawJson;
        }
    }

    public async IAsyncEnumerable<TransportFrame> ReadTypedFramesAsync(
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

    /// <summary>
    /// Raw <see cref="IHostTransport"/> compatibility: materialize a typed hot event back into the
    /// exact JSON-RPC notification hostd would have written, so non-typed readers see identical wire JSON.
    /// </summary>
    private byte[] SerializeTypedFrame(TransportFrame frame)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        string method;
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");

            if (frame.PtyData is { } ptyData)
            {
                method = DomainProtocol.Events.PtyData;
                writer.WriteString("method", method);
                writer.WritePropertyName("params");
                writer.WriteStartObject();
                writer.WriteNumber("v", DomainProtocol.EventVersion);
                if (frame.Epoch is not null) writer.WriteString("epoch", frame.Epoch);
                if (frame.Seq > 0) writer.WriteNumber("seq", frame.Seq);
                writer.WriteString("ptyId", ptyData.PtyId);
                writer.WriteNumber("chunkSeq", ptyData.Seq);
                writer.WriteString("data", ptyData.Data);
                writer.WriteEndObject();
            }
            else if (frame.PtyExit is { } ptyExit)
            {
                method = DomainProtocol.Events.PtyExit;
                writer.WriteString("method", method);
                writer.WritePropertyName("params");
                writer.WriteStartObject();
                writer.WriteNumber("v", DomainProtocol.EventVersion);
                if (frame.Epoch is not null) writer.WriteString("epoch", frame.Epoch);
                if (frame.Seq > 0) writer.WriteNumber("seq", frame.Seq);
                writer.WriteString("ptyId", ptyExit.PtyId);
                if (ptyExit.Code.HasValue) writer.WriteNumber("code", ptyExit.Code.Value);
                else writer.WriteNull("code");
                writer.WriteEndObject();
            }
            else
            {
                method = DomainProtocol.Events.SessionFrame;
                var sessionFrame = frame.SessionFrame ?? new SessionFrameParams();
                writer.WriteString("method", method);
                writer.WritePropertyName("params");
                writer.WriteStartObject();
                writer.WriteNumber("v", sessionFrame.V);
                writer.WriteString("epoch", sessionFrame.Epoch);
                writer.WriteNumber("seq", sessionFrame.Seq);
                writer.WriteString("topic", sessionFrame.Topic);
                if (sessionFrame.SubscriptionId is not null)
                    writer.WriteString("subscriptionId", sessionFrame.SubscriptionId);
                else
                    writer.WriteNull("subscriptionId");
                writer.WriteNumber("fromSeq", sessionFrame.FromSeq ?? 0);
                writer.WriteNumber("toSeq", sessionFrame.ToSeq ?? 0);
                if (frame.DeliveryKind is not null)
                    writer.WriteString("deliveryKind", frame.DeliveryKind);
                else
                    writer.WriteNull("deliveryKind");
                writer.WritePropertyName("payload");
                writer.WriteStartObject();
                WritePayload(writer, sessionFrame.Payload);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WritePayload(Utf8JsonWriter writer, SessionFramePayloadDto payload)
    {
        writer.WriteString("kind", payload.Kind);
        writer.WriteNumber("wireVersion", payload.WireVersion);
        if (payload.Deltas is { } deltas)
        {
            writer.WritePropertyName("deltas");
            WriteJson(writer, deltas);
        }

        if (payload.Snapshot is { } snapshot)
        {
            writer.WritePropertyName("snapshot");
            WriteJson(writer, snapshot);
        }
    }

    private static void WriteJson<T>(Utf8JsonWriter writer, T value) where T : notnull
    {
        JsonSerializer.Serialize(writer, value, ZCodeJson.Info<T>());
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

            // Dispose any leftover queued items that did not start before shutdown.
            List<QueuedWrite>? leftovers = null;
            lock (_sessionQueueGate)
            {
                foreach (var q in _sessionQueues.Values)
                {
                    while (q.Items.Count > 0)
                    {
                        leftovers ??= [];
                        leftovers.Add(q.Items.Dequeue());
                    }
                    q.Draining = false;
                }
                _sessionQueues.Clear();
            }
            if (leftovers is not null)
            {
                foreach (var item in leftovers)
                {
                    CleanupRequest(item.RequestId, item.Linked);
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
