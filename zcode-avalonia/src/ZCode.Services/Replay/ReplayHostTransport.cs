using System.Text;
using System.Threading.Channels;
using ZCode.Rpc;

namespace ZCode.Services.Replay;

public sealed record ReplayOptions
{
    /// <summary>Delay between scripted frames (0 = as fast as the scheduler allows).</summary>
    public int FrameDelayMs { get; init; }

    /// <summary>Start replaying before the first request (event-only fixtures).</summary>
    public bool ReplayImmediately { get; init; }
}

/// <summary>
/// Replays a recorded NDJSON transcript — the "protocol replay" transport.
/// Outgoing frames are captured in <see cref="SentFrames"/> so tests can assert on
/// <c>interaction.resolve</c>, <c>session.send</c>, paging windows, and so on.
/// <para>
/// Replay is gated on the first send by default: RpcClient starts its read pump before the
/// first request is registered, and a scripted response that arrived earlier would be an orphan.
/// </para>
/// </summary>
public sealed class ReplayHostTransport : IHostTransport
{
    private readonly string[] _lines;
    private readonly ReplayOptions _options;
    private readonly List<string> _sent = [];
    private readonly TaskCompletionSource _firstSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _closed;
    private int _disposed;

    public ReplayHostTransport(IEnumerable<string> lines, ReplayOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        _lines = lines.Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        _options = options ?? new ReplayOptions();
    }

    public static ReplayHostTransport FromFile(string path, ReplayOptions? options = null) =>
        new(File.ReadLines(path, Encoding.UTF8), options);

    public string Name => "replay:ndjson";

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public event Action<TransportLogEntry>? Log;
    public event Action<TransportClosedInfo>? Closed;

    public IReadOnlyList<string> SentFrames
    {
        get
        {
            lock (_sent) return _sent.ToArray();
        }
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        var text = Encoding.UTF8.GetString(frame.Span);
        lock (_sent) _sent.Add(text);
        Log?.Invoke(new TransportLogEntry(TransportLogLevel.Trace, "replay <- " + Truncate(text)));
        _firstSend.TrySetResult();
        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (!_options.ReplayImmediately)
        {
            await _firstSend.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        foreach (var line in _lines)
        {
            if (_options.FrameDelayMs > 0)
            {
                await Task.Delay(_options.FrameDelayMs, ct).ConfigureAwait(false);
            }

            yield return Encoding.UTF8.GetBytes(line);
        }

        Close("replay finished");
    }

    private static string Truncate(string text) => text.Length <= 160 ? text : text[..160] + "…";

    private void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Closed?.Invoke(new TransportClosedInfo(reason));
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _firstSend.TrySetResult();
        Close("disposed");
        return ValueTask.CompletedTask;
    }
}
