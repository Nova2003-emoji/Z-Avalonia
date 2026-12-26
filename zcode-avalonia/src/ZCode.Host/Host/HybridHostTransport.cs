using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ZCode.Rpc;

namespace ZCode.Host.Host;

/// <summary>
/// Strangler-fig transport for incremental Rust-to-.NET migration:
/// methods enabled in <see cref="InProcessHostDispatcher"/> execute in-process in C#;
/// all other methods pass straight through to the fallback <see cref="IHostTransport"/>
/// (typically <see cref="StdioHostTransport"/> running <c>zcode-hostd</c>).
/// </summary>
public sealed class HybridHostTransport : IRequestCancellableTransport
{
    private readonly InProcessHostDispatcher _dispatcher;
    private readonly IHostTransport _fallback;
    private readonly IRpcLogger _log;
    private readonly IDisposable _eventSubscription;
    private readonly Channel<byte[]> _merged = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _fallbackPump;
    private int _closed;
    private int _disposed;

    public HybridHostTransport(
        InProcessHostDispatcher dispatcher,
        HostEventBus eventBus,
        IHostTransport fallback,
        IRpcLogger? logger = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        ArgumentNullException.ThrowIfNull(eventBus);
        _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
        _log = logger ?? NullRpcLogger.Instance;

        _eventSubscription = eventBus.Subscribe(frame => _merged.Writer.TryWrite(frame));
        _fallback.Log += OnFallbackLog;
        _fallback.Closed += OnFallbackClosed;

        _fallbackPump = Task.Run(PumpFallbackAsync);
    }

    public string Name => $"hybrid:dotnet+{_fallback.Name}";

    public bool IsClosed => Volatile.Read(ref _closed) != 0 || _fallback.IsClosed;

    public event Action<TransportLogEntry>? Log;
    public event Action<TransportClosedInfo>? Closed;

    public async ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (Volatile.Read(ref _closed) != 0)
            throw new IOException("HybridHostTransport is closed.");

        ct.ThrowIfCancellationRequested();
        if (InProcessHostDispatcher.TryPeekMethod(frame.Span, out var method)
            && _dispatcher.CanHandle(method))
        {
            _log.Log(RpcLogLevel.Trace, $"[hybrid] in-proc {method}");
            var copy = frame.ToArray();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            var response = await _dispatcher.DispatchFrameAsync(copy, linked.Token).ConfigureAwait(false);
            if (response is not null && !linked.Token.IsCancellationRequested)
            {
                _merged.Writer.TryWrite(response);
            }
            return;
        }

        await _fallback.SendAsync(frame, ct).ConfigureAwait(false);
    }

    public ValueTask SendRequestAsync(string requestId, ReadOnlyMemory<byte> frame, CancellationToken requestCt)
    {
        if (Volatile.Read(ref _closed) != 0)
            throw new IOException("HybridHostTransport is closed.");

        requestCt.ThrowIfCancellationRequested();
        if (InProcessHostDispatcher.TryPeekMethod(frame.Span, out var method)
            && _dispatcher.CanHandle(method))
        {
            _log.Log(RpcLogLevel.Trace, $"[hybrid] in-proc {method}");
            var copy = frame.ToArray();
            _ = Task.Run(async () =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestCt, _lifetime.Token);
                try
                {
                    var response = await _dispatcher.DispatchFrameAsync(copy, linked.Token).ConfigureAwait(false);
                    if (response is not null && !linked.Token.IsCancellationRequested && Volatile.Read(ref _closed) == 0)
                    {
                        _merged.Writer.TryWrite(response);
                    }
                }
                catch (OperationCanceledException) when (linked.Token.IsCancellationRequested || Volatile.Read(ref _closed) != 0)
                {
                }
                catch (Exception ex)
                {
                    Log?.Invoke(new TransportLogEntry(TransportLogLevel.Error, $"hybrid inproc dispatch error: {ex.Message}"));
                }
            });
            return ValueTask.CompletedTask;
        }

        if (_fallback is IRequestCancellableTransport cancellable)
            return cancellable.SendRequestAsync(requestId, frame, requestCt);

        return _fallback.SendAsync(frame, requestCt);
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var reader = _merged.Reader;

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
                yield return frame;
            }
        }
    }

    private async Task PumpFallbackAsync()
    {
        try
        {
            await foreach (var frame in _fallback.ReadFramesAsync(_lifetime.Token).ConfigureAwait(false))
            {
                _merged.Writer.TryWrite(frame.ToArray());
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            Log?.Invoke(new TransportLogEntry(TransportLogLevel.Error, $"hybrid fallback read error: {ex.Message}"));
        }
        finally
        {
            CloseOnce(new TransportClosedInfo("fallback-eof"));
        }
    }

    private void OnFallbackLog(TransportLogEntry entry) => Log?.Invoke(entry);

    private void OnFallbackClosed(TransportClosedInfo info) => CloseOnce(info);

    private void CloseOnce(TransportClosedInfo info)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _eventSubscription.Dispose();
            _merged.Writer.TryComplete();
            Closed?.Invoke(info);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CloseOnce(new TransportClosedInfo("disposed"));
        _fallback.Log -= OnFallbackLog;
        _fallback.Closed -= OnFallbackClosed;
        _lifetime.Cancel();

        try
        {
            await _fallback.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best-effort shutdown.
        }

        try
        {
            await _fallbackPump.ConfigureAwait(false);
        }
        catch
        {
            // Pump already cancelled/faulted.
        }

        _lifetime.Dispose();
    }
}
