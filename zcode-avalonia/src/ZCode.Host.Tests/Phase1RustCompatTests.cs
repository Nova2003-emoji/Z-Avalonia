using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Rpc;

namespace ZCode.Host.Tests;

/// <summary>
/// Bidirectional compatibility gate: Rust <c>zcode-hostd</c> &lt;-&gt; C# <c>ZCode.Host</c>
/// against a completely isolated temporary <c>HOME</c> directory (never touches real <c>~/.zcode</c>).
/// Activated when <c>ZCODE_HOSTD_COMPAT_BIN</c> points to a compiled <c>zcode-hostd</c> binary.
/// </summary>
public sealed class Phase1RustCompatTests : IDisposable
{
    private readonly string _tempHome;
    private readonly string _wsRust;
    private readonly string _wsDotnet;

    public Phase1RustCompatTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), $"zcode-compat-{Guid.NewGuid():N}");
        _wsRust = Path.Combine(_tempHome, "ws-from-rust");
        _wsDotnet = Path.Combine(_tempHome, "ws-from-dotnet");
        Directory.CreateDirectory(_wsRust);
        Directory.CreateDirectory(_wsDotnet);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static string J(string s) => JsonValue.Create(s)!.ToJsonString();

    private RpcClient StartRustHostd(string hostdBin)
    {
        var spec = new HostLaunchSpec
        {
            FileName = hostdBin,
            Arguments = [$"--home={_tempHome}", $"--workspace={_wsRust}", "--no-reaper", "--no-automation"],
            WorkingDirectory = _tempHome,
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["HOME"] = _tempHome,
                ["USERPROFILE"] = _tempHome,
                ["ZCODE_HOME"] = Path.Combine(_tempHome, ".zcode"),
                ["ZCODE_LOG_STREAM"] = "stderr",
            },
        };
        var transport = new StdioHostTransport(spec, NullRpcLogger.Instance);
        return new RpcClient(transport);
    }

    [SkippableFact]
    public async Task Bidirectional_RustWriteDotnetRead_And_DotnetWriteRustRead()
    {
        var hostdBin = Environment.GetEnvironmentVariable("ZCODE_HOSTD_COMPAT_BIN");
        Skip.If(
            string.IsNullOrWhiteSpace(hostdBin) || !File.Exists(hostdBin),
            "Set ZCODE_HOSTD_COMPAT_BIN to run legacy Rust hostd compatibility tests.");

        string rustProjectId;
        string rustGroupId;

        // ── Phase A: Rust writes project, icon, task, task-group, setting, AGENTS.md ────────────
        await using (var rustRpc = StartRustHostd(hostdBin))
        {
            await rustRpc.StartAsync();
            await rustRpc.RequestRawAsync(DomainProtocol.Methods.Hello, Parse("""{"protocol":"zcode.domain/1"}"""));

            var proj = (await rustRpc.RequestRawAsync(DomainProtocol.Methods.ProjectCreate, Parse($$"""
                { "name": "RustCreated", "roots": [{{J(_wsRust)}}] }
                """)))!.Value;
            rustProjectId = proj.GetProperty("id").GetString()!;

            await rustRpc.RequestRawAsync(DomainProtocol.Methods.ProjectSetIcon, Parse($$"""
                { "projectId": {{J(rustProjectId)}}, "icon": "bolt" }
                """));

            await rustRpc.RequestRawAsync("task.move", Parse($$"""
                { "taskId": "rust-task-1", "workspacePath": {{J(_wsRust)}}, "title": "Task From Rust", "projectId": {{J(rustProjectId)}} }
                """));

            var grp = (await rustRpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupSave, Parse("""
                { "title": "Rust Group", "color": "purple" }
                """)))!.Value;
            rustGroupId = grp.GetProperty("id").GetString()!;

            await rustRpc.RequestRawAsync(DomainProtocol.Methods.SettingUpdate, Parse("""
                { "patch": { "uiLocale": "zh-CN", "compatFromRust": true } }
                """));

            await rustRpc.RequestRawAsync(DomainProtocol.Methods.SettingSaveUserInstructions, Parse("""
                { "content": "Instructions from Rust" }
                """));

            await rustRpc.RequestRawAsync(DomainProtocol.Methods.Shutdown);
        }

        // ── Phase B: C# reads everything Rust wrote, then writes new records ────────────────────
        string dotnetProjectId;
        string dotnetGroupId;
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var runtime = InProcessHostFactory.CreateRuntime(paths: paths, launchWorkspace: _wsRust);
        await using (var dotnetRpc = new RpcClient(new InProcessHostTransport(runtime.Dispatcher, runtime.EventBus)))
        {
            await dotnetRpc.StartAsync();

            var projList = (await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.ProjectList))!.Value;
            var rustProj = projList.GetProperty("projects").EnumerateArray()
                .First(p => p.GetProperty("id").GetString() == rustProjectId);
            Assert.Equal("RustCreated", rustProj.GetProperty("name").GetString());
            Assert.Equal("bolt", rustProj.GetProperty("icon").GetString());

            var rustTask = (await dotnetRpc.RequestRawAsync("task.get", Parse("""{ "taskId": "rust-task-1" }""")))!.Value;
            Assert.Equal("Task From Rust", rustTask.GetProperty("title").GetString());
            Assert.Equal(rustProjectId, rustTask.GetProperty("projectId").GetString());

            var groups = (await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupList))!.Value;
            Assert.Contains(groups.GetProperty("groups").EnumerateArray(),
                g => g.GetProperty("id").GetString() == rustGroupId && g.GetProperty("title").GetString() == "Rust Group");

            var settings = (await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.SettingGet))!.Value;
            Assert.True(settings.GetProperty("settings").GetProperty("compatFromRust").GetBoolean());

            var instr = (await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.SettingGetUserInstructions))!.Value;
            Assert.Equal("Instructions from Rust", instr.GetProperty("content").GetString());

            // Now C# writes new records
            var dnProj = (await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.ProjectCreate, Parse($$"""
                { "name": "DotnetCreated", "roots": [{{J(_wsDotnet)}}] }
                """)))!.Value;
            dotnetProjectId = dnProj.GetProperty("id").GetString()!;

            await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.ProjectSetIcon, Parse($$"""
                { "projectId": {{J(dotnetProjectId)}}, "icon": "rocket" }
                """));

            await dotnetRpc.RequestRawAsync("task.move", Parse($$"""
                { "taskId": "dotnet-task-1", "workspacePath": {{J(_wsDotnet)}}, "title": "Task From Dotnet", "projectId": {{J(dotnetProjectId)}} }
                """));

            var dnGrp = (await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupSave, Parse("""
                { "title": "Dotnet Group", "color": "blue" }
                """)))!.Value;
            dotnetGroupId = dnGrp.GetProperty("id").GetString()!;

            await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.SettingUpdate, Parse("""
                { "patch": { "compatFromDotnet": true } }
                """));

            await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.SettingSaveUserInstructions, Parse("""
                { "content": "Instructions from Dotnet" }
                """));

            // C# reorders projects (DotnetCreated before RustCreated) and moves dotnet-task-1 into Dotnet Group
            await dotnetRpc.RequestRawAsync("project.reorder", Parse($$"""
                { "projectIds": [{{J(dotnetProjectId)}}, {{J(rustProjectId)}}] }
                """));

            await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupAdmit, Parse($$"""
                { "tasks": [{ "taskId": "dotnet-task-1", "workspacePath": {{J(_wsDotnet)}}, "createdAt": 500 }] }
                """));

            await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupMove, Parse($$"""
                {
                  "node": { "type": "task", "task": { "taskId": "dotnet-task-1", "workspacePath": {{J(_wsDotnet)}} } },
                  "groupId": {{J(dotnetGroupId)}}
                }
                """));
        }

        // ── Phase C: Rust re-opens the same isolated HOME and verifies everything C# wrote ──────
        await using (var rustRpc2 = StartRustHostd(hostdBin))
        {
            await rustRpc2.StartAsync();
            await rustRpc2.RequestRawAsync(DomainProtocol.Methods.Hello, Parse("""{"protocol":"zcode.domain/1"}"""));

            var projList2 = (await rustRpc2.RequestRawAsync(DomainProtocol.Methods.ProjectList))!.Value;
            var projectsArr2 = projList2.GetProperty("projects").EnumerateArray().ToList();
            Assert.Equal(dotnetProjectId, projectsArr2[0].GetProperty("id").GetString());
            var dnProjInRust = projectsArr2.First(p => p.GetProperty("id").GetString() == dotnetProjectId);
            Assert.Equal("DotnetCreated", dnProjInRust.GetProperty("name").GetString());
            Assert.Equal("rocket", dnProjInRust.GetProperty("icon").GetString());

            var dnTaskInRust = (await rustRpc2.RequestRawAsync("task.get", Parse("""{ "taskId": "dotnet-task-1" }""")))!.Value;
            Assert.Equal("Task From Dotnet", dnTaskInRust.GetProperty("title").GetString());
            Assert.Equal(dotnetProjectId, dnTaskInRust.GetProperty("projectId").GetString());

            var groups2 = (await rustRpc2.RequestRawAsync(DomainProtocol.Methods.TaskGroupList))!.Value;
            Assert.Contains(groups2.GetProperty("groups").EnumerateArray(),
                g => g.GetProperty("id").GetString() == dotnetGroupId && g.GetProperty("title").GetString() == "Dotnet Group");
            Assert.Contains(groups2.GetProperty("members").EnumerateArray(),
                m => m.GetProperty("groupId").GetString() == dotnetGroupId && m.GetProperty("taskId").GetString() == "dotnet-task-1");

            // Soft-delete in Rust -> C# sees it in listDeleted -> C# restores -> Rust sees it active
            await rustRpc2.RequestRawAsync(DomainProtocol.Methods.ProjectDelete, Parse($$"""{ "projectId": {{J(dotnetProjectId)}} }"""));

            var settings2 = (await rustRpc2.RequestRawAsync(DomainProtocol.Methods.SettingGet))!.Value;
            Assert.True(settings2.GetProperty("settings").GetProperty("compatFromRust").GetBoolean());
            Assert.True(settings2.GetProperty("settings").GetProperty("compatFromDotnet").GetBoolean());

            var instr2 = (await rustRpc2.RequestRawAsync(DomainProtocol.Methods.SettingGetUserInstructions))!.Value;
            Assert.Equal("Instructions from Dotnet", instr2.GetProperty("content").GetString());

            await rustRpc2.RequestRawAsync(DomainProtocol.Methods.Shutdown);
        }

        // ── Phase D: C# sees Rust's soft-delete and restores it ─────────────────────────────────
        var runtime2 = InProcessHostFactory.CreateRuntime(paths: paths, launchWorkspace: _wsRust);
        await using (var dotnetRpc2 = new RpcClient(new InProcessHostTransport(runtime2.Dispatcher, runtime2.EventBus)))
        {
            await dotnetRpc2.StartAsync();
            var deleted = (await dotnetRpc2.RequestRawAsync(DomainProtocol.Methods.ProjectListDeleted))!.Value;
            Assert.Contains(deleted.GetProperty("projects").EnumerateArray(),
                p => p.GetProperty("id").GetString() == dotnetProjectId);

            var restored = (await dotnetRpc2.RequestRawAsync(DomainProtocol.Methods.ProjectRestore, Parse($$"""{ "projectId": {{J(dotnetProjectId)}} }""")))!.Value;
            Assert.False(restored.GetProperty("project").GetProperty("deleted").GetBoolean());
        }
    }
}
