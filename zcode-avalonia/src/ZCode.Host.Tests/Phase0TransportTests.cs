using System.Text.Json;
using Xunit;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Rpc;

namespace ZCode.Host.Tests;

public sealed class Phase0TransportTests
{
    [Fact]
    public async Task InProcessHostTransport_HandlesHelloPingMetricsAndShutdown()
    {
        var eventBus = new HostEventBus("test-epoch");
        var dispatcher = new InProcessHostDispatcher(eventBus, InProcessDomainFilter.All);
        await using var transport = new InProcessHostTransport(dispatcher, eventBus);
        await using var rpc = new RpcClient(transport);
        await rpc.StartAsync();

        var shutdownEvents = new List<JsonElement>();
        using var sub = rpc.On(DomainProtocol.Events.HostShutdown, p =>
        {
            if (p is { } elem) shutdownEvents.Add(elem.Clone());
        });

        var hello = await rpc.RequestAsync(
            DomainProtocol.Methods.Hello,
            ZCodeJson.SerializeToElement(new HelloParams()),
            ZCodeJsonContext.Default.HelloResult);
        Assert.Equal(DomainProtocol.Name, hello.Protocol);
        Assert.Equal(Environment.ProcessId, hello.Pid);
        Assert.Contains("project.icons", hello.Capabilities);
        Assert.Equal(53, hello.Capabilities.Length);

        var ping = await rpc.RequestAsync(
            DomainProtocol.Methods.Ping,
            ZCodeJson.SerializeToElement(new PingParams { Echo = "hi" }),
            ZCodeJsonContext.Default.PingResult);
        Assert.True(ping.Pong);
        Assert.Equal("hi", ping.Echo);
        Assert.True(ping.ServerTimeMs > 0);

        var metricsJson = await rpc.RequestRawAsync(DomainProtocol.Methods.Metrics);
        Assert.NotNull(metricsJson);
        Assert.Equal(Environment.ProcessId, metricsJson.Value.GetProperty("hostd").GetProperty("pid").GetInt32());

        var ack = await rpc.RequestAsync(
            DomainProtocol.Methods.Shutdown,
            ZCodeJson.SerializeToElement(new ShutdownParams { Reason = "test" }),
            ZCodeJsonContext.Default.AckResult);
        Assert.True(ack.Ok);
        Assert.True(dispatcher.ShutdownRequested);
    }

    [Fact]
    public async Task HybridHostTransport_RoutesEnabledDomainsInProcessAndForwardsRest()
    {
        var fallbackBus = new HostEventBus("fallback-epoch");
        var fallbackDispatcher = new InProcessHostDispatcher(fallbackBus, InProcessDomainFilter.All);
        fallbackDispatcher.Register("fallback.echo", (_, _) =>
        {
            var bytes = InProcessHostDispatcher.WriteJsonObject(w => w.WriteString("source", "fallback"));
            return ValueTask.FromResult(bytes);
        });
        await using var fallbackTransport = new InProcessHostTransport(fallbackDispatcher, fallbackBus);

        var inprocBus = new HostEventBus("inproc-epoch");
        var inprocDispatcher = new InProcessHostDispatcher(inprocBus, InProcessDomainFilter.Parse("project,setting"));
        inprocDispatcher.Register("project.list", (_, _) =>
        {
            var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
            {
                w.WriteString("source", "inproc");
                w.WritePropertyName("projects");
                w.WriteStartArray();
                w.WriteEndArray();
                w.WriteNumber("revision", 0);
            });
            return ValueTask.FromResult(bytes);
        });

        await using var hybrid = new HybridHostTransport(inprocDispatcher, inprocBus, fallbackTransport);
        await using var rpc = new RpcClient(hybrid);
        await rpc.StartAsync();

        // project.list is enabled in-process
        var projJson = await rpc.RequestRawAsync("project.list");
        Assert.NotNull(projJson);
        Assert.Equal("inproc", projJson.Value.GetProperty("source").GetString());

        // fallback.echo is not in project/setting -> forwarded to fallback
        var fbJson = await rpc.RequestRawAsync("fallback.echo");
        Assert.NotNull(fbJson);
        Assert.Equal("fallback", fbJson.Value.GetProperty("source").GetString());

        // host.ping is not in project/setting -> forwarded to fallback
        var pingJson = await rpc.RequestRawAsync(DomainProtocol.Methods.Ping);
        Assert.NotNull(pingJson);
        Assert.Equal("fallback-epoch", pingJson.Value.GetProperty("epoch").GetString());
    }

    [Fact]
    public void DomainFilter_ParsesAllNoneAndCsv()
    {
        Assert.True(InProcessDomainFilter.Parse(null).IsEmpty);
        Assert.True(InProcessDomainFilter.Parse("").IsEmpty);
        Assert.True(InProcessDomainFilter.Parse("none").IsEmpty);
        Assert.True(InProcessDomainFilter.Parse("all").IsAll);
        Assert.True(InProcessDomainFilter.Parse("*").IsAll);

        var f = InProcessDomainFilter.Parse("project, setting, task.group");
        Assert.True(f.Allows("project.list"));
        Assert.True(f.Allows("setting.get"));
        Assert.True(f.Allows("task.list"));
        Assert.False(f.Allows("git.status"));
    }

    [Fact]
    public void ZCodePaths_MatchesRustLayoutAndDiscoveryPrecedence()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"zcode-paths-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new ZCodePaths(homeDir: tempRoot, zcodeHomeOverride: Path.Combine(tempRoot, "custom-zcode"));
            Assert.Equal(Path.Combine(tempRoot, ".zcode", "v2", "tasks-index.sqlite"), paths.TasksIndexDbPath);
            Assert.Equal(Path.Combine(tempRoot, ".zcode", "v2", "setting.json"), paths.SettingsPath);
            Assert.Equal(Path.Combine(tempRoot, "custom-zcode", "project-icons.json"), paths.ProjectIconsPath);

            // Bundled agent beside exe takes precedence over releases
            var exeDir = Path.Combine(tempRoot, "app-bin");
            var agentDir = Path.Combine(exeDir, "agent");
            Directory.CreateDirectory(agentDir);
            var nativeName = OperatingSystem.IsWindows() ? "zcode-agent.exe" : "zcode-agent";
            var bundledPath = Path.Combine(agentDir, nativeName);
            File.WriteAllText(bundledPath, "stub");

            var releaseRuntime = Path.Combine(tempRoot, ".zcode", "server", "releases", "1.0.0", "runtime");
            Directory.CreateDirectory(releaseRuntime);
            File.WriteAllText(Path.Combine(releaseRuntime, "zcode.cjs"), "// stub");

            var discovered = paths.DiscoverAgent(exeDir);
            Assert.NotNull(discovered);
            Assert.Equal(Path.GetFullPath(bundledPath), discovered.EntryPath);
            Assert.Equal(AgentEntryKind.NativeExe, discovered.Kind);

            // Without bundled agent, discovers newest zcode.cjs under releases
            var emptyExeDir = Path.Combine(tempRoot, "empty-bin");
            Directory.CreateDirectory(emptyExeDir);
            var fallback = paths.DiscoverAgent(emptyExeDir);
            Assert.NotNull(fallback);
            Assert.EndsWith("zcode.cjs", fallback.EntryPath, StringComparison.Ordinal);
            Assert.Equal(AgentEntryKind.NodeBundle, fallback.Kind);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PathUtils_SamePathAndPathWithin()
    {
        Assert.True(ZCodePaths.SamePath("/tmp/foo/", "/tmp/foo"));
        Assert.True(ZCodePaths.PathWithin("/tmp/foo/bar", "/tmp/foo"));
        Assert.False(ZCodePaths.PathWithin("/tmp/foobar", "/tmp/foo"));
        Assert.Equal("C:/Users/demo", ZCodePaths.Normalize(@"\\?\C:\Users\demo"));
    }

    [Fact]
    public async Task InProcessHostTransport_TimedOutQueuedWriteIsNeverInvokedAndPingIsNotBlocked()
    {
        var eventBus = new HostEventBus("p0-2-epoch");
        var dispatcher = new InProcessHostDispatcher(eventBus, InProcessDomainFilter.All);

        var slowEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int secondWriteInvocations = 0;

        dispatcher.Register(DomainProtocol.Methods.SessionSend, async (p, ct) =>
        {
            var text = p?.GetProperty("text").GetString();
            if (text == "slow")
            {
                slowEntered.TrySetResult();
                await slowGate.Task.WaitAsync(ct);
            }
            else if (text == "queued-timeout")
            {
                Interlocked.Increment(ref secondWriteInvocations);
            }
            return InProcessHostDispatcher.WriteJsonObject(w => w.WriteBoolean("ok", true));
        });

        dispatcher.Register(DomainProtocol.Methods.SessionInterrupt, (_, _) =>
            ValueTask.FromResult(InProcessHostDispatcher.WriteJsonObject(w => w.WriteBoolean("stopped", true))));

        await using var transport = new InProcessHostTransport(dispatcher, eventBus);
        await using var rpc = new RpcClient(transport);
        await rpc.StartAsync();

        var slowTask = rpc.RequestRawAsync(
            DomainProtocol.Methods.SessionSend,
            JsonDocument.Parse("{\"sessionId\":\"s-1\",\"text\":\"slow\"}").RootElement.Clone(),
            timeout: TimeSpan.FromSeconds(15));

        await slowEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Ping and session.stop MUST complete while slow write is still held on the gate
        var ping = await rpc.RequestAsync(
            DomainProtocol.Methods.Ping,
            ZCodeJson.SerializeToElement(new PingParams { Echo = "fast" }),
            ZCodeJsonContext.Default.PingResult,
            timeout: TimeSpan.FromSeconds(5));
        Assert.Equal("fast", ping.Echo);

        var stop = await rpc.RequestRawAsync(
            "session.stop",
            JsonDocument.Parse("{\"sessionId\":\"s-1\"}").RootElement.Clone(),
            timeout: TimeSpan.FromSeconds(5));
        Assert.True(stop!.Value.GetProperty("stopped").GetBoolean());

        // Same-session write queued behind slowTask with short timeout must time out AND never invoke handler
        var timeoutEx = await Assert.ThrowsAsync<RpcException>(() => rpc.RequestRawAsync(
            DomainProtocol.Methods.SessionSend,
            JsonDocument.Parse("{\"sessionId\":\"s-1\",\"text\":\"queued-timeout\"}").RootElement.Clone(),
            timeout: TimeSpan.FromMilliseconds(150)));
        Assert.Equal(DomainErrorCodes.Timeout, timeoutEx.DomainCode);

        // Release slow gate and wait for slowTask + brief settle
        slowGate.TrySetResult();
        await slowTask.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        Assert.Equal(0, Volatile.Read(ref secondWriteInvocations));
    }

    [Fact]
    public async Task InProcessHostTransport_PreservesFifoOrderForSameSessionWrites()
    {
        var eventBus = new HostEventBus("fifo-epoch");
        var dispatcher = new InProcessHostDispatcher(eventBus, InProcessDomainFilter.All);
        var order = new List<int>();
        var gate = new object();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        dispatcher.Register(DomainProtocol.Methods.SessionSend, async (p, ct) =>
        {
            var idx = p!.Value.GetProperty("idx").GetInt32();
            if (idx == 1)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
            }
            lock (gate) { order.Add(idx); }
            return InProcessHostDispatcher.WriteJsonObject(w => w.WriteNumber("idx", idx));
        });

        await using var transport = new InProcessHostTransport(dispatcher, eventBus);
        await using var rpc = new RpcClient(transport);
        await rpc.StartAsync();

        var t1 = rpc.RequestRawAsync(DomainProtocol.Methods.SessionSend, JsonDocument.Parse("{\"sessionId\":\"s-fifo\",\"idx\":1}").RootElement.Clone(), TimeSpan.FromSeconds(5));
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var t2 = rpc.RequestRawAsync(DomainProtocol.Methods.SessionSend, JsonDocument.Parse("{\"sessionId\":\"s-fifo\",\"idx\":2}").RootElement.Clone(), TimeSpan.FromSeconds(5));
        var t3 = rpc.RequestRawAsync(DomainProtocol.Methods.SessionSend, JsonDocument.Parse("{\"sessionId\":\"s-fifo\",\"idx\":3}").RootElement.Clone(), TimeSpan.FromSeconds(5));
        await Task.Delay(40);
        releaseFirst.TrySetResult();

        await Task.WhenAll(t1, t2, t3).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal([1, 2, 3], order);
        Assert.Equal(0, transport.ActiveSessionQueueCount);
    }

    [Fact]
    public async Task InProcessHostTransport_ColdQueueBurstPreservesStrictFifoAndAllowsCrossSessionParallelism()
    {
        var eventBus = new HostEventBus("cold-fifo-epoch");
        var dispatcher = new InProcessHostDispatcher(eventBus, InProcessDomainFilter.All);
        var recorded = new System.Collections.Concurrent.ConcurrentQueue<int>();

        var sessABlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessARelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        dispatcher.Register(DomainProtocol.Methods.SessionSend, async (p, ct) =>
        {
            var sid = p!.Value.GetProperty("sessionId").GetString();
            if (sid == "cross-a")
            {
                sessABlocked.TrySetResult();
                await sessARelease.Task.WaitAsync(ct);
                return InProcessHostDispatcher.WriteJsonObject(w => w.WriteString("sid", "cross-a"));
            }
            if (sid == "cross-b")
            {
                return InProcessHostDispatcher.WriteJsonObject(w => w.WriteString("sid", "cross-b"));
            }

            recorded.Enqueue(p.Value.GetProperty("idx").GetInt32());
            return InProcessHostDispatcher.WriteJsonObject(w => w.WriteBoolean("ok", true));
        });

        await using var transport = new InProcessHostTransport(dispatcher, eventBus);
        await using var rpc = new RpcClient(transport);
        await rpc.StartAsync();

        // 1) 100 consecutive cold-queue 3-write bursts on the same session must have 0 out-of-order batches
        var frames = Enumerable.Range(1, 3)
            .Select(i => JsonDocument.Parse($"{{\"sessionId\":\"burst\",\"idx\":{i}}}").RootElement.Clone())
            .ToArray();

        for (int round = 0; round < 100; round++)
        {
            while (recorded.TryDequeue(out _)) { }
            var batch = new Task[3];
            for (int i = 0; i < 3; i++)
                batch[i] = rpc.RequestRawAsync(DomainProtocol.Methods.SessionSend, frames[i], timeout: TimeSpan.FromSeconds(5));
            await Task.WhenAll(batch);
            Assert.Equal([1, 2, 3], recorded.ToArray());
        }

        // 2) Cross-session write (cross-b) completes while cross-a is blocked on its gate
        var taskA = rpc.RequestRawAsync(
            DomainProtocol.Methods.SessionSend,
            JsonDocument.Parse("{\"sessionId\":\"cross-a\"}").RootElement.Clone(),
            timeout: TimeSpan.FromSeconds(5));
        await sessABlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var resB = await rpc.RequestRawAsync(
            DomainProtocol.Methods.SessionSend,
            JsonDocument.Parse("{\"sessionId\":\"cross-b\"}").RootElement.Clone(),
            timeout: TimeSpan.FromSeconds(5));
        Assert.Equal("cross-b", resB!.Value.GetProperty("sid").GetString());

        sessARelease.TrySetResult();
        await taskA.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, transport.ActiveSessionQueueCount);
    }

    [Fact]
    public async Task InProcessHostTransport_CallerCancelVsTimeoutAndDisposeFailCleanly()
    {
        var eventBus = new HostEventBus("cancel-epoch");
        var dispatcher = new InProcessHostDispatcher(eventBus, InProcessDomainFilter.All);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        dispatcher.Register("test.block", async (_, ct) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                handlerCancelled.TrySetResult();
                throw;
            }
            return InProcessHostDispatcher.WriteJsonObject(w => w.WriteBoolean("ok", true));
        });

        await using (var transport = new InProcessHostTransport(dispatcher, eventBus))
        await using (var rpc = new RpcClient(transport))
        {
            await rpc.StartAsync();

            // Caller cancellation -> OperationCanceledException + cancels handler ct
            using var cts = new CancellationTokenSource();
            var cancelTask = rpc.RequestRawAsync("test.block", null, TimeSpan.FromSeconds(5), cts.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cts.Cancel();

            var oce = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTask);
            Assert.Equal(cts.Token, oce.CancellationToken);
            await handlerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Transport dispose while request is in-flight -> TransportClosed with zero hangs
            var inFlight = rpc.RequestRawAsync("test.block", null, TimeSpan.FromSeconds(10));
            await Task.Delay(30);
            await transport.DisposeAsync();
            var closedEx = await Assert.ThrowsAsync<RpcException>(() => inFlight.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(DomainErrorCodes.TransportClosed, closedEx.DomainCode);
        }
    }
}
