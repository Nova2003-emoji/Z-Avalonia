using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Xunit;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;

namespace ZCode.Tests;

/// <summary>
/// Batch 3: typed in-process hot-path events end to end through the service layer
/// (<see cref="RpcPtyService"/> / <see cref="RpcSessionService"/>).
/// </summary>
public sealed class TypedTransportServiceTests
{
    [Fact]
    public async Task PtyService_and_SessionService_receive_zero_json_typed_events_with_strict_order()
    {
        var bus = new ScriptedEventBus("svc-epoch");
        await using var transport = new ScriptedTransport(bus);
        await using var rpc = new RpcClient(transport);
        await rpc.StartAsync();

        using var pty = new RpcPtyService(rpc);
        using var sessions = new RpcSessionService(rpc);

        var chunks = new ConcurrentQueue<(long Seq, string Data)>();
        var exits = new ConcurrentQueue<int?>();
        var snapshots = new ConcurrentQueue<SessionSnapshot>();
        pty.DataReceived += p => chunks.Enqueue((p.Seq, p.Data));
        pty.Exited += e => exits.Enqueue(e.Code);
        sessions.SnapshotReceived += s => snapshots.Enqueue(s);
        sessions.ResyncRequired += _ => { };
        try
        {
            bus.EmitPtyData("pty-1", 1, "hello ");
            bus.EmitPtyData("pty-1", 2, "world");
            bus.EmitPtyExit("pty-1", 5);
            bus.EmitSessionFrame(
                "conversation/s-42",
                "sub-42",
                3,
                4,
                "snapshot",
                new JsonObject
                {
                    ["kind"] = "snapshot",
                    ["snapshot"] = new JsonObject
                    {
                        ["sessionId"] = "s-42",
                        ["logEpoch"] = "ep-42",
                        ["seq"] = 4,
                        ["revision"] = 1,
                        ["rows"] = new JsonObject
                        {
                            ["totalCount"] = 1,
                            ["window"] = new JsonArray(new JsonObject
                            {
                                ["rowId"] = 1,
                                ["kind"] = "assistantText",
                                ["entityId"] = "a-1",
                                ["text"] = "typed",
                                ["state"] = "complete",
                            }),
                        },
                        ["meta"] = new JsonObject { ["title"] = "Typed session" },
                        ["config"] = new JsonObject { ["provider"] = "prov", ["model"] = "m-1", ["mode"] = "build" },
                        ["control"] = new JsonObject { ["phase"] = "ready" },
                    },
                });

            await WaitUntilAsync(() => chunks.Count == 2 && exits.Count == 1 && transport.TypedFrameCount >= 4);
            await WaitUntilAsync(() => snapshots.Count == 1);
        }
        catch (Exception)
        {
            throw;
        }
        finally
        {
            pty.Dispose();
            sessions.Dispose();
        }

        Assert.Equal([(1L, "hello "), (2L, "world")], chunks.ToArray());
        Assert.Equal([5], exits.ToArray());

        var snapshot = Assert.Single(snapshots);
        Assert.Equal("s-42", snapshot.SessionId);
        Assert.Equal("ep-42", snapshot.LogEpoch);
        Assert.Equal("Typed session", snapshot.Title);
        Assert.Equal("typed", Assert.Single(snapshot.Items).Text);

        // The fake transport counted how many typed frames it produced for these events.
        Assert.Equal(4, transport.TypedFrameCount);
        Assert.Equal(0, transport.RawFrameCount);
    }

    [Fact]
    public async Task RawTransport_only_delivers_typed_services_via_json_decoding()
    {
        // A transport that is NOT an ITypedFrameTransport (like MockHostTransport / ReplayHostTransport):
        // typed subscriptions must still work, decoded once from the JSON notification.
        await using var transport = new JsonOnlyTransport();
        await using var rpc = new RpcClient(transport);
        await rpc.StartAsync();

        using var pty = new RpcPtyService(rpc);
        using var sessions = new RpcSessionService(rpc);

        var chunks = new List<PtyOutput>();
        var exits = new List<PtyExit>();
        var cursors = new List<SessionFrameCursor>();
        pty.DataReceived += p => { lock (chunks) chunks.Add(p); };
        pty.Exited += e => { lock (exits) exits.Add(e); };
        sessions.FrameCursorReceived += c => { if (c.IsSnapshot) lock (cursors) cursors.Add(c); };

        var raw = new List<JsonElement>();
        using var rawSub = rpc.On(DomainProtocol.Events.PtyData, p =>
        {
            if (p is { } e) lock (raw) raw.Add(e.Clone());
        });

        transport.Push(Notification(DomainProtocol.Events.PtyData, new PtyDataParams
        {
            PtyId = "pty-raw",
            ChunkSeq = 4,
            B64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("b64-chunk")),
        }));
        transport.Push(Notification(DomainProtocol.Events.PtyExit, new PtyExitParams { PtyId = "pty-raw", Code = 0 }));
        transport.Push(Notification(DomainProtocol.Events.SessionFrame, new SessionFrameParams
        {
            Epoch = "raw-epoch",
            Seq = 1,
            Topic = "conversation/s-raw",
            FromSeq = 1,
            ToSeq = 1,
            Payload = new SessionFramePayloadDto { Kind = "snapshot" },
        }));

        await WaitUntilAsync(() => cursors.Count == 1);
        await Task.Delay(100);

        var output = Assert.Single(chunks);
        Assert.Equal("pty-raw", output.PtyId);
        Assert.Equal(4, output.Seq);
        Assert.Equal("b64-chunk", output.Data);
        Assert.Equal([0], exits.Select(e => e.Code));
        Assert.Equal("s-raw", Assert.Single(cursors).SessionId);

        var rawElement = Assert.Single(raw);
        Assert.Equal("pty-raw", rawElement.GetProperty("ptyId").GetString());
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("b64-chunk")),
            rawElement.GetProperty("b64").GetString());
    }

    private static byte[] Notification<T>(string method, T parameters) where T : notnull
    {
        var envelope = new RpcNotificationEnvelope
        {
            Method = method,
            Params = ZCodeJson.SerializeToElement(parameters),
        };
        return ZCodeJson.SerializeToUtf8Bytes(envelope);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }

        Assert.Fail("timed out waiting for typed events");
    }

    /// <summary>Minimal typed in-process transport without the full host runtime.</summary>
    private sealed class ScriptedTransport : ITypedFrameTransport
    {
        private readonly Channel<TransportFrame> _frames = Channel.CreateUnbounded<TransportFrame>();
        private readonly IDisposable _subscription;
        private int _typed;
        private int _raw;

        public ScriptedTransport(ScriptedEventBus bus)
        {
            _subscription = bus.SubscribeUnified(frame =>
            {
                if (frame.IsTyped) Interlocked.Increment(ref _typed);
                else Interlocked.Increment(ref _raw);
                _frames.Writer.TryWrite(frame);
            });
        }

        public int TypedFrameCount => Volatile.Read(ref _typed);
        public int RawFrameCount => Volatile.Read(ref _raw);

        public string Name => "scripted";

        public bool IsClosed => false;

        public event Action<TransportLogEntry>? Log { add { } remove { } }

        public event Action<TransportClosedInfo>? Closed { add { } remove { } }

        public ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct) => ValueTask.CompletedTask;

        public async IAsyncEnumerable<TransportFrame> ReadTypedFramesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var frame in _frames.Reader.ReadAllAsync(ct))
            {
                yield return frame;
            }
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var frame in _frames.Reader.ReadAllAsync(ct))
            {
                if (!frame.IsTyped)
                {
                    yield return frame.RawJson;
                    continue;
                }

                var buffer = new ArrayBufferWriter<byte>(256);
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStartObject();
                    writer.WriteString("jsonrpc", "2.0");
                    if (frame.PtyData is { } data)
                    {
                        writer.WriteString("method", DomainProtocol.Events.PtyData);
                        writer.WriteStartObject("params");
                        writer.WriteString("ptyId", data.PtyId);
                        writer.WriteNumber("chunkSeq", data.Seq);
                        writer.WriteString("data", data.Data);
                        writer.WriteEndObject();
                    }
                    else if (frame.PtyExit is { } exit)
                    {
                        writer.WriteString("method", DomainProtocol.Events.PtyExit);
                        writer.WriteStartObject("params");
                        writer.WriteString("ptyId", exit.PtyId);
                        writer.WriteNumber("code", exit.Code ?? 0);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                }

                yield return buffer.WrittenMemory.ToArray();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _subscription.Dispose();
            _frames.Writer.TryComplete();
            await Task.CompletedTask;
        }
    }

    private sealed class JsonOnlyTransport : IHostTransport
    {
        private readonly Channel<byte[]> _frames = Channel.CreateUnbounded<byte[]>();

        public void Push(byte[] frame) => _frames.Writer.TryWrite(frame);

        public string Name => "json-only";

        public bool IsClosed => false;

        public event Action<TransportLogEntry>? Log { add { } remove { } }

        public event Action<TransportClosedInfo>? Closed { add { } remove { } }

        public ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct) => ValueTask.CompletedTask;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var frame in _frames.Reader.ReadAllAsync(ct))
            {
                yield return frame;
            }
        }

        public ValueTask DisposeAsync()
        {
            _frames.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Event bus without a host: typed emitters are observable directly.</summary>
    private sealed class ScriptedEventBus
    {
        private readonly List<Action<TransportFrame>> _subscribers = [];
        private readonly Lock _gate = new();

        public ScriptedEventBus(string epoch) => Epoch = epoch;

        public string Epoch { get; }

        public IDisposable SubscribeUnified(Action<TransportFrame> handler)
        {
            lock (_gate) _subscribers.Add(handler);
            return new Unsubscribe(() =>
            {
                lock (_gate) _subscribers.Remove(handler);
            });
        }

        /// <summary>Mirror of HostEventBus.EmitPtyData (typed fan-out only; no JSON path).</summary>
        public void EmitPtyData(string ptyId, long chunkSeq, string data) =>
            FanOut(new TransportFrame(default, PtyData: new PtyOutput(ptyId, chunkSeq, data)));

        /// <summary>Mirror of HostEventBus.EmitPtyExit (typed fan-out only; no JSON path).</summary>
        public void EmitPtyExit(string ptyId, int? exitCode) =>
            FanOut(new TransportFrame(default, PtyExit: new PtyExit(ptyId, exitCode, null)));

        /// <summary>Mirror of HostEventBus.EmitSessionFrame (typed fan-out only; no JSON path).</summary>
        public void EmitSessionFrame(string topic, string? subscriptionId, long fromSeq, long toSeq,
            string? deliveryKind, JsonNode? payload)
        {
            _ = deliveryKind;
            var payloadDto = payload is null
                ? new SessionFramePayloadDto()
                : payload.Deserialize(ZCodeJson.Info<SessionFramePayloadDto>()) ?? new SessionFramePayloadDto();
            FanOut(new TransportFrame(default, SessionFrame: new SessionFrameParams
            {
                Epoch = Epoch,
                Seq = 1,
                Topic = topic,
                SubscriptionId = subscriptionId,
                FromSeq = fromSeq,
                ToSeq = toSeq,
                Payload = payloadDto,
            }));
        }

        private void FanOut(TransportFrame frame)
        {
            Action<TransportFrame>[] snapshot;
            lock (_gate) snapshot = [.. _subscribers];
            foreach (var handler in snapshot) handler(frame);
        }

        private sealed class Unsubscribe(Action dispose) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) dispose();
            }
        }
    }
}
