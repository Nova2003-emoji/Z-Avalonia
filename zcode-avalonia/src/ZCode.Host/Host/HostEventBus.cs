using System.Buffers;
using System.Text.Json;
using ZCode.Domain.Rpc;

namespace ZCode.Host.Host;

/// <summary>
/// Publishes Domain RPC v1 <c>evt.*</c> notification frames with monotonic sequence numbers
/// and a per-process epoch, matching <c>zcode-hostd/src/events.rs</c>.
/// </summary>
public interface IHostEventSink
{
    string Epoch { get; }

    void Emit(string eventName, Action<Utf8JsonWriter> writePayloadProperties);

    void EmitTaskIndex(params string[] changedTaskIds);
}

public sealed class HostEventBus : IHostEventSink
{
    private readonly object _subscribersGate = new();
    private readonly List<Action<byte[]>> _subscribers = [];
    private long _seq;

    public HostEventBus(string? epoch = null)
    {
        Epoch = string.IsNullOrWhiteSpace(epoch) ? Guid.NewGuid().ToString("N")[..12] : epoch;
    }

    public string Epoch { get; }

    public IDisposable Subscribe(Action<byte[]> onFrame)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        lock (_subscribersGate)
        {
            _subscribers.Add(onFrame);
        }

        return new Subscription(this, onFrame);
    }

    public void Emit(string eventName, Action<Utf8JsonWriter> writePayloadProperties)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentNullException.ThrowIfNull(writePayloadProperties);

        long seq = Interlocked.Increment(ref _seq);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("method", eventName);
            writer.WritePropertyName("params");
            writer.WriteStartObject();
            writer.WriteNumber("v", DomainProtocol.EventVersion);
            writer.WriteString("epoch", Epoch);
            writer.WriteNumber("seq", seq);
            writePayloadProperties(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        var frame = buffer.WrittenSpan.ToArray();
        Action<byte[]>[] snapshot;
        lock (_subscribersGate)
        {
            if (_subscribers.Count == 0)
                return;
            snapshot = [.. _subscribers];
        }

        foreach (var sub in snapshot)
        {
            try
            {
                sub(frame);
            }
            catch
            {
                // Individual subscriber failure must not break event fan-out.
            }
        }
    }

    public void EmitTaskIndex(params string[] changedTaskIds)
    {
        Emit(DomainProtocol.Events.TaskIndex, writer =>
        {
            writer.WriteNumber("revision", 0);
            writer.WritePropertyName("changedTaskIds");
            writer.WriteStartArray();
            foreach (var id in changedTaskIds)
            {
                writer.WriteStringValue(id);
            }
            writer.WriteEndArray();
        });
    }

    private void Unsubscribe(Action<byte[]> handler)
    {
        lock (_subscribersGate)
        {
            _subscribers.Remove(handler);
        }
    }

    private sealed class Subscription(HostEventBus bus, Action<byte[]> handler) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                bus.Unsubscribe(handler);
            }
        }
    }
}
