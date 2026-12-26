using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Storage;
using ZCode.Rpc;

namespace ZCode.Host.Tests;

public sealed class Phase1DatabaseEdgeTests : IDisposable
{
    private readonly string _tempHome;
    private readonly string _ws1;
    private readonly string _ws2;
    private readonly string _ws3;

    public Phase1DatabaseEdgeTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), $"zcode-db-edge-{Guid.NewGuid():N}");
        _ws1 = Path.Combine(_tempHome, "ws1");
        _ws2 = Path.Combine(_tempHome, "ws2");
        _ws3 = Path.Combine(_tempHome, "ws3");
        Directory.CreateDirectory(_ws1);
        Directory.CreateDirectory(_ws2);
        Directory.CreateDirectory(_ws3);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    private (InProcessHostRuntime Runtime, RpcClient Rpc) CreateClient()
    {
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var runtime = InProcessHostFactory.CreateRuntime(paths: paths, launchWorkspace: _ws1, epoch: "edge");
        var rpc = new RpcClient(new InProcessHostTransport(runtime.Dispatcher, runtime.EventBus));
        return (runtime, rpc);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static string J(string s) => JsonValue.Create(s)!.ToJsonString();

    [Fact]
    public async Task Projects_NameDeduplicationReuseRootValidationAndSyntheticDelete()
    {
        var (_, rpc) = CreateClient();
        await using (rpc)
        {
            await rpc.StartAsync();

            var p1 = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectCreate, Parse($$"""
                { "name": "App", "roots": [{{J(_ws1)}}] }
                """)))!.Value;
            Assert.Equal("App", p1.GetProperty("name").GetString());
            var id1 = p1.GetProperty("id").GetString()!;

            var p2 = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectCreate, Parse($$"""
                { "name": "App", "roots": [{{J(_ws2)}}] }
                """)))!.Value;
            Assert.Equal("App (2)", p2.GetProperty("name").GetString());
            var id2 = p2.GetProperty("id").GetString()!;

            var p3 = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectCreate, Parse($$"""
                { "name": "App", "roots": [{{J(_ws3)}}] }
                """)))!.Value;
            Assert.Equal("App (3)", p3.GetProperty("name").GetString());

            // reuseExistingRoot returns existing project instead of creating duplicate
            var reused = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectCreate, Parse($$"""
                { "name": "Ignored", "roots": [{{J(_ws1)}}], "reuseExistingRoot": true }
                """)))!.Value;
            Assert.Equal(id1, reused.GetProperty("id").GetString());

            // Multi-root project with explicit primaryRoot + pinned preserved on update
            var updated = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectUpdate, Parse($$"""
                { "id": {{J(id1)}}, "roots": [{{J(_ws1)}}, {{J(_ws2)}}], "primaryRoot": {{J(_ws2)}}, "pinned": true }
                """)))!.Value;
            Assert.Equal(_ws2, updated.GetProperty("primaryRoot").GetString());
            Assert.True(updated.GetProperty("pinned").GetBoolean());

            var updatedAgain = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectUpdate, Parse($$"""
                { "id": {{J(id1)}}, "name": "App Renamed" }
                """)))!.Value;
            Assert.True(updatedAgain.GetProperty("pinned").GetBoolean());
            Assert.Equal("App Renamed", updatedAgain.GetProperty("name").GetString());

            // Nonexistent directory rejected
            var badDirEx = await Assert.ThrowsAsync<RpcException>(() =>
                rpc.RequestRawAsync(DomainProtocol.Methods.ProjectCreate, Parse($$"""
                    { "name": "Missing", "roots": [{{J(Path.Combine(_tempHome, "does-not-exist"))}}] }
                    """)));
            Assert.Equal(HostErrorCodes.InvalidParams, badDirEx.Code);
            Assert.Contains("project.directory-required", badDirEx.Message);

            // Deleting synthetic host-local-* is silent no-op; unknown regular id fails
            var synthDel = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectDelete, Parse("""{ "projectId": "host-local-999" }""")))!.Value;
            Assert.Equal("host-local-999", synthDel.GetProperty("deleted").GetString());

            var missingDelEx = await Assert.ThrowsAsync<RpcException>(() =>
                rpc.RequestRawAsync(DomainProtocol.Methods.ProjectDelete, Parse("""{ "projectId": "local-nonexistent" }""")));
            Assert.Equal(HostErrorCodes.StorageError, missingDelEx.Code);

            // Deleting p2 frees "App (2)" for reuse
            await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectDelete, Parse($$"""{ "projectId": {{J(id2)}} }"""));
            var p4 = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProjectCreate, Parse($$"""
                { "name": "App", "roots": [{{J(_ws2)}}] }
                """)))!.Value;
            Assert.Equal("App", p4.GetProperty("name").GetString()); // "App" was renamed to "App Renamed"
        }
    }

    [Fact]
    public void HostDatabase_TaskPurgeTriggersGuardRestoreAndReinsert()
    {
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var db = new HostDatabase(paths);

        db.UpsertTask(Parse($$"""{ "taskId": "t-guard", "workspacePath": {{J(_ws1)}}, "title": "Initial" }"""));
        db.MutateTask("archiveTask", Parse("""{ "taskId": "t-guard" }"""));

        // Insert pending purge record -> unarchive must trigger ABORT('task.permanent-deletion-pending')
        using (var conn = db.Open())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO task_purge(workspace_key, task_id, state) VALUES($wk, 't-guard', 'pending');";
            cmd.Parameters.AddWithValue("$wk", _ws1);
            cmd.ExecuteNonQuery();
        }

        var restoreEx = Assert.Throws<SqliteException>(() =>
            db.MutateTask("unarchiveTask", Parse("""{ "taskId": "t-guard" }""")));
        Assert.Contains("task.permanent-deletion-pending", restoreEx.Message);

        // Full purge writes state='deleted' -> re-inserting same (workspace_key, task_id) must trigger ABORT('task.permanently-deleted')
        db.PurgeTasks([new TaskRefRecord("t-guard", _ws1, _ws1)]);
        Assert.Null(db.GetTaskMeta("t-guard"));

        var insertEx = Assert.Throws<SqliteException>(() =>
            db.UpsertTask(Parse($$"""{ "taskId": "t-guard", "workspacePath": {{J(_ws1)}}, "title": "Resurrected" }""")));
        Assert.Contains("task.permanently-deleted", insertEx.Message);
    }

    [Fact]
    public async Task Tasks_PaginationFilteringAndTitleOverridePrecedence()
    {
        var (runtime, rpc) = CreateClient();
        await using (rpc)
        {
            await rpc.StartAsync();

            for (int i = 1; i <= 12; i++)
            {
                var pid = i % 2 == 0 ? "proj-even" : "proj-odd";
                await rpc.RequestRawAsync("task.move", Parse($$"""
                    { "taskId": "t-{{i:D2}}", "workspacePath": {{J(_ws1)}}, "title": "Task {{i}}", "projectId": {{J(pid)}} }
                    """));
            }

            // Paginate 5 at a time across 12 tasks
            var page1 = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskList, Parse("""{ "limit": 5 }""")))!.Value;
            Assert.Equal(12, page1.GetProperty("total").GetInt32());
            Assert.Equal(5, page1.GetProperty("items").GetArrayLength());
            Assert.Equal("5", page1.GetProperty("nextCursor").GetString());

            var page2 = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskList, Parse("""{ "limit": 5, "cursor": "5" }""")))!.Value;
            Assert.Equal(5, page2.GetProperty("items").GetArrayLength());
            Assert.Equal("10", page2.GetProperty("nextCursor").GetString());

            var page3 = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskList, Parse("""{ "limit": 5, "cursor": "10" }""")))!.Value;
            Assert.Equal(2, page3.GetProperty("items").GetArrayLength());
            Assert.Equal(JsonValueKind.Null, page3.GetProperty("nextCursor").ValueKind);

            // Filter by projectId
            var evenOnly = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskList, Parse("""{ "projectId": "proj-even" }""")))!.Value;
            Assert.Equal(6, evenOnly.GetProperty("total").GetInt32());

            // Rename sets title_overridden=1; subsequent archive with different title preserves renamed title
            runtime.Database.MutateTask("renameTask", Parse("""{ "taskId": "t-01", "title": "User Custom Title" }"""));
            var afterArchive = runtime.Database.MutateTask("archiveTask", Parse("""{ "taskId": "t-01", "title": "Should Not Overwrite" }"""));
            Assert.Equal("User Custom Title", afterArchive.Title);
            Assert.True(afterArchive.Archived);

            // Unsupported mutation rejected
            Assert.Throws<HostRpcException>(() => runtime.Database.MutateTask("bogusMutation", Parse("""{ "taskId": "t-01" }""")));
        }
    }

    [Fact]
    public async Task TaskGroups_AutoGroupingAnchorsReorderAndStaleGuards()
    {
        var (_, rpc) = CreateClient();
        await using (rpc)
        {
            await rpc.StartAsync();

            // Admit cron and off-peak tasks -> auto-grouped into system groups
            await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupAdmit, Parse($$"""
                {
                  "tasks": [
                    { "taskId": "cron-1", "workspacePath": {{J(_ws1)}}, "createdAt": 10, "cronAutomationId": "auto-1" },
                    { "taskId": "off-1", "workspacePath": {{J(_ws1)}}, "createdAt": 20, "offPeakTaskId": "op-1" },
                    { "taskId": "plain-1", "workspacePath": {{J(_ws1)}}, "createdAt": 30 },
                    { "taskId": "plain-2", "workspacePath": {{J(_ws1)}}, "createdAt": 40 }
                  ]
                }
                """));

            var s1 = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupList))!.Value;
            var groupIds = s1.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("id").GetString()!).ToList();
            Assert.Contains(TaskGroupStore.CronGroupId, groupIds);
            Assert.Contains(TaskGroupStore.OffPeakGroupId, groupIds);

            // Create custom group and move plain-1 and plain-2 with anchor "after"
            var gCustom = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupSave, Parse("""{ "title": "Custom", "color": "green" }""")))!.Value;
            var customId = gCustom.GetProperty("id").GetString()!;

            await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupMove, Parse($$"""
                { "node": { "type": "task", "task": { "taskId": "plain-1", "workspacePath": {{J(_ws1)}} } }, "groupId": {{J(customId)}} }
                """));
            await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupMove, Parse($$"""
                {
                  "node": { "type": "task", "task": { "taskId": "plain-2", "workspacePath": {{J(_ws1)}} } },
                  "groupId": {{J(customId)}},
                  "anchor": { "node": { "type": "task", "task": { "taskId": "plain-1", "workspacePath": {{J(_ws1)}} } }, "side": "after" }
                }
                """));

            // Reorder inside group (swap plain-2 before plain-1)
            var key1 = TaskGroupStore.FormatTaskNodeKey(_ws1, "plain-1");
            var key2 = TaskGroupStore.FormatTaskNodeKey(_ws1, "plain-2");
            await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupReorder, Parse($$"""
                { "groupId": {{J(customId)}}, "keys": [{{J(key2)}}, {{J(key1)}}] }
                """));

            // Stale reorder (missing key) rejected with TASK_GROUP_ERROR
            var staleReorder = await Assert.ThrowsAsync<RpcException>(() =>
                rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupReorder, Parse($$"""
                    { "groupId": {{J(customId)}}, "keys": [{{J(key2)}}] }
                    """)));
            Assert.Equal(HostErrorCodes.TaskGroupError, staleReorder.Code);

            // Stale sourceGroupId rejected
            var staleSource = await Assert.ThrowsAsync<RpcException>(() =>
                rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupMove, Parse($$"""
                    { "node": { "type": "task", "task": { "taskId": "plain-1", "workspacePath": {{J(_ws1)}} } }, "sourceGroupId": "wrong-group", "groupId": null }
                    """)));
            Assert.Equal(HostErrorCodes.TaskGroupError, staleSource.Code);

            // Nesting group inside group rejected
            var nestGroup = await Assert.ThrowsAsync<RpcException>(() =>
                rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupMove, Parse($$"""
                    { "node": { "type": "group", "groupId": {{J(customId)}} }, "groupId": {{J(TaskGroupStore.CronGroupId)}} }
                    """)));
            Assert.Equal(HostErrorCodes.TaskGroupError, nestGroup.Code);

            // Ungroup releases plain-2 and plain-1 back to root order
            await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupUngroup, Parse($$"""{ "groupId": {{J(customId)}} }"""));
            var s2 = (await rpc.RequestRawAsync(DomainProtocol.Methods.TaskGroupList))!.Value;
            var rootKeys = s2.GetProperty("order").EnumerateArray().Select(o => o.GetProperty("key").GetString()!).ToList();
            Assert.Contains(key2, rootKeys);
            Assert.Contains(key1, rootKeys);
            Assert.True(rootKeys.IndexOf(key2) < rootKeys.IndexOf(key1));
        }
    }

    [Fact]
    public void ProjectIconStore_ValidatesBuiltInsEmojiClearingAndCorruptEntries()
    {
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var store = new ProjectIconStore(paths);

        // Built-in icon & non-ASCII emoji accepted
        Assert.Equal("terminal", store.SetIcon("p1", "terminal"));
        Assert.Equal("🚀", store.SetIcon("p2", "🚀"));
        Assert.Equal(2, store.ReadAll().Count);

        // Clearing with null/whitespace removes entry
        Assert.Null(store.SetIcon("p1", "   "));
        Assert.Single(store.ReadAll());

        // Unknown ASCII, too long, invalid chars, bad projectId all rejected
        Assert.Throws<HostRpcException>(() => store.SetIcon("p1", "unknown-icon"));
        Assert.Throws<HostRpcException>(() => store.SetIcon("p1", "🚀🚀🚀🚀🚀🚀🚀🚀🚀"));
        Assert.Throws<HostRpcException>(() => store.SetIcon("p1", "bad<char"));
        Assert.Throws<HostRpcException>(() => store.SetIcon("bad/id", "star"));

        // Corrupt entry in project-icons.json is filtered silently on read
        File.WriteAllText(paths.ProjectIconsPath, """{"version":1,"icons":{"good":"star","bad":"not-builtin"}}""");
        var read = store.ReadAll();
        Assert.Single(read);
        Assert.Equal("star", read["good"]);
    }
}
