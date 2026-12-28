using System.Text;
using System.Text.Json;
using Xunit;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Rpc;

namespace ZCode.Host.Tests;

public sealed class Phase0EdgeCaseTests
{
    private static async Task<JsonDocument> DispatchRawAsync(InProcessHostDispatcher dispatcher, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var resp = await dispatcher.DispatchFrameAsync(bytes, CancellationToken.None);
        Assert.NotNull(resp);
        return JsonDocument.Parse(resp);
    }

    [Fact]
    public async Task Dispatcher_RejectsMalformedJsonAndInvalidEnvelopes()
    {
        var bus = new HostEventBus("err-epoch");
        var dispatcher = new InProcessHostDispatcher(bus);

        // Parse error
        using (var doc = await DispatchRawAsync(dispatcher, "{bad json"))
        {
            Assert.Equal(HostErrorCodes.ParseError, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Non-object root
        using (var doc = await DispatchRawAsync(dispatcher, "[1,2,3]"))
        {
            Assert.Equal(HostErrorCodes.InvalidRequest, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Missing / empty method
        using (var doc = await DispatchRawAsync(dispatcher, """{"jsonrpc":"2.0","id":"1","method":"   "}"""))
        {
            Assert.Equal(HostErrorCodes.InvalidRequest, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal("1", doc.RootElement.GetProperty("id").GetString());
        }

        // Non-object params
        using (var doc = await DispatchRawAsync(dispatcher, """{"jsonrpc":"2.0","id":42,"method":"host.ping","params":"bad"}"""))
        {
            Assert.Equal(HostErrorCodes.InvalidParams, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(42, doc.RootElement.GetProperty("id").GetInt32());
        }

        // Unknown method
        using (var doc = await DispatchRawAsync(dispatcher, """{"jsonrpc":"2.0","id":"u1","method":"no.such.method"}"""))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal(HostErrorCodes.MethodNotFound, err.GetProperty("code").GetInt32());
            Assert.Equal(DomainErrorCodes.MethodNotFound, err.GetProperty("data").GetProperty("code").GetString());
        }

        // Notification (no id) produces no response
        var notifResp = await dispatcher.DispatchFrameAsync(
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"host.ping"}"""),
            CancellationToken.None);
        Assert.Null(notifResp);
    }

    [Fact]
    public async Task Dispatcher_EnforcesMaxFrameBytesOnRequestAndResponse()
    {
        var bus = new HostEventBus("size-epoch");
        var dispatcher = new InProcessHostDispatcher(bus);
        dispatcher.Register("test.huge", (_, _) =>
        {
            var huge = new string('x', DomainProtocol.MaxFrameBytes + 100);
            var bytes = InProcessHostDispatcher.WriteJsonObject(w => w.WriteString("blob", huge));
            return ValueTask.FromResult(bytes);
        });

        // Oversized request frame
        var bigReq = new byte[DomainProtocol.MaxFrameBytes + 10];
        Array.Fill(bigReq, (byte)' ');
        var reqErr = await dispatcher.DispatchFrameAsync(bigReq, CancellationToken.None);
        Assert.NotNull(reqErr);
        using (var doc = JsonDocument.Parse(reqErr))
        {
            Assert.Equal(RpcErrorCodes.FrameTooLarge, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Oversized response frame
        using (var doc = await DispatchRawAsync(dispatcher, """{"jsonrpc":"2.0","id":"h1","method":"test.huge"}"""))
        {
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal(RpcErrorCodes.FrameTooLarge, err.GetProperty("code").GetInt32());
            Assert.Equal(DomainErrorCodes.FrameTooLarge, err.GetProperty("data").GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Dispatcher_HandlesCanonicalMethodAndEchoesNumericIds()
    {
        var bus = new HostEventBus("canonical-epoch");
        var dispatcher = new InProcessHostDispatcher(bus);

        using var doc = await DispatchRawAsync(dispatcher, """{"jsonrpc":"2.0","id":77,"method":"host.ping","params":{"echo":"ok"}}""");
        Assert.Equal(77, doc.RootElement.GetProperty("id").GetInt32());
        Assert.True(doc.RootElement.GetProperty("result").GetProperty("pong").GetBoolean());
        Assert.Equal("ok", doc.RootElement.GetProperty("result").GetProperty("echo").GetString());
        Assert.Equal("canonical-epoch", doc.RootElement.GetProperty("result").GetProperty("epoch").GetString());

        // Removed draft aliases are no longer routed.
        using var unknown = await DispatchRawAsync(dispatcher, """{"jsonrpc":"2.0","id":78,"method":"rpc.ping","params":{"echo":"ok"}}""");
        Assert.Equal(RpcErrorCodes.MethodNotFound, unknown.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void EventBus_MonotonicSeqAndSubscriberIsolation()
    {
        var bus = new HostEventBus("seq-epoch");
        var received = new List<long>();

        using var badSub = bus.Subscribe(_ => throw new InvalidOperationException("boom"));
        using var goodSub = bus.Subscribe(frame =>
        {
            using var doc = JsonDocument.Parse(frame);
            var p = doc.RootElement.GetProperty("params");
            Assert.Equal("seq-epoch", p.GetProperty("epoch").GetString());
            Assert.Equal(1, p.GetProperty("v").GetInt32());
            received.Add(p.GetProperty("seq").GetInt64());
        });

        bus.EmitTaskIndex("projects");
        bus.EmitTaskIndex("tasks");
        bus.EmitTaskIndex("task-groups");

        Assert.Equal([1L, 2L, 3L], received);
    }
}
