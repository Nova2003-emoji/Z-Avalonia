using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Handlers;
using ZCode.Host.Host;
using ZCode.Rpc;

namespace ZCode.Host.Tests;

public sealed class Phase0TransportTests
{
    [Fact]
    public async Task InProcessHostTransport_HandlesHelloPingMetricsAndShutdown()
    {
        var eventBus = new HostEventBus("test-epoch");
        var dispatcher = new InProcessHostDispatcher(eventBus);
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
        var dispatcher = new InProcessHostDispatcher(eventBus);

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

        // Ping and session.interrupt MUST complete while slow write is still held on the gate
        var ping = await rpc.RequestAsync(
            DomainProtocol.Methods.Ping,
            ZCodeJson.SerializeToElement(new PingParams { Echo = "fast" }),
            ZCodeJsonContext.Default.PingResult,
            timeout: TimeSpan.FromSeconds(5));
        Assert.Equal("fast", ping.Echo);

        var stop = await rpc.RequestRawAsync(
            "session.interrupt",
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
        var dispatcher = new InProcessHostDispatcher(eventBus);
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
        var dispatcher = new InProcessHostDispatcher(eventBus);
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
        var dispatcher = new InProcessHostDispatcher(eventBus);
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

    // ═══════════════════════════════════════════════════════════════════════════════════════════
    // Batch 3: typed in-process hot-path channel (evt.pty.data / evt.pty.exit / evt.session.frame)
    // ═══════════════════════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task InProcessHostTransport_ImplementsTypedFrameTransport_AndDeliversHotEventsInFifoOrder()
    {
        var eventBus = new HostEventBus("typed-epoch");
        var dispatcher = new InProcessHostDispatcher(eventBus);
        await using var transport = new InProcessHostTransport(dispatcher, eventBus);
        Assert.IsAssignableFrom<ITypedFrameTransport>(transport);

        using var readerCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var frames = new List<TransportFrame>();
        var rpcResponseSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task ReadAsync()
        {
            await foreach (var frame in transport.ReadTypedFramesAsync(readerCts.Token))
            {
                if (!frame.IsTyped)
                {
                    rpcResponseSeen.TrySetResult();
                }

                lock (frames)
                {
                    frames.Add(frame);
                    if (frames.Count >= 6)
                    {
                        received.TrySetResult();
                        return;
                    }
                }
            }
        }

        var pump = ReadAsync();

        eventBus.EmitPtyData("pty-1", 1, "a");
        eventBus.EmitPtyData("pty-1", 2, "b");
        eventBus.EmitPtyData("pty-1", 3, "c");
        eventBus.EmitSessionFrame(
            "conversation/s-1",
            "sub-1",
            4,
            5,
            "deltas",
            new JsonObject
            {
                ["kind"] = "deltas",
                ["wireVersion"] = 3,
                ["deltas"] = new JsonArray(new JsonObject
                {
                    ["op"] = "row.delta",
                    ["rowId"] = 7,
                    ["partId"] = "p-1",
                    ["text"] = "hello",
                }),
            });
        // RPC response dispatched between the typed events: SendAsync schedules onto the ThreadPool,
        // so wait until the response actually lands in the FIFO stream before emitting the trailing exit.
        await transport.SendAsync(
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":42,"method":"host.ping","params":{"echo":"pong"}}"""),
            CancellationToken.None);
        await rpcResponseSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        eventBus.EmitPtyExit("pty-1", 0);

        await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await pump;

        TransportFrame[] got;
        lock (frames)
        {
            got = [.. frames];
        }

        // Acquire timing: the RPC ping response is already queued, so everything up to it is ordered.
        Assert.All(got.Take(3), f =>
        {
            Assert.True(f.IsTyped);
            Assert.True(f.RawJson.IsEmpty);
            Assert.NotNull(f.PtyData);
        });
        Assert.Equal([1L, 2L, 3L], got.Take(3).Select(f => f.PtyData!.Seq));
        Assert.All(got.Take(3), f => Assert.Equal("pty-1", f.PtyData!.PtyId));
        Assert.Equal(["a", "b", "c"], got.Take(3).Select(f => f.PtyData!.Data));

        // session.frame preserves order relative to the (raw) RPC response.
        var sessionIndex = Array.IndexOf(got, got.First(f => f.SessionFrame is not null));
        var responseIndex = Array.IndexOf(got, got.First(f => !f.IsTyped));
        var exitIndex = Array.IndexOf(got, got.First(f => f.PtyExit is not null));
        Assert.True(sessionIndex >= 0, "session frame not delivered");
        Assert.True(responseIndex >= 0, "rpc response not delivered");
        Assert.True(exitIndex >= 0, "pty exit not delivered");
        Assert.True(sessionIndex < responseIndex, "session frame must precede the later rpc response");
        Assert.True(exitIndex > responseIndex, "pty exit must follow the rpc response it was emitted after");

        var sessionFrame = got[sessionIndex];
        Assert.True(sessionFrame.RawJson.IsEmpty);
        Assert.Equal("typed-epoch", sessionFrame.SessionFrame!.Epoch);
        Assert.Equal("conversation/s-1", sessionFrame.SessionFrame.Topic);
        Assert.Equal("sub-1", sessionFrame.SessionFrame.SubscriptionId);
        Assert.Equal(4, sessionFrame.SessionFrame.FromSeq);
        Assert.Equal(5, sessionFrame.SessionFrame.ToSeq);
        Assert.Equal("deltas", sessionFrame.SessionFrame.Payload.Kind);
        Assert.Single(sessionFrame.SessionFrame.Payload.Deltas!);

        var exitFrame = got[exitIndex];
        Assert.True(exitFrame.RawJson.IsEmpty);
        Assert.Equal("pty-1", exitFrame.PtyExit!.PtyId);
        Assert.Equal(0, exitFrame.PtyExit.Code);

        // seq is a single monotonic counter shared by typed and raw emissions.
        var typedSeqs = got.Where(f => f.IsTyped).Select(f => f.Seq).ToArray();
        Assert.Equal([1L, 2L, 3L, 4L, 5L], typedSeqs);
    }

    [Fact]
    public async Task InProcessHostTransport_RawReadFramesAsync_AndEventBusSubscribe_StillYieldValidJsonForTypedEvents()
    {
        var eventBus = new HostEventBus("typed-raw-epoch");
        var dispatcher = new InProcessHostDispatcher(eventBus);
        await using var transport = new InProcessHostTransport(dispatcher, eventBus);

        var rawSubscriber = new List<string>();
        using var sub = eventBus.Subscribe(bytes => rawSubscriber.Add(Encoding.UTF8.GetString(bytes)));

        var seen = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        async Task ReadAsync()
        {
            await foreach (var frame in transport.ReadFramesAsync(cts.Token))
            {
                seen.Add(Encoding.UTF8.GetString(frame.Span));
                if (seen.Count >= 3) return;
            }
        }

        var pump = ReadAsync();

        eventBus.EmitPtyData("pty-raw", 9, "chunk");
        eventBus.EmitPtyExit("pty-raw", 3);
        eventBus.EmitSessionFrame(
            "conversation/s-raw",
            null,
            1,
            1,
            "snapshot",
            new JsonObject
            {
                ["kind"] = "snapshot",
                ["wireVersion"] = 3,
                ["snapshot"] = new JsonObject { ["sessionId"] = "s-raw" },
            });

        await pump.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(3, seen.Count);
        Assert.Equal(3, rawSubscriber.Count);

        // Raw IHostTransport path: typed frames are materialized back into wire JSON with epoch/seq/deliveryKind intact.
        using (var dataDoc = JsonDocument.Parse(seen[0]))
        {
            var root = dataDoc.RootElement;
            Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
            Assert.Equal("evt.pty.data", root.GetProperty("method").GetString());
            var p = root.GetProperty("params");
            Assert.Equal(1, p.GetProperty("v").GetInt32());
            Assert.Equal("typed-raw-epoch", p.GetProperty("epoch").GetString());
            Assert.Equal(1, p.GetProperty("seq").GetInt64());
            Assert.Equal("pty-raw", p.GetProperty("ptyId").GetString());
            Assert.Equal(9, p.GetProperty("chunkSeq").GetInt64());
            Assert.Equal("chunk", p.GetProperty("data").GetString());
        }

        using (var exitDoc = JsonDocument.Parse(seen[1]))
        {
            var p = exitDoc.RootElement.GetProperty("params");
            Assert.Equal("evt.pty.exit", exitDoc.RootElement.GetProperty("method").GetString());
            Assert.Equal("typed-raw-epoch", p.GetProperty("epoch").GetString());
            Assert.Equal(2, p.GetProperty("seq").GetInt64());
            Assert.Equal("pty-raw", p.GetProperty("ptyId").GetString());
            Assert.Equal(3, p.GetProperty("code").GetInt32());
        }

        using (var frameDoc = JsonDocument.Parse(seen[2]))
        {
            Assert.Equal("evt.session.frame", frameDoc.RootElement.GetProperty("method").GetString());
            var p = frameDoc.RootElement.GetProperty("params");
            Assert.Equal("typed-raw-epoch", p.GetProperty("epoch").GetString());
            Assert.Equal(3, p.GetProperty("seq").GetInt64());
            Assert.Equal("conversation/s-raw", p.GetProperty("topic").GetString());
            Assert.Equal(1, p.GetProperty("toSeq").GetInt64());
            Assert.Equal("snapshot", p.GetProperty("deliveryKind").GetString());
            Assert.Equal("snapshot", p.GetProperty("payload").GetProperty("kind").GetString());
            Assert.Equal("s-raw", p.GetProperty("payload").GetProperty("snapshot").GetProperty("sessionId").GetString());
        }

        // HostEventBus.Subscribe(Action<byte[]>) received the same wire JSON (typed frames are
        // materialized lazily per reader, so epoch/v/seq/payload equality is what matters).
        using (var seenData = JsonDocument.Parse(seen[0]))
        using (var rawData = JsonDocument.Parse(rawSubscriber[0]))
        {
            Assert.Equal(
                seenData.RootElement.GetProperty("method").GetString(),
                rawData.RootElement.GetProperty("method").GetString());
            Assert.Equal(
                seenData.RootElement.GetProperty("params").GetProperty("data").GetString(),
                rawData.RootElement.GetProperty("params").GetProperty("data").GetString());
        }

        using (var dataDoc = JsonDocument.Parse(rawSubscriber[0]))
        {
            var p = dataDoc.RootElement.GetProperty("params");
            Assert.Equal("typed-raw-epoch", p.GetProperty("epoch").GetString());
            Assert.Equal(1, p.GetProperty("seq").GetInt64());
        }
    }

    [Fact]
    public async Task V4TransportTranslator_SessionFrame_TypedAndRawWirePayloadsCarryIdenticalDeltas()
    {
        var eventBus = new HostEventBus("translator-epoch");
        var dispatcher = new InProcessHostDispatcher(eventBus);
        // The translator only needs the supervisor/notification sink for unrelated paths; this test
        // exercises the frame translation that feeds EmitSessionFrame.
        var supervisor = new AgentSupervisor(
            new ThrowingAgentFactory(), eventBus, new AgentSupervisorOptions { EnableReaper = false });
        await using var supervisorLifetime = supervisor;
        var translator = new V4ProtocolTranslator(supervisor, eventBus, new NotificationHandlers(eventBus));
        await using var transport = new InProcessHostTransport(dispatcher, eventBus);

        var typed = new List<SessionFrameParams>();
        var raw = new List<JsonElement>();
        var got = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var typedSub = eventBus.SubscribeUnified(frame =>
        {
            if (frame.SessionFrame is not { } f) return;
            lock (typed) typed.Add(f);
            got.TrySetResult();
        });
        using var rawSub = eventBus.Subscribe(bytes =>
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.GetProperty("method").GetString() != DomainProtocol.Events.SessionFrame) return;
            lock (raw) raw.Add(doc.RootElement.GetProperty("params").Clone());
        });

        var frame = new JsonObject
        {
            ["topic"] = "conversation/s-v4",
            ["subscriptionId"] = "sub-v4",
            ["fromSeq"] = null,
            ["toSeq"] = null,
            ["payload"] = new JsonObject
            {
                ["kind"] = "deltas",
                ["wireVersion"] = 3,
                ["deltas"] = new JsonArray(new JsonObject
                {
                    ["op"] = "row.delta",
                    ["rowId"] = 5,
                    ["partId"] = "p-5",
                    ["text"] = "streamed",
                }),
            },
        };
        translator.HandleNotification(null!, new AgentNotification("v4/conversation/frame", frame));

        await got.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(typed);
        Assert.Single(raw);

        var typedFrame = typed[0];
        Assert.NotNull(typedFrame.Payload.Deltas);
        var typedDelta = Assert.Single(typedFrame.Payload.Deltas!);

        var rawConfig = new JsonDocumentOptions { AllowDuplicateProperties = true };
        using var rawDoc = JsonDocument.Parse(raw[0].GetRawText(), rawConfig);
        var rawDelta = rawDoc.RootElement.GetProperty("payload").GetProperty("deltas")[0];
        Assert.Equal("row.delta", typedDelta.Op);
        Assert.Equal(5, typedDelta.RowId);
        Assert.Equal(5, rawDelta.GetProperty("rowId").GetInt64());
        Assert.Equal("streamed", rawDelta.GetProperty("text").GetString());
        Assert.Equal(rawDoc.RootElement.GetProperty("epoch").GetString(), typedFrame.Epoch);
        Assert.Equal(rawDoc.RootElement.GetProperty("seq").GetInt64(), typedFrame.Seq);
    }

    [Fact]
    public async Task RpcClient_TypedTransport_WithRawObservers_DeliversExactlyOnce_AndNotifiesBeforeTypedHandler()
    {
        var eventBus = new HostEventBus("once-epoch");
        var dispatcher = new InProcessHostDispatcher(eventBus);
        await using var transport = new InProcessHostTransport(dispatcher, eventBus);
        await using var rpc = new RpcClient(transport);

        var order = new List<string>();
        var typedDataCount = 0;
        var typedExitCount = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        rpc.Notification += (method, _) =>
        {
            lock (order) order.Add($"notification:{method}");
        };
        using var rawSub = rpc.On(DomainProtocol.Events.PtyData, _ =>
        {
            lock (order) order.Add("raw:evt.pty.data");
        });
        using var dataSub = rpc.OnPtyData(_ =>
        {
            Interlocked.Increment(ref typedDataCount);
            lock (order) order.Add("typed:evt.pty.data");
        });
        using var exitSub = rpc.OnPtyExit(_ =>
        {
            Interlocked.Increment(ref typedExitCount);
            lock (order) order.Add("typed:evt.pty.exit");
            done.TrySetResult();
        });

        await rpc.StartAsync();
        eventBus.EmitPtyData("pty-once", 1, "hello");
        eventBus.EmitPtyExit("pty-once", 0);

        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref typedDataCount));
        Assert.Equal(1, Volatile.Read(ref typedExitCount));
        lock (order)
        {
            Assert.Equal(
                ["notification:evt.pty.data", "raw:evt.pty.data", "typed:evt.pty.data", "notification:evt.pty.exit", "typed:evt.pty.exit"],
                order);
        }
    }

    private sealed class ThrowingAgentFactory : IAgentFactory
    {
        public Task<IAgentClient> SpawnAsync(string workspacePath, CancellationToken ct = default) =>
            throw new InvalidOperationException("no agent expected");
    }
}
