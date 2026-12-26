using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using ZCode.Domain.Rpc;
using ZCode.Host.Handlers;
using ZCode.Host.Host;
using ZCode.Host.Storage;
using ZCode.Rpc;

namespace ZCode.Host.Tests;

public sealed class Phase1SystemAndSettingsEdgeTests : IDisposable
{
    private readonly string _tempHome;
    private readonly string _ws;

    public Phase1SystemAndSettingsEdgeTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), $"zcode-sys-edge-{Guid.NewGuid():N}");
        _ws = Path.Combine(_tempHome, "workspace");
        Directory.CreateDirectory(_ws);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static string J(string s) => JsonValue.Create(s)!.ToJsonString();

    [Fact]
    public async Task Settings_FallbackStripsTransportKeysAndSupportsConcurrentUpdates()
    {
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var runtime = InProcessHostFactory.CreateRuntime(paths: paths, launchWorkspace: _ws);
        await using var rpc = new RpcClient(new InProcessHostTransport(runtime.Dispatcher, runtime.EventBus));
        await rpc.StartAsync();

        // Convenience fallback without "patch" strips workspacePath and projectId
        var direct = (await rpc.RequestRawAsync(DomainProtocol.Methods.SettingUpdate, Parse($$"""
            { "workspacePath": {{J(_ws)}}, "projectId": "p1", "theme": "dark" }
            """)))!.Value;
        var s = direct.GetProperty("settings");
        Assert.Equal("dark", s.GetProperty("theme").GetString());
        Assert.False(s.TryGetProperty("workspacePath", out _));
        Assert.False(s.TryGetProperty("projectId", out _));

        // 8 concurrent updates on distinct keys must all survive without corruption
        var parallel = Enumerable.Range(0, 8).Select(i =>
            rpc.RequestRawAsync(DomainProtocol.Methods.SettingUpdate, Parse($$"""
                { "patch": { "k{{i}}": {{i}} } }
                """))).ToArray();
        await Task.WhenAll(parallel);

        var final = (await rpc.RequestRawAsync(DomainProtocol.Methods.SettingGet))!.Value.GetProperty("settings");
        for (int i = 0; i < 8; i++)
        {
            Assert.Equal(i, final.GetProperty($"k{i}").GetInt32());
        }
    }

    [Fact]
    public void WorkspaceResolver_PrecedenceAndErrors()
    {
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var db = new HostDatabase(paths);
        var projDir = Path.Combine(_tempHome, "p-dir");
        Directory.CreateDirectory(projDir);
        var proj = db.SaveProject(Parse($$"""{ "name": "P", "roots": [{{J(projDir)}}] }"""));

        var resolver = new WorkspaceResolver(db, _ws);

        // workspacePath wins over projectId
        Assert.Equal("/explicit", resolver.Resolve(Parse($$"""{ "workspacePath": "/explicit", "projectId": {{J(proj.Id)}} }""")));
        // projectId resolves primary root
        Assert.Equal(projDir, resolver.Resolve(Parse($$"""{ "projectId": {{J(proj.Id)}} }""")));
        // host-local-* resolves launch workspace
        Assert.Equal(_ws, resolver.Resolve(Parse("""{ "projectId": "host-local-123" }""")));
        // missing params falls back to launch workspace
        Assert.Equal(_ws, resolver.Resolve(null));
        // unknown projectId throws -32602 project.not-found
        var ex = Assert.Throws<HostRpcException>(() => resolver.Resolve(Parse("""{ "projectId": "missing-id" }""")));
        Assert.Equal(HostErrorCodes.InvalidParams, ex.Code);
        Assert.Contains("project.not-found", ex.Message);
    }

    [Fact]
    public void SystemHandlers_ValidatePathCoversFilesDirsAndAttacks()
    {
        var file = Path.Combine(_ws, "hello.txt");
        File.WriteAllText(file, "hi");

        Assert.Equal(Path.GetFullPath(file), SystemHandlers.ValidatePath(file, requireFile: true));
        Assert.Equal(Path.GetFullPath(_ws), SystemHandlers.ValidatePath(_ws, requireFile: false));

        // Directory rejected when requireFile=true
        var dirEx = Assert.Throws<HostRpcException>(() => SystemHandlers.ValidatePath(_ws, requireFile: true));
        Assert.Equal("system.error", dirEx.DomainCode);

        // Nonexistent path -> system.path-missing
        var missEx = Assert.Throws<HostRpcException>(() => SystemHandlers.ValidatePath(Path.Combine(_ws, "nope.txt"), requireFile: true));
        Assert.Equal("system.path-missing", missEx.DomainCode);

        // Relative path, control chars, traversal -> system.invalid-path
        Assert.Equal("system.invalid-path", Assert.Throws<HostRpcException>(() => SystemHandlers.ValidatePath("relative/path.txt", requireFile: false)).DomainCode);
        Assert.Equal("system.invalid-path", Assert.Throws<HostRpcException>(() => SystemHandlers.ValidatePath(file + "\n", requireFile: true)).DomainCode);
        Assert.Equal("system.invalid-path", Assert.Throws<HostRpcException>(() => SystemHandlers.ValidatePath(Path.Combine(_ws, "..", "x"), requireFile: false)).DomainCode);
    }

    [Fact]
    public async Task Diagnostics_RedactsAllSecretPatternsAndHandlesOversizedOrUnparsedCrashes()
    {
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var runtime = InProcessHostFactory.CreateRuntime(paths: paths, launchWorkspace: _ws);
        await using var rpc = new RpcClient(new InProcessHostTransport(runtime.Dispatcher, runtime.EventBus));
        await rpc.StartAsync();

        // Redaction unit test across key names and value heuristics
        var input = new JsonObject
        {
            ["authToken"] = "abc",
            ["my_secret"] = "def",
            ["password"] = "ghi",
            ["api_key"] = "jkl",
            ["normalPrefix"] = string.Join("-", "sk", "test", "12345"),
            ["normalBearer"] = "Bearer xyz123",
            ["normalPem"] = "-----BEGIN " + "RSA PRIVATE KEY-----\nabc",
            ["normalHex"] = "0123456789abcdef0123456789abcdef",
            ["safeField"] = "hello-world",
        };
        var redacted = (JsonObject)DiagnosticsHandlers.Redact(input)!;
        Assert.Equal("***", redacted["authToken"]!.GetValue<string>());
        Assert.Equal("***", redacted["my_secret"]!.GetValue<string>());
        Assert.Equal("***", redacted["password"]!.GetValue<string>());
        Assert.Equal("***", redacted["api_key"]!.GetValue<string>());
        Assert.Equal("***", redacted["normalPrefix"]!.GetValue<string>());
        Assert.Equal("***", redacted["normalBearer"]!.GetValue<string>());
        Assert.Equal("***", redacted["normalPem"]!.GetValue<string>());
        Assert.Equal("***", redacted["normalHex"]!.GetValue<string>());
        Assert.Equal("hello-world", redacted["safeField"]!.GetValue<string>());

        // Unparsed crash file & oversized crash file
        Directory.CreateDirectory(paths.CrashReportsDir);
        File.WriteAllText(Path.Combine(paths.CrashReportsDir, "crash-bad.json"), "not valid json");
        using (var fs = File.Create(Path.Combine(paths.CrashReportsDir, "crash-huge.json")))
        {
            fs.SetLength(DiagnosticsHandlers.MaxCrashBytes + 1024);
        }

        var listed = (await rpc.RequestRawAsync(DomainProtocol.Methods.DiagnosticsCrashes))!.Value;
        Assert.Single(listed.GetProperty("crashes").EnumerateArray());
        Assert.NotEmpty(listed.GetProperty("warnings").EnumerateArray());

        var unparsed = (await rpc.RequestRawAsync(DomainProtocol.Methods.DiagnosticsCrashes, Parse("""
            { "action": "read", "file": "crash-bad.json" }
            """)))!.Value;
        Assert.Equal("unparsed", unparsed.GetProperty("report").GetProperty("kind").GetString());

        var hugeEx = await Assert.ThrowsAsync<RpcException>(() =>
            rpc.RequestRawAsync(DomainProtocol.Methods.DiagnosticsCrashes, Parse("""
                { "action": "read", "file": "crash-huge.json" }
                """)));
        Assert.Equal(HostErrorCodes.DiagnosticsError, hugeEx.Code);
    }

    [Fact]
    public async Task Notification_RejectsBadSessionIdTypeAndRespectsUnfocusedState()
    {
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var runtime = InProcessHostFactory.CreateRuntime(paths: paths, launchWorkspace: _ws);
        await using var rpc = new RpcClient(new InProcessHostTransport(runtime.Dispatcher, runtime.EventBus));
        await rpc.StartAsync();

        await Assert.ThrowsAsync<RpcException>(() =>
            rpc.RequestRawAsync(DomainProtocol.Methods.NotificationFocus, Parse("""{ "sessionId": 123 }""")));

        await rpc.RequestRawAsync(DomainProtocol.Methods.NotificationFocus, Parse("""{ "sessionId": "s1", "focused": false }"""));
        Assert.True(runtime.Notifications.EmitTaskNotification("done", "T", "B", "t1", "s1", _ws));
    }
}
