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
}
