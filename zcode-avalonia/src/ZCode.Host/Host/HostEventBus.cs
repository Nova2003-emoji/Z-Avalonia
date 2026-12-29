using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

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

    /// <summary><c>evt.pty.data</c>; typed subscribers receive it without any JSON work.</summary>
    void EmitPtyData(string ptyId, long chunkSeq, string data) =>
        Emit(DomainProtocol.Events.PtyData, writer =>
        {
            writer.WriteString("ptyId", ptyId);
            writer.WriteNumber("chunkSeq", chunkSeq);
            writer.WriteString("data", data);
        });

    /// <summary><c>evt.pty.exit</c>; typed subscribers receive it without any JSON work.</summary>
    void EmitPtyExit(string ptyId, int? exitCode) =>
        Emit(DomainProtocol.Events.PtyExit, writer =>
        {
            writer.WriteString("ptyId", ptyId);
            if (exitCode.HasValue)
                writer.WriteNumber("code", exitCode.Value);
            else
                writer.WriteNull("code");
        });

    /// <summary><c>evt.session.frame</c>; typed subscribers receive it without any JSON work.</summary>
    void EmitSessionFrame(string topic, string? subscriptionId, long fromSeq, long toSeq, string? deliveryKind,
        JsonNode? payload) =>
        Emit(DomainProtocol.Events.SessionFrame, writer =>
        {
            writer.WriteString("topic", topic);
            if (subscriptionId is not null) writer.WriteString("subscriptionId", subscriptionId);
            else writer.WriteNull("subscriptionId");
            writer.WriteNumber("fromSeq", fromSeq);
            writer.WriteNumber("toSeq", toSeq);
            if (deliveryKind is not null) writer.WriteString("deliveryKind", deliveryKind);
            else writer.WriteNull("deliveryKind");
            writer.WritePropertyName("payload");
            if (payload is not null) payload.WriteTo(writer);
            else writer.WriteNullValue();
        });
}

public sealed class HostEventBus : IHostEventSink
{
    private readonly Lock _subscribersGate = new();
    private readonly List<Action<byte[]>> _subscribers = [];
    private readonly List<Action<TransportFrame>> _unifiedSubscribers = [];
    private long _seq;

    public HostEventBus(string? epoch = null)
    {
        Epoch = string.IsNullOrWhiteSpace(epoch) ? Guid.NewGuid().ToString("N")[..12] : epoch;
    }

    public string Epoch { get; }

    /// <summary>Raw JSON-RPC listener (backward compatible with tests and external observers).</summary>
    public IDisposable Subscribe(Action<byte[]> onFrame)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        lock (_subscribersGate)
        {
            _subscribers.Add(onFrame);
        }

        return new Subscription(() => Unsubscribe(onFrame));
    }

    /// <summary>
    /// Unified FIFO listener: receives raw RPC frames and typed in-process hot events in the same
    /// order <see cref="Emit"/> produced them. Used by <c>InProcessHostTransport</c>.
    /// </summary>
    public IDisposable SubscribeUnified(Action<TransportFrame> onFrame)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        lock (_subscribersGate)
        {
            _unifiedSubscribers.Add(onFrame);
        }

        return new Subscription(() =>
        {
            lock (_subscribersGate)
            {
                _unifiedSubscribers.Remove(onFrame);
            }
        });
    }

    public void Emit(string eventName, Action<Utf8JsonWriter> writePayloadProperties)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentNullException.ThrowIfNull(writePayloadProperties);

        long seq = Interlocked.Increment(ref _seq);

        Action<byte[]>[] rawSnapshot;
        Action<TransportFrame>[]? unifiedSnapshot;
        if (!TrySnapshot(out rawSnapshot, out unifiedSnapshot))
            return;

        byte[] frame;
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteEnvelopeStart(writer, eventName, seq);
            writePayloadProperties(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        frame = buffer.WrittenSpan.ToArray();

        if (unifiedSnapshot is not null)
        {
            var typed = new TransportFrame(frame);
            foreach (var sub in unifiedSnapshot)
            {
                try
                {
                    sub(typed);
                }
                catch
                {
                    // Individual subscriber failure must not break event fan-out.
                }
            }
        }

        FanOut(rawSnapshot, frame);
    }

    /// <inheritdoc />
    public void EmitPtyData(string ptyId, long chunkSeq, string data)
    {
        ArgumentNullException.ThrowIfNull(ptyId);

        long seq = Interlocked.Increment(ref _seq);

        Action<byte[]>[] rawSnapshot;
        Action<TransportFrame>[]? unifiedSnapshot;
        if (!TrySnapshot(out rawSnapshot, out unifiedSnapshot))
            return;

        if (unifiedSnapshot is not null)
        {
            // Hot path: zero JSON serialization, zero UTF-8 allocations.
            var typed = new TransportFrame(
                default,
                PtyData: new PtyOutput(ptyId, chunkSeq, data),
                Epoch: Epoch,
                Seq: seq);
            foreach (var sub in unifiedSnapshot)
            {
                try
                {
                    sub(typed);
                }
                catch
                {
                    // Individual subscriber failure must not break event fan-out.
                }
            }
        }

        if (rawSnapshot.Length == 0)
            return;

        byte[] frame;
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteEnvelopeStart(writer, DomainProtocol.Events.PtyData, seq);
            writer.WriteString("ptyId", ptyId);
            writer.WriteNumber("chunkSeq", chunkSeq);
            writer.WriteString("data", data);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        frame = buffer.WrittenSpan.ToArray();
        FanOut(rawSnapshot, frame);
    }

    /// <inheritdoc />
    public void EmitPtyExit(string ptyId, int? exitCode)
    {
        ArgumentNullException.ThrowIfNull(ptyId);

        long seq = Interlocked.Increment(ref _seq);

        Action<byte[]>[] rawSnapshot;
        Action<TransportFrame>[]? unifiedSnapshot;
        if (!TrySnapshot(out rawSnapshot, out unifiedSnapshot))
            return;

        if (unifiedSnapshot is not null)
        {
            // Hot path: zero JSON serialization, zero UTF-8 allocations.
            var typed = new TransportFrame(
                default,
                PtyExit: new PtyExit(ptyId, exitCode, null),
                Epoch: Epoch,
                Seq: seq);
            foreach (var sub in unifiedSnapshot)
            {
                try
                {
                    sub(typed);
                }
                catch
                {
                    // Individual subscriber failure must not break event fan-out.
                }
            }
        }

        if (rawSnapshot.Length == 0)
            return;

        byte[] frame;
        var buffer = new ArrayBufferWriter<byte>(192);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteEnvelopeStart(writer, DomainProtocol.Events.PtyExit, seq);
            writer.WriteString("ptyId", ptyId);
            if (exitCode.HasValue)
                writer.WriteNumber("code", exitCode.Value);
            else
                writer.WriteNull("code");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        frame = buffer.WrittenSpan.ToArray();
        FanOut(rawSnapshot, frame);
    }

    /// <inheritdoc />
    public void EmitSessionFrame(string topic, string? subscriptionId, long fromSeq, long toSeq, string? deliveryKind,
        JsonNode? payload)
    {
        ArgumentNullException.ThrowIfNull(topic);

        long seq = Interlocked.Increment(ref _seq);

        Action<byte[]>[] rawSnapshot;
        Action<TransportFrame>[]? unifiedSnapshot;
        if (!TrySnapshot(out rawSnapshot, out unifiedSnapshot))
            return;

        if (unifiedSnapshot is not null)
        {
            var payloadDto = DeserializePayload(payload);
            if (payloadDto is not null)
            {
                var frameParams = new SessionFrameParams
                {
                    V = DomainProtocol.EventVersion,
                    Epoch = Epoch,
                    Seq = seq,
                    Topic = topic,
                    SubscriptionId = subscriptionId,
                    FromSeq = fromSeq,
                    ToSeq = toSeq,
                    Payload = payloadDto,
                };

                var typed = new TransportFrame(
                    default,
                    SessionFrame: frameParams,
                    Epoch: Epoch,
                    Seq: seq,
                    DeliveryKind: deliveryKind);
                foreach (var sub in unifiedSnapshot)
                {
                    try
                    {
                        sub(typed);
                    }
                    catch
                    {
                        // Individual subscriber failure must not break event fan-out.
                    }
                }
            }
        }

        if (rawSnapshot.Length == 0)
            return;

        byte[] frame;
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteEnvelopeStart(writer, DomainProtocol.Events.SessionFrame, seq);
            writer.WriteString("topic", topic);
            if (subscriptionId is not null) writer.WriteString("subscriptionId", subscriptionId);
            else writer.WriteNull("subscriptionId");
            writer.WriteNumber("fromSeq", fromSeq);
            writer.WriteNumber("toSeq", toSeq);
            if (deliveryKind is not null) writer.WriteString("deliveryKind", deliveryKind);
            else writer.WriteNull("deliveryKind");
            writer.WritePropertyName("payload");
            if (payload is not null) payload.WriteTo(writer);
            else writer.WriteNullValue();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        frame = buffer.WrittenSpan.ToArray();
        FanOut(rawSnapshot, frame);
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

    private void WriteEnvelopeStart(Utf8JsonWriter writer, string eventName, long seq)
    {
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WriteString("method", eventName);
        writer.WritePropertyName("params");
        writer.WriteStartObject();
        writer.WriteNumber("v", DomainProtocol.EventVersion);
        writer.WriteString("epoch", Epoch);
        writer.WriteNumber("seq", seq);
    }

    /// <summary>
    /// Snapshot both subscriber lists under the gate. Returns <c>false</c> when nobody listens so
    /// the caller can bail out before allocating or serializing anything.
    /// </summary>
    private bool TrySnapshot(out Action<byte[]>[] raw, out Action<TransportFrame>[]? unified)
    {
        lock (_subscribersGate)
        {
            if (_subscribers.Count == 0 && _unifiedSubscribers.Count == 0)
            {
                raw = [];
                unified = null;
                return false;
            }

            raw = _subscribers.Count == 0 ? [] : [.. _subscribers];
            unified = _unifiedSubscribers.Count == 0 ? null : [.. _unifiedSubscribers];
            return true;
        }
    }

    private static void FanOut(Action<byte[]>[] snapshot, byte[] frame)
    {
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

    private static SessionFramePayloadDto? DeserializePayload(JsonNode? payload)
    {
        if (payload is null)
            return new SessionFramePayloadDto();

        try
        {
            return payload.Deserialize(ZCodeJson.Info<SessionFramePayloadDto>()) ?? new SessionFramePayloadDto();
        }
        catch (JsonException ex)
        {
            System.Diagnostics.Trace.TraceWarning($"HostEventBus: malformed session frame payload ignored: {ex.Message}");
            return null;
        }
    }

    private void Unsubscribe(Action<byte[]> handler)
    {
        lock (_subscribersGate)
        {
            _subscribers.Remove(handler);
        }
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                dispose();
            }
        }
    }
}
