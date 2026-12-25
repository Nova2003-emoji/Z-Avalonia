using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Tests.Support;

/// <summary>In-memory transport with a programmable responder, for RpcClient unit tests.</summary>
public sealed class TestTransport : IHostTransport
{
    private readonly Channel<byte[]> _frames = Channel.CreateUnbounded<byte[]>();
    private readonly List<string> _sent = [];

    public string Name => "test:memory";
    public bool IsClosed { get; private set; }

    public event Action<TransportLogEntry>? Log;
    public event Action<TransportClosedInfo>? Closed;

    /// <summary>Called for every outgoing frame; return a response line or null to stay silent.</summary>
    public Func<string, string?>? Responder { get; set; }

    public ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        var text = Encoding.UTF8.GetString(frame.Span);
        lock (_sent) _sent.Add(text);

        var response = Responder?.Invoke(text);
        if (!string.IsNullOrEmpty(response)) _frames.Writer.TryWrite(Encoding.UTF8.GetBytes(response));
        return ValueTask.CompletedTask;
    }

    public IReadOnlyList<string> SentFrames
    {
        get
        {
            lock (_sent) return _sent.ToArray();
        }
    }

    public void Push(string frame) => _frames.Writer.TryWrite(Encoding.UTF8.GetBytes(frame));

    public void PushJson<T>(T value) where T : notnull => _frames.Writer.TryWrite(ZCodeJson.SerializeToUtf8Bytes(value));

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var frame in _frames.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return frame;
        }
    }

    public void EmitLog(TransportLogLevel level, string message) =>
        Log?.Invoke(new TransportLogEntry(level, message));

    public ValueTask DisposeAsync()
    {
        if (IsClosed) return ValueTask.CompletedTask;
        IsClosed = true;
        _frames.Writer.TryComplete();
        Closed?.Invoke(new TransportClosedInfo("test disposed"));
        return ValueTask.CompletedTask;
    }

    /// <summary>Build a JSON-RPC success response for the id found in <paramref name="requestFrame"/>.</summary>
    public static string Respond(string requestFrame, string resultJson)
    {
        var request = JsonSerializer.Deserialize(requestFrame, ZCodeJson.Info<RpcRequestEnvelope>())
                      ?? throw new InvalidOperationException("bad request frame");
        return "{\"jsonrpc\":\"2.0\",\"id\":\"" + request.Id + "\",\"result\":" + resultJson + "}";
    }

    public static string RespondError(string requestFrame, int code, string message, string? domainCode = null)
    {
        var request = JsonSerializer.Deserialize(requestFrame, ZCodeJson.Info<RpcRequestEnvelope>())
                      ?? throw new InvalidOperationException("bad request frame");
        var data = domainCode is null
            ? string.Empty
            : ",\"data\":{\"code\":\"" + domainCode + "\",\"retryable\":true}";
        return "{\"jsonrpc\":\"2.0\",\"id\":\"" + request.Id + "\",\"error\":{\"code\":" + code +
               ",\"message\":\"" + message + "\"" + data + "}}";
    }
}
