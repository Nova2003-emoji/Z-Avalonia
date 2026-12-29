using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;

namespace ZCode.Rpc;

public enum RpcClientState
{
    Created,
    Running,
    Closed,
}

public sealed class RpcClientOptions
{
    public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxFrameBytes { get; init; } = DomainProtocol.MaxFrameBytes;
}

/// <summary>A JSON-RPC error mapped to an exception with the stable domain fields attached.</summary>
public sealed class RpcException : Exception
{
    public RpcException(
        int code,
        string? domainCode,
        string message,
        JsonElement? data = null,
        bool retryable = false,
        int? retryAfterMs = null,
        Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
        DomainCode = domainCode;
        Data = data;
        Retryable = retryable;
        RetryAfterMs = retryAfterMs;
    }

    public int Code { get; }
    public string? DomainCode { get; }
    public new JsonElement? Data { get; }
    public bool Retryable { get; }
    public int? RetryAfterMs { get; }

    public override string ToString() =>
        DomainCode is null
            ? $"{Code}: {Message}"
            : $"{Code}/{DomainCode}: {Message}{(Retryable ? " (retryable)" : string.Empty)}";
}

/// <summary>
/// JSON-RPC 2.0 client over <see cref="IHostTransport"/>: request correlation, per-call timeout,
/// cancellation, error mapping and <c>evt.*</c> dispatch (architecture §3.2/§4.2).
/// <para>
/// The server never initiates requests, so there is exactly one request id space (client → host)
/// and no re-entrancy hazards in handlers.
/// </para>
/// </summary>
public sealed class RpcClient : IAsyncDisposable
{
    private sealed class PendingCall(string method)
    {
        public string Method { get; } = method;
        public TaskCompletionSource<JsonElement?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly IHostTransport _transport;
    private readonly IRpcLogger _log;
    private readonly RpcClientOptions _options;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, PendingCall> _pending = new();
    private readonly Dictionary<string, List<Action<JsonElement?>>> _handlers = new(StringComparer.Ordinal);
    private readonly List<Action<JsonElement?>> _wildcardHandlers = [];
    private readonly List<Action<PtyOutput>> _ptyDataHandlers = [];
    private readonly List<Action<PtyExit>> _ptyExitHandlers = [];
    private readonly List<Action<SessionFrameParams>> _sessionFrameHandlers = [];
    private readonly Lock _handlerGate = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private Task? _pump;
    private long _nextId;
    private int _state;
    private int _disposed;

    public RpcClient(IHostTransport transport, IRpcLogger? logger = null, RpcClientOptions? options = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _log = logger ?? NullRpcLogger.Instance;
        _options = options ?? new RpcClientOptions();

        _transport.Log += OnTransportLog;
        _transport.Closed += OnTransportClosed;
    }

    public string TransportName => _transport.Name;

    public RpcClientState State => (RpcClientState)Volatile.Read(ref _state);

    public int PendingCount => _pending.Count;

    /// <summary>Raised when the transport ends (process exit, EOF) or the client is disposed.</summary>
    public event Action<TransportClosedInfo>? Closed;

    /// <summary>Every notification, before typed dispatch. Useful for logging/recording.</summary>
    public event Action<string, JsonElement?>? Notification;

    /// <summary>Starts the read pump. Idempotent.</summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_pump is not null) return Task.CompletedTask;

        Volatile.Write(ref _state, (int)RpcClientState.Running);
        _pump = Task.Run(() => PumpAsync(_lifetime.Token), CancellationToken.None);
        _log.Log(RpcLogLevel.Info, $"rpc started on {_transport.Name}");
        return Task.CompletedTask;
    }

    public async Task<JsonElement?> RequestRawAsync(
        string method,
        JsonElement? @params = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (State == RpcClientState.Created) await StartAsync(ct).ConfigureAwait(false);
        if (State == RpcClientState.Closed)
        {
            throw new RpcException(RpcErrorCodes.InternalError, DomainErrorCodes.TransportClosed,
                $"connection is closed ({_transport.Name})");
        }

        var id = Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var envelope = new RpcRequestEnvelope { Id = id, Method = method, Params = @params };
        var pending = new PendingCall(method);

        if (!_pending.TryAdd(id, pending))
        {
            throw new InvalidOperationException($"duplicate rpc id {id}");
        }

        var effectiveTimeout = timeout ?? _options.DefaultTimeout;
        using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token, _lifetime.Token);
        var state = new CancellationState(this, id, ct);

        using var cancellationRegistration = ct.Register(static s =>
        {
            var ctx = (CancellationState)s!;
            if (ctx.Owner._pending.TryRemove(ctx.Id, out var call))
            {
                call.Completion.TrySetCanceled(ctx.CallerToken);
            }
        }, state);

        using var timeoutRegistration = timeoutCts.Token.Register(static s =>
        {
            var ctx = (CancellationState)s!;
            if (ctx.Owner._pending.TryRemove(ctx.Id, out var call))
            {
                call.Completion.TrySetException(new RpcException(
                    RpcErrorCodes.InternalError, DomainErrorCodes.Timeout,
                    $"request {call.Method} timed out", null, true));
            }
        }, state);

        try
        {
            var frame = ZCodeJson.SerializeToUtf8Bytes(envelope);
            if (_transport is IRequestCancellableTransport cancellable)
            {
                await cancellable.SendRequestAsync(id, frame, requestCts.Token).ConfigureAwait(false);
            }
            else
            {
                await SendFrameAsync(frame, requestCts.Token).ConfigureAwait(false);
            }

            var result = await pending.Completion.Task.ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (requestCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            if (_lifetime.IsCancellationRequested || State == RpcClientState.Closed)
            {
                throw new RpcException(
                    RpcErrorCodes.InternalError, DomainErrorCodes.TransportClosed,
                    $"request {method} failed: connection closed", null, true);
            }

            throw new RpcException(
                RpcErrorCodes.InternalError, DomainErrorCodes.Timeout,
                $"request {method} timed out", null, true);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private sealed record CancellationState(RpcClient Owner, string Id, CancellationToken CallerToken);

    public async Task<T> RequestAsync<T>(
        string method,
        JsonElement? @params,
        JsonTypeInfo<T> resultType,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var raw = await RequestRawAsync(method, @params, timeout, ct).ConfigureAwait(false);
        if (raw is null)
        {
            throw new RpcException(RpcErrorCodes.InternalError, DomainErrorCodes.ProtocolMismatch,
                $"method {method} returned no result");
        }

        var value = JsonSerializer.Deserialize(raw.Value, resultType);
        if (value is null)
        {
            throw new RpcException(RpcErrorCodes.InternalError, DomainErrorCodes.ProtocolMismatch,
                $"method {method} returned an empty result");
        }

        return value;
    }

    public async Task NotifyAsync(string method, JsonElement? @params = null, CancellationToken ct = default)
    {
        var envelope = new RpcNotificationEnvelope { Method = method, Params = @params };
        await SendFrameAsync(ZCodeJson.SerializeToUtf8Bytes(envelope), ct).ConfigureAwait(false);
    }

    private async ValueTask SendFrameAsync(byte[] frame, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _transport.SendAsync(frame, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Subscribe to a notification method. <c>evt.*</c> subscribes to every <c>evt.</c> prefixed
    /// notification; exact matches win and both are invoked.
    /// </summary>
    public IDisposable On(string method, Action<JsonElement?> handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        ArgumentNullException.ThrowIfNull(handler);

        lock (_handlerGate)
        {
            if (method == DomainProtocol.Events.All)
            {
                _wildcardHandlers.Add(handler);
                return new Subscription(() =>
                {
                    lock (_handlerGate) _wildcardHandlers.Remove(handler);
                });
            }

            if (!_handlers.TryGetValue(method, out var list))
            {
                list = [];
                _handlers[method] = list;
            }

            list.Add(handler);
        }

        return new Subscription(() =>
        {
            lock (_handlerGate)
            {
                if (_handlers.TryGetValue(method, out var list)) list.Remove(handler);
            }
        });
    }

    /// <summary>
    /// Typed <c>evt.pty.data</c> subscription. On an <see cref="ITypedFrameTransport"/> the payload is
    /// delivered without any JSON deserialization; on raw transports it is decoded from JSON.
    /// </summary>
    public IDisposable OnPtyData(Action<PtyOutput> handler) =>
        AddTypedHandler(_ptyDataHandlers, handler);

    /// <summary>Typed <c>evt.pty.exit</c> subscription (zero JSON on typed transports).</summary>
    public IDisposable OnPtyExit(Action<PtyExit> handler) =>
        AddTypedHandler(_ptyExitHandlers, handler);

    /// <summary>Typed <c>evt.session.frame</c> subscription (zero JSON on typed transports).</summary>
    public IDisposable OnSessionFrame(Action<SessionFrameParams> handler) =>
        AddTypedHandler(_sessionFrameHandlers, handler);

    private IDisposable AddTypedHandler<T>(List<Action<T>> list, Action<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_handlerGate)
        {
            list.Add(handler);
        }

        return new Subscription(() =>
        {
            lock (_handlerGate)
            {
                list.Remove(handler);
            }
        });
    }

    private sealed class Subscription(Action unsubscribe) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) unsubscribe();
        }
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        var reason = "closed";
        try
        {
            if (_transport is ITypedFrameTransport typed)
            {
                await foreach (var frame in typed.ReadTypedFramesAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        if (frame.IsTyped)
                            HandleTypedFrame(frame);
                        else
                            HandleFrame(frame.RawJson);
                    }
                    catch (Exception ex)
                    {
                        _log.Log(RpcLogLevel.Error, "failed to handle rpc frame", ex);
                    }
                }
            }
            else
            {
                await foreach (var frame in _transport.ReadFramesAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        HandleFrame(frame);
                    }
                    catch (Exception ex)
                    {
                        _log.Log(RpcLogLevel.Error, "failed to handle rpc frame", ex);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            reason = "cancelled";
        }
        catch (Exception ex)
        {
            reason = "transport error: " + ex.Message;
            _log.Log(RpcLogLevel.Error, "rpc read pump failed", ex);
        }
        finally
        {
            Volatile.Write(ref _state, (int)RpcClientState.Closed);
            FailAllPending(reason);
        }
    }

    private void HandleFrame(ReadOnlyMemory<byte> frame)
    {
        var envelope = ZCodeJson.Deserialize<RpcIncomingEnvelope>(frame.Span);
        if (envelope is null)
        {
            _log.Log(RpcLogLevel.Warning, "empty or unparseable rpc frame ignored");
            return;
        }

        if (envelope.Method is { Length: > 0 } method)
        {
            var parameters = envelope.Params?.Clone();
            Dispatch(method, parameters);
            return;
        }

        var key = RpcId.ToKey(envelope.Id);
        if (key.Length == 0)
        {
            _log.Log(RpcLogLevel.Warning, "rpc frame has neither id nor method; ignored");
            return;
        }

        if (!_pending.TryRemove(key, out var pending))
        {
            _log.Log(RpcLogLevel.Debug, $"orphan response for id={key} (timed out or cancelled)");
            return;
        }

        if (envelope.Error is { } error)
        {
            pending.Completion.TrySetException(new RpcException(
                error.Code,
                error.Data?.Code,
                error.Message,
                error.Data is null ? null : ZCodeJson.SerializeToElement(error.Data),
                error.Data?.Retryable ?? false,
                error.Data?.RetryAfterMs));
            return;
        }

        pending.Completion.TrySetResult(envelope.Result);
    }

    /// <summary>
    /// Typed hot-path frame: when a raw observer exists, materialize JSON and notify raw listeners
    /// first (preserving the Notification-before-typed contract without double-delivering to typed
    /// handlers), then fan out directly to typed handlers with zero JSON work when unobserved.
    /// </summary>
    private void HandleTypedFrame(TransportFrame frame)
    {
        if (frame.PtyData is { } ptyData)
        {
            DispatchRawIfObserved(DomainProtocol.Events.PtyData, frame, static f =>
            {
                var d = f.PtyData!;
                return ZCodeJson.SerializeToElement(new PtyDataParams
                {
                    PtyId = d.PtyId,
                    ChunkSeq = d.Seq,
                    Data = d.Data,
                });
            });
            InvokeTyped(_ptyDataHandlers, ptyData, DomainProtocol.Events.PtyData);
            return;
        }

        if (frame.PtyExit is { } ptyExit)
        {
            DispatchRawIfObserved(DomainProtocol.Events.PtyExit, frame, static f =>
            {
                var e = f.PtyExit!;
                return ZCodeJson.SerializeToElement(new PtyExitParams
                {
                    PtyId = e.PtyId,
                    Code = e.Code,
                    Signal = e.Signal,
                });
            });
            InvokeTyped(_ptyExitHandlers, ptyExit, DomainProtocol.Events.PtyExit);
            return;
        }

        if (frame.SessionFrame is { } sessionFrame)
        {
            DispatchRawIfObserved(DomainProtocol.Events.SessionFrame, frame,
                static f => ZCodeJson.SerializeToElement(f.SessionFrame!));
            InvokeTyped(_sessionFrameHandlers, sessionFrame, DomainProtocol.Events.SessionFrame);
        }
    }

    private void DispatchRawIfObserved(string method, TransportFrame frame, Func<TransportFrame, JsonElement> serialize)
    {
        bool observed;
        lock (_handlerGate)
        {
            observed = Notification is not null
                || _wildcardHandlers.Count > 0
                || _handlers.TryGetValue(method, out var list) && list.Count > 0;
        }

        if (!observed)
            return;

        JsonElement parameters;
        try
        {
            parameters = serialize(frame);
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Error, $"failed to materialize typed frame for {method}", ex);
            return;
        }

        // Dispatch ONLY to raw listeners (Notification / exact / wildcard) so typed handlers are
        // never invoked a second time.
        DispatchRaw(method, parameters);
    }

    private void InvokeTyped<T>(List<Action<T>> handlers, T value, string method)
    {
        Action<T>[]? snapshot;
        lock (_handlerGate)
        {
            snapshot = handlers.Count == 0 ? null : [.. handlers];
        }

        if (snapshot is null)
            return;

        foreach (var handler in snapshot)
        {
            try
            {
                handler(value);
            }
            catch (Exception ex)
            {
                _log.Log(RpcLogLevel.Error, $"typed handler for {method} threw", ex);
            }
        }
    }

    private void Dispatch(string method, JsonElement? parameters)
    {
        DispatchRaw(method, parameters);
        DispatchTyped(method, parameters);
    }

    private void DispatchRaw(string method, JsonElement? parameters)
    {
        try
        {
            Notification?.Invoke(method, parameters);
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Error, $"notification observer for {method} failed", ex);
        }

        List<Action<JsonElement?>>? exact = null;
        Action<JsonElement?>[]? wildcard = null;
        lock (_handlerGate)
        {
            if (_handlers.TryGetValue(method, out var list) && list.Count > 0)
            {
                exact = [.. list];
            }

            if (_wildcardHandlers.Count > 0) wildcard = [.. _wildcardHandlers];
        }

        if (exact is not null) InvokeAll(exact, method, parameters);
        if (wildcard is not null && method.StartsWith(DomainProtocol.Events.Prefix, StringComparison.Ordinal))
        {
            InvokeAll(wildcard, method, parameters);
        }
    }

    /// <summary>Raw transports: decode into the typed subscriptions too, when any are attached.</summary>
    private void DispatchTyped(string method, JsonElement? parameters)
    {
        bool any;
        lock (_handlerGate)
        {
            any = _ptyDataHandlers.Count > 0 || _ptyExitHandlers.Count > 0 || _sessionFrameHandlers.Count > 0;
        }

        if (!any || parameters is not { } json)
            return;

        try
        {
            switch (method)
            {
                case DomainProtocol.Events.PtyData:
                    if (HasTypedHandlers(_ptyDataHandlers) &&
                        json.Deserialize(ZCodeJson.Info<PtyDataParams>()) is { } data &&
                        !string.IsNullOrEmpty(data.PtyId))
                    {
                        var text = data.Data ?? (string.IsNullOrEmpty(data.B64) ? null : TryDecodeBase64(data.B64));
                        if (text is not null)
                            InvokeTyped(_ptyDataHandlers, new PtyOutput(data.PtyId, data.ChunkSeq, text), method);
                    }
                    break;

                case DomainProtocol.Events.PtyExit:
                    if (HasTypedHandlers(_ptyExitHandlers) &&
                        json.Deserialize(ZCodeJson.Info<PtyExitParams>()) is { } exit &&
                        !string.IsNullOrEmpty(exit.PtyId))
                    {
                        InvokeTyped(_ptyExitHandlers, new PtyExit(exit.PtyId, exit.Code, exit.Signal), method);
                    }
                    break;

                case DomainProtocol.Events.SessionFrame:
                    if (HasTypedHandlers(_sessionFrameHandlers) &&
                        json.Deserialize(ZCodeJson.Info<SessionFrameParams>()) is { } sessionFrame)
                    {
                        InvokeTyped(_sessionFrameHandlers, sessionFrame, method);
                    }
                    break;
            }
        }
        catch (JsonException ex)
        {
            _log.Log(RpcLogLevel.Warning, $"malformed typed {method} payload ignored: {ex.Message}");
        }
    }

    private bool HasTypedHandlers<T>(List<Action<T>> handlers)
    {
        lock (_handlerGate)
        {
            return handlers.Count > 0;
        }
    }

    private static string? TryDecodeBase64(string value)
    {
        try
        {
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private void InvokeAll(IReadOnlyList<Action<JsonElement?>> handlers, string method, JsonElement? parameters)
    {
        foreach (var handler in handlers)
        {
            try
            {
                handler(parameters);
            }
            catch (Exception ex)
            {
                _log.Log(RpcLogLevel.Error, $"handler for {method} threw", ex);
            }
        }
    }

    private void FailAllPending(string reason)
    {
        foreach (var (id, pending) in _pending)
        {
            if (!_pending.TryRemove(id, out var call)) continue;
            call.Completion.TrySetException(new RpcException(
                RpcErrorCodes.InternalError, DomainErrorCodes.TransportClosed,
                $"{call.Method} failed: connection {reason}", null, true));
        }
    }

    private void OnTransportLog(TransportLogEntry entry)
    {
        var level = entry.Level switch
        {
            TransportLogLevel.Trace => RpcLogLevel.Trace,
            TransportLogLevel.Info => RpcLogLevel.Debug,
            TransportLogLevel.Warning => RpcLogLevel.Warning,
            _ => RpcLogLevel.Error,
        };

        _log.Log(level, entry.Message);
    }

    private void OnTransportClosed(TransportClosedInfo info)
    {
        Volatile.Write(ref _state, (int)RpcClientState.Closed);
        FailAllPending(info.Reason);
        try
        {
            Closed?.Invoke(info);
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Error, "Closed observer failed", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _transport.Log -= OnTransportLog;
        _transport.Closed -= OnTransportClosed;

        _lifetime.Cancel();
        if (_pump is not null)
        {
            try
            {
                await _pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }

        FailAllPending("disposed");
        await _transport.DisposeAsync().ConfigureAwait(false);

        Volatile.Write(ref _state, (int)RpcClientState.Closed);
        _lifetime.Dispose();
        _sendLock.Dispose();
    }
}
