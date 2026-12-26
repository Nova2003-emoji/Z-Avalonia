using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Tests.Support;
using Xunit;

namespace ZCode.Tests;

public sealed class RpcClientTests
{
    [Fact]
    public async Task Correlates_response_by_id_and_deserializes_result()
    {
        await using var transport = new TestTransport
        {
            Responder = frame => TestTransport.Respond(frame,
                """{"protocol":"zcode.domain/1","hostd":"9.9.9","pid":7,"agent":{"state":"cold"},"limits":{"maxFrameBytes":1048576},"capabilities":["memory.metrics"]}"""),
        };

        await using var client = new RpcClient(transport);
        var result = await client.RequestAsync(
            DomainProtocol.Methods.Hello,
            ZCodeJson.SerializeToElement(new HelloParams { Client = new ClientInfo { Name = "t" } }),
            ZCodeJson.Info<HelloResult>(),
            TimeSpan.FromSeconds(2));

        Assert.Equal("9.9.9", result.Hostd);
        Assert.Equal(7, result.Pid);
        Assert.Equal("memory.metrics", result.Capabilities[0]);
        Assert.Contains("\"host.hello\"", transport.SentFrames[0]);
    }

    [Fact]
    public async Task Maps_error_object_with_domain_code_and_retry_fields()
    {
        await using var transport = new TestTransport
        {
            Responder = frame => TestTransport.RespondError(frame, RpcErrorCodes.AgentNotReady,
                "agent not ready", DomainErrorCodes.AgentStarting),
        };

        await using var client = new RpcClient(transport);
        var ex = await Assert.ThrowsAsync<RpcException>(() => client.RequestRawAsync(
            DomainProtocol.Methods.SessionSend, null, TimeSpan.FromSeconds(2)));

        Assert.Equal(RpcErrorCodes.AgentNotReady, ex.Code);
        Assert.Equal(DomainErrorCodes.AgentStarting, ex.DomainCode);
        Assert.True(ex.Retryable);
    }

    [Fact]
    public async Task Times_out_and_removes_the_pending_call()
    {
        await using var transport = new TestTransport { Responder = _ => null };
        await using var client = new RpcClient(transport);

        var ex = await Assert.ThrowsAsync<RpcException>(() => client.RequestRawAsync(
            DomainProtocol.Methods.Ping, null, TimeSpan.FromMilliseconds(80)));

        Assert.Equal(DomainErrorCodes.Timeout, ex.DomainCode);
        Assert.Equal(0, client.PendingCount);
    }

    [Fact]
    public async Task Cancellation_removes_the_pending_call()
    {
        await using var transport = new TestTransport { Responder = _ => null };
        await using var client = new RpcClient(transport);

        using var cts = new CancellationTokenSource(60);
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RequestRawAsync(
            DomainProtocol.Methods.Ping, null, TimeSpan.FromSeconds(5), cts.Token));

        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal(0, client.PendingCount);
    }

    [Fact]
    public async Task Dispatches_exact_and_wildcard_notifications()
    {
        await using var transport = new TestTransport();
        await using var client = new RpcClient(transport);
        await client.StartAsync();

        var exact = new TaskCompletionSource<string?>();
        var wildcard = new TaskCompletionSource<string?>();
        using var sub1 = client.On(DomainProtocol.Events.SessionFrame,
            p => exact.TrySetResult(p?.GetProperty("topic").GetString()));
        using var sub2 = client.On(DomainProtocol.Events.All,
            p => wildcard.TrySetResult(p?.GetProperty("seq").GetInt64().ToString()));

        transport.Push("""
                       {"jsonrpc":"2.0","method":"evt.session.frame","params":{"topic":"conversation/s1","seq":3,"payload":{"kind":"deltas","deltas":[]}}}
                       """);

        Assert.Equal("conversation/s1", await exact.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("3", await wildcard.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Transport_close_fails_in_flight_requests()
    {
        await using var transport = new TestTransport { Responder = _ => null };
        await using var client = new RpcClient(transport);
        await client.StartAsync();

        var pending = client.RequestRawAsync(DomainProtocol.Methods.Ping, null, TimeSpan.FromSeconds(10));
        await Task.Delay(30);
        await transport.DisposeAsync();

        var ex = await Assert.ThrowsAsync<RpcException>(() => pending);
        Assert.Equal(DomainErrorCodes.TransportClosed, ex.DomainCode);
        Assert.Equal(RpcClientState.Closed, client.State);
    }

    [Fact]
    public async Task Notify_writes_a_notification_without_id()
    {
        await using var transport = new TestTransport();
        await using var client = new RpcClient(transport);
        await client.StartAsync();

        await client.NotifyAsync("rpc.flow", ZCodeJson.SerializeToElement(new PingParams { Echo = "credit=64" }));

        var frame = JsonDocument.Parse(transport.SentFrames[0]).RootElement;
        Assert.Equal("rpc.flow", frame.GetProperty("method").GetString());
        Assert.False(frame.TryGetProperty("id", out _));
    }
}
