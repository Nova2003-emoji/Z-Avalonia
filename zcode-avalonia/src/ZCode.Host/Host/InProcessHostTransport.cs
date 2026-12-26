using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ZCode.Rpc;

namespace ZCode.Host.Host;

/// <summary>
/// Pure in-process <see cref="IHostTransport"/> backed by <see cref="InProcessHostDispatcher"/>
/// and <see cref="HostEventBus"/>. No child <c>zcode-hostd</c> process or stdio pipes.
/// </summary>
public sealed class InProcessHostTransport : IHostTransport
{
    private readonly InProcessHostDispatcher _dispatcher;
    private readonly IDisposable _eventSubscription;
    private readonly IAsyncDisposable? _ownedRuntime;
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly CancellationTokenSource _lifetime = new();
    private int _closed;

    public InProcessHostTransport(
        InProcessHostDispatcher dispatcher,
        HostEventBus eventBus,
        IAsyncDisposable? ownedRuntime = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        ArgumentNullException.ThrowIfNull(eventBus);
        _ownedRuntime = ownedRuntime;
        _eventSubscription = eventBus.Subscribe(frame => _incoming.Writer.TryWrite(frame));
    }

    public string Name => "inproc:dotnet";

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public event Action<TransportLogEntry>? Log;
    public event Action<TransportClosedInfo>? Closed;

    public async ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (IsClosed)
            throw new IOException("InProcessHostTransport is closed.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var copy = frame.ToArray();

        try
        {
            var response = await _dispatcher.DispatchFrameAsync(copy, linked.Token).ConfigureAwait(false);
            if (response is not null)
            {
                _incoming.Writer.TryWrite(response);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log?.Invoke(new TransportLogEntry(TransportLogLevel.Error, $"inproc dispatch error: {ex.Message}"));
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
            _incoming.Writer.TryComplete();
            Closed?.Invoke(new TransportClosedInfo("disposed"));
            _lifetime.Dispose();
            if (_ownedRuntime is not null)
            {
                await _ownedRuntime.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
