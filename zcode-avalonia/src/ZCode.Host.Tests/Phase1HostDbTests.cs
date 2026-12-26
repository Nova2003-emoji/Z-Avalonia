using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using ZCode.Domain.Rpc;
using ZCode.Host.Handlers;
using ZCode.Host.Host;
using ZCode.Host.Storage;
using ZCode.Rpc;

namespace ZCode.Host.Tests;

public sealed class Phase1HostDbTests : IDisposable
{
    private readonly string _tempHome;
    private readonly string _wsA;
    private readonly string _wsB;

    public Phase1HostDbTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), $"zcode-p1-{Guid.NewGuid():N}");
        _wsA = Path.Combine(_tempHome, "proj-alpha");
        _wsB = Path.Combine(_tempHome, "proj-beta");
        Directory.CreateDirectory(_wsA);
        Directory.CreateDirectory(_wsB);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    private (InProcessHostRuntime Runtime, RpcClient Rpc) CreateClient()
    {
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var runtime = InProcessHostFactory.CreateRuntime(paths: paths, launchWorkspace: _wsA, epoch: "p1-test");
        var transport = new InProcessHostTransport(runtime.Dispatcher, runtime.EventBus);
        var rpc = new RpcClient(transport);
        return (runtime, rpc);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static string J(string s) => JsonValue.Create(s)!.ToJsonString();

    [Fact]
    public async Task Projects_CrudIconsReorderDeleteRestore()
    {
        var (_, rpc) = CreateClient();
        await using (rpc)
        {
            await rpc.StartAsync();

            var createdA = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectCreate, Parse($$"""
                { "name": "Alpha", "roots": [{{J(_wsA)}}] }
                """)))!.Value;
            var idA = createdA.GetProperty("id").GetString()!;
            Assert.Equal("Alpha", createdA.GetProperty("name").GetString());
            Assert.Equal("available", createdA.GetProperty("primaryRootStatus").GetString());

            var createdB = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectCreate, Parse($$"""
                { "name": "Beta", "roots": [{{J(_wsB)}}] }
                """)))!.Value;
            var idB = createdB.GetProperty("id").GetString()!;

            // Set icon & read icons
            var setIcon = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectSetIcon, Parse($$"""
                { "projectId": {{J(idA)}}, "icon": "rocket" }
                """)))!.Value;
            Assert.Equal("rocket", setIcon.GetProperty("icon").GetString());

            var list = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectList))!.Value;
            var projects = list.GetProperty("projects");
            Assert.Equal(2, projects.GetArrayLength());
            Assert.Equal("rocket", projects[0].GetProperty("icon").GetString());

            // Reorder Beta before Alpha
            var reordered = (await rpc.RequestRawAsync("project.reorder", Parse($$"""
                { "projectIds": [{{J(idB)}}, {{J(idA)}}] }
                """)))!.Value;
            Assert.Equal(idB, reordered.GetProperty("projects")[0].GetProperty("id").GetString());

            // Soft delete & listDeleted & restore
            await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectDelete, Parse($$"""{ "projectId": {{J(idB)}} }"""));
            var deletedList = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectListDeleted))!.Value;
            Assert.Single(deletedList.GetProperty("projects").EnumerateArray());
            Assert.Equal(idB, deletedList.GetProperty("projects")[0].GetProperty("id").GetString());

            var restored = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectRestore, Parse($$"""{ "projectId": {{J(idB)}} }""")))!.Value;
            Assert.False(restored.GetProperty("project").GetProperty("deleted").GetBoolean());
        }
    }

    [Fact]
    public async Task TasksAndTaskGroups_FullLifecycle()
    {
        var (_, rpc) = CreateClient();
        await using (rpc)
        {
            await rpc.StartAsync();

            var proj = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectCreate, Parse($$"""
                { "name": "Alpha", "roots": [{{J(_wsA)}}] }
                """)))!.Value;
            var projId = proj.GetProperty("id").GetString()!;

            // Move creates task row and attaches projectId
            var moved = (await rpc.RequestRawAsync("task.move", Parse($$"""
                { "taskId": "task-1", "workspacePath": {{J(_wsA)}}, "title": "First Task", "projectId": {{J(projId)}} }
                """)))!.Value;
            Assert.Equal("First Task", moved.GetProperty("title").GetString());
            Assert.Equal(projId, moved.GetProperty("projectId").GetString());

            // Archive / unarchive
            var archived = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskArchive, Parse("""{ "taskId": "task-1", "archived": true }""")))!.Value;
            Assert.True(archived.GetProperty("archived").GetBoolean());

            var activeList = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskList, Parse("""{ "includeArchived": false }""")))!.Value;
            Assert.Equal(0, activeList.GetProperty("total").GetInt32());

            var withArchived = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskList, Parse("""{ "includeArchived": true }""")))!.Value;
            Assert.Equal(1, withArchived.GetProperty("total").GetInt32());

            // Task groups: save -> admit -> move -> ungroup -> deleteTasks rejected
            var grp = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupSave, Parse("""{ "title": "Sprint 1", "color": "blue" }""")))!.Value;
            var grpId = grp.GetProperty("id").GetString()!;

            await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupAdmit, Parse($$"""
                { "tasks": [{ "taskId": "task-1", "workspacePath": {{J(_wsA)}}, "createdAt": 100 }] }
                """));

            await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupMove, Parse($$"""
                {
                  "node": { "type": "task", "task": { "taskId": "task-1", "workspacePath": {{J(_wsA)}} } },
                  "groupId": {{J(grpId)}}
                }
                """));

            var structAfterMove = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupList))!.Value;
            Assert.Single(structAfterMove.GetProperty("groups").EnumerateArray());
            Assert.Single(structAfterMove.GetProperty("members").EnumerateArray());

            // deleteTasks: true must be rejected
            await Assert.ThrowsAsync<RpcException>(() =>
                rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupDelete, Parse($$"""{ "groupId": {{J(grpId)}}, "deleteTasks": true }""")));

            // Delete group ungroups members without deleting tasks
            var delGrp = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupDelete, Parse($$"""{ "groupId": {{J(grpId)}} }""")))!.Value;
            Assert.Equal(grpId, delGrp.GetProperty("deleted").GetString());

            var structAfterDel = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupList))!.Value;
            Assert.Empty(structAfterDel.GetProperty("groups").EnumerateArray());
            Assert.Empty(structAfterDel.GetProperty("members").EnumerateArray());
        }
    }

    [Fact]
    public async Task Settings_DeepMergeCorruptGuardAndUserInstructions()
    {
        var (runtime, rpc) = CreateClient();
        await using (rpc)
        {
            await rpc.StartAsync();

            var upd1 = (await rpc.RequestRawAsync(DomainProtocol.Methods.SettingUpdate, Parse("""
                { "patch": { "uiLocale": "zh-CN", "nested": { "a": 1, "b": 2 } } }
                """)))!.Value;
            Assert.Equal("zh-CN", upd1.GetProperty("settings").GetProperty("uiLocale").GetString());

            var upd2 = (await rpc.RequestRawAsync(DomainProtocol.Methods.SettingUpdate, Parse("""
                { "patch": { "nested": { "b": 99, "c": 3 } } }
                """)))!.Value;
            var nested = upd2.GetProperty("settings").GetProperty("nested");
            Assert.Equal(1, nested.GetProperty("a").GetInt32());
            Assert.Equal(99, nested.GetProperty("b").GetInt32());
            Assert.Equal(3, nested.GetProperty("c").GetInt32());

            // User instructions roundtrip
            var before = (await rpc.RequestRawAsync(DomainProtocol.Methods.SettingGetUserInstructions))!.Value;
            Assert.False(before.GetProperty("exists").GetBoolean());

            var saved = (await rpc.RequestRawAsync(DomainProtocol.Methods.SettingSaveUserInstructions, Parse("""
                { "content": "# Rules\nAlways test." }
                """)))!.Value;
            Assert.True(saved.GetProperty("exists").GetBoolean());
            Assert.Contains("Always test.", saved.GetProperty("content").GetString());

            // Corrupt setting.json must fail with storage error instead of overwriting
            File.WriteAllText(runtime.Paths.SettingsPath, "{ invalid json");
            var ex = await Assert.ThrowsAsync<RpcException>(() =>
                rpc.RequestRawAsync(DomainProtocol.Methods.SettingUpdate, Parse("""{ "patch": { "uiLocale": "en-US" } }""")));
            Assert.Equal(HostErrorCodes.StorageError, ex.Code);
            Assert.Contains("settings.unreadable", ex.Message);
        }
    }

    [Fact]
    public async Task NotificationSystemAndDiagnostics_BehaveCorrectly()
    {
        var (runtime, rpc) = CreateClient();
        await using (rpc)
        {
            await rpc.StartAsync();

            // Notification focus suppresses focused session, allows unfocused
            var focus = (await rpc.RequestRawAsync(DomainProtocol.Methods.NotificationFocus, Parse("""
                { "sessionId": "sess-1", "focused": true }
                """)))!.Value;
            Assert.True(focus.GetProperty("ok").GetBoolean());
            Assert.False(runtime.Notifications.EmitTaskNotification("done", "t", "b", "t1", "sess-1", _wsA));
            Assert.True(runtime.Notifications.EmitTaskNotification("done", "t", "b", "t2", "sess-2", _wsA));
            // Throttled within 10s
            Assert.False(runtime.Notifications.EmitTaskNotification("done", "t", "b", "t2", "sess-2", _wsA));

            // System editors returns valid schema
            var editors = (await rpc.RequestRawAsync(DomainProtocol.Methods.SystemEditors))!.Value;
            Assert.Equal(JsonValueKind.Array, editors.GetProperty("editors").ValueKind);
            Assert.False(string.IsNullOrEmpty(editors.GetProperty("platform").GetString()));

            // ValidatePath rejects traversal and directory for openInEditor
            Assert.Throws<HostRpcException>(() => SystemHandlers.ValidatePath(Path.Combine(_wsA, "..", "etc"), requireFile: true));
            Assert.Throws<HostRpcException>(() => SystemHandlers.ValidatePath(_wsA, requireFile: true));

            // Diagnostics crashes & exportLogs with redaction + home scrubbing
            Directory.CreateDirectory(runtime.Paths.CrashReportsDir);
            File.WriteAllText(
                Path.Combine(runtime.Paths.CrashReportsDir, "crash-1000-1-test.json"),
                """{"kind":"panic","time":"2026-01-01T00:00:00Z","message":"boom"}""");

            await rpc.RequestRawAsync(DomainProtocol.Methods.SettingUpdate, Parse($$"""
                { "patch": { "apiKey": "demo-secret-val", "note": {{J(_wsA)}} } }
                """));

            var crashes = (await rpc.RequestRawAsync(DomainProtocol.Methods.DiagnosticsCrashes))!.Value;
            Assert.Single(crashes.GetProperty("crashes").EnumerateArray());

            var readCrash = (await rpc.RequestRawAsync(DomainProtocol.Methods.DiagnosticsCrashes, Parse("""
                { "action": "read", "file": "crash-1000-1-test.json" }
                """)))!.Value;
            Assert.Equal("panic", readCrash.GetProperty("report").GetProperty("kind").GetString());

            // Traversal rejected
            await Assert.ThrowsAsync<RpcException>(() =>
                rpc.RequestRawAsync(DomainProtocol.Methods.DiagnosticsCrashes, Parse("""{ "action": "read", "file": "../setting.json" }""")));

            var exported = (await rpc.RequestRawAsync(DomainProtocol.Methods.DiagnosticsExportLogs))!.Value;
            var exportPath = exported.GetProperty("path").GetString()!;
            Assert.True(File.Exists(exportPath));
            var exportContent = File.ReadAllText(exportPath);
            Assert.DoesNotContain("demo-secret-val", exportContent);
            Assert.Contains("\"***\"", exportContent);
            Assert.DoesNotContain(_tempHome, exportContent);
        }
    }

    [Fact]
    public void Runtime_Sqlite_Version_Is_Patched_At_Least_3_50_2()
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sqlite_version()";
        var raw = (string)cmd.ExecuteScalar()!;
        Assert.True(Version.TryParse(raw, out var version), $"Unparseable sqlite_version(): {raw}");
        Assert.True(version >= new Version(3, 50, 2), $"Expected SQLite >= 3.50.2, got {raw}");
    }
}
