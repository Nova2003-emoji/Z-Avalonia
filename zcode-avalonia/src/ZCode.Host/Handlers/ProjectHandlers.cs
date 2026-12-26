using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers all <c>project.*</c>, <c>task.*</c>, and <c>task.group.*</c> RPC handlers
/// backed by <see cref="HostDatabase"/>, <see cref="ProjectIconStore"/>, <see cref="TaskGroupStore"/>,
/// and (for <c>project.measure</c> / <c>project.purgeData</c>) <see cref="AgentSupervisor"/>.
/// </summary>
public sealed class ProjectHandlers
{
    private static readonly TimeSpan MeasureTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PurgeTimeout = TimeSpan.FromSeconds(180);

    private readonly HostDatabase _db;
    private readonly ProjectIconStore _icons;
    private readonly TaskGroupStore _taskGroups;
    private readonly WorkspaceResolver _workspace;
    private readonly IHostEventSink _events;
    private readonly ZCodePaths? _paths;
    private readonly AgentSupervisor? _supervisor;

    public ProjectHandlers(
        HostDatabase db,
        ProjectIconStore icons,
        TaskGroupStore taskGroups,
        WorkspaceResolver workspace,
        IHostEventSink events,
        ZCodePaths? paths = null,
        AgentSupervisor? supervisor = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _icons = icons ?? throw new ArgumentNullException(nameof(icons));
        _taskGroups = taskGroups ?? throw new ArgumentNullException(nameof(taskGroups));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _paths = paths;
        _supervisor = supervisor;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        // project.*
        dispatcher.Register(DomainProtocol.Methods.ProjectList, HandleProjectList);
        dispatcher.Register(DomainProtocol.Methods.ProjectSetIcon, HandleProjectSetIcon);
        dispatcher.Register(DomainProtocol.Methods.ProjectGetIcons, HandleProjectGetIcons);
        dispatcher.Register(DomainProtocol.Methods.ProjectTree, HandleProjectTree);
        dispatcher.Register(DomainProtocol.Methods.ProjectCreate, HandleProjectSave);
        dispatcher.Register(DomainProtocol.Methods.ProjectUpdate, HandleProjectSave);
        dispatcher.Register(DomainProtocol.Methods.ProjectDelete, HandleProjectDelete);
        dispatcher.Register("project.reorder", HandleProjectReorder);
        dispatcher.Register(DomainProtocol.Methods.ProjectListDeleted, HandleProjectListDeleted);
        dispatcher.Register(DomainProtocol.Methods.ProjectRestore, HandleProjectRestore);
        if (_supervisor is not null && _paths is not null)
        {
            dispatcher.Register(DomainProtocol.Methods.ProjectMeasure, HandleProjectMeasure);
            dispatcher.Register(DomainProtocol.Methods.ProjectPurgeData, HandleProjectPurgeData);
        }

        // task.*
        dispatcher.Register(DomainProtocol.Methods.TaskList, HandleTaskList);
        dispatcher.Register("task.get", HandleTaskGet);
        dispatcher.Register("task.meta", HandleTaskMeta);
        dispatcher.Register("task.move", HandleTaskMove);
        dispatcher.Register(DomainProtocol.Methods.TaskArchive, HandleTaskArchive);
        dispatcher.Register(DomainProtocol.Methods.TaskDelete, HandleTaskDelete);

        // task.group.*
        dispatcher.Register(DomainProtocol.Methods.TaskGroupList, HandleTaskGroupList);
        dispatcher.Register(DomainProtocol.Methods.TaskGroupSave, HandleTaskGroupSave);
        dispatcher.Register(DomainProtocol.Methods.TaskGroupMove, HandleTaskGroupMove);
        dispatcher.Register(DomainProtocol.Methods.TaskGroupUngroup, HandleTaskGroupUngroup);
        dispatcher.Register(DomainProtocol.Methods.TaskGroupReorder, HandleTaskGroupReorder);
        dispatcher.Register(DomainProtocol.Methods.TaskGroupDelete, HandleTaskGroupDelete);
        dispatcher.Register(DomainProtocol.Methods.TaskGroupAdmit, HandleTaskGroupAdmit);
    }

    // ── project.* ───────────────────────────────────────────────────────────────────────────────

    private ValueTask<byte[]> HandleProjectList(JsonElement? p, CancellationToken ct)
    {
        bool includeDeleted = HostDatabase.GetBool(p, "includeDeleted") ?? false;
        var projects = ReadProjectsWithSynthesisAndIcons(includeDeleted);
        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("projects");
            w.WriteStartArray();
            foreach (var proj in projects)
                HostDatabase.WriteProjectJson(w, proj);
            w.WriteEndArray();
            w.WriteNumber("revision", 0);
        });
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleProjectSetIcon(JsonElement? p, CancellationToken ct)
    {
        var projectId = HostDatabase.GetTrimmedString(p, "projectId")
            ?? HostDatabase.GetTrimmedString(p, "id")
            ?? throw HostRpcException.InvalidParams("projectId is required");

        string? icon = null;
        if (p is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty("icon", out var iconElem)
            && iconElem.ValueKind == JsonValueKind.String)
        {
            icon = iconElem.GetString();
        }

        var saved = _icons.SetIcon(projectId, icon);
        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteString("projectId", projectId);
            if (saved is not null) w.WriteString("icon", saved);
            else w.WriteNull("icon");
        });
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleProjectGetIcons(JsonElement? p, CancellationToken ct)
    {
        var all = _icons.ReadAll();
        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("icons");
            w.WriteStartArray();
            foreach (var (id, icon) in all)
            {
                w.WriteStartObject();
                w.WriteString("projectId", id);
                w.WriteString("icon", icon);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleProjectTree(JsonElement? p, CancellationToken ct)
    {
        bool includeDeleted = HostDatabase.GetBool(p, "includeDeleted") ?? false;
        bool includeDeletedTasks = HostDatabase.GetBool(p, "includeDeletedTasks") ?? false;

        var projects = ReadProjectsWithSynthesisAndIcons(includeDeleted);
        var allTasks = _db.ReadTasks(includeDeleted: includeDeletedTasks);
        var liveTasks = allTasks.Where(t => !t.Deleted).ToList();
        var deletedTasks = includeDeletedTasks ? allTasks.Where(t => t.Deleted).ToList() : null;

        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("projects");
            w.WriteStartArray();
            foreach (var proj in projects)
                HostDatabase.WriteProjectJson(w, proj);
            w.WriteEndArray();

            w.WritePropertyName("tasks");
            w.WriteStartArray();
            foreach (var t in liveTasks)
                HostDatabase.WriteTaskMetaJson(w, t);
            w.WriteEndArray();

            w.WriteNumber("revision", 0);

            if (deletedTasks is not null)
            {
                w.WritePropertyName("deletedTasks");
                w.WriteStartArray();
                foreach (var t in deletedTasks)
                    HostDatabase.WriteTaskMetaJson(w, t);
                w.WriteEndArray();
            }
        });
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleProjectSave(JsonElement? p, CancellationToken ct)
    {
        var saved = _db.SaveProject(p);
        var primaryRoot = saved.Roots.FirstOrDefault(r => r.IsPrimary)?.RootPath
            ?? (saved.Roots.Count > 0 ? saved.Roots[0].RootPath : null);
        if (!string.IsNullOrWhiteSpace(primaryRoot))
            _workspace.OnProjectRootChanged(saved.Id, primaryRoot);
        _events.EmitTaskIndex("projects");
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
            HostDatabase.WriteProjectJson(w, saved);
        return ValueTask.FromResult(buffer.WrittenSpan.ToArray());
    }

    private ValueTask<byte[]> HandleProjectDelete(JsonElement? p, CancellationToken ct)
    {
        var projectId = HostDatabase.GetTrimmedString(p, "projectId")
            ?? HostDatabase.GetTrimmedString(p, "id")
            ?? throw HostRpcException.InvalidParams("projectId is required");

        _db.DeleteProject(projectId);
        _events.EmitTaskIndex("projects");
        var bytes = InProcessHostDispatcher.WriteJsonObject(w => w.WriteString("deleted", projectId));
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleProjectReorder(JsonElement? p, CancellationToken ct)
    {
        var ids = new List<string>();
        if (p is { ValueKind: JsonValueKind.Object } obj)
        {
            JsonElement arr;
            if (obj.TryGetProperty("projectIds", out var pids) && pids.ValueKind == JsonValueKind.Array)
                arr = pids;
            else if (obj.TryGetProperty("ids", out var bare) && bare.ValueKind == JsonValueKind.Array)
                arr = bare;
            else
                arr = default;

            if (arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var s = item.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(s)) ids.Add(s);
                    }
                }
            }
        }

        var projects = _db.ReorderProjects(ids);
        if (ids.Count > 0)
            _events.EmitTaskIndex("projects");

        var icons = _icons.ReadAll();
        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("projects");
            w.WriteStartArray();
            foreach (var proj in projects)
            {
                var withIcon = icons.TryGetValue(proj.Id, out var ic) ? proj with { Icon = ic } : proj;
                HostDatabase.WriteProjectJson(w, withIcon);
            }
            w.WriteEndArray();
            w.WriteNumber("revision", 0);
        });
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleProjectListDeleted(JsonElement? p, CancellationToken ct)
    {
        var deleted = _db.ReadProjects(includeDeleted: true).Where(x => x.Deleted).ToList();
        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("projects");
            w.WriteStartArray();
            foreach (var proj in deleted)
                HostDatabase.WriteProjectJson(w, proj);
            w.WriteEndArray();
            w.WriteNumber("revision", 0);
        });
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleProjectRestore(JsonElement? p, CancellationToken ct)
    {
        var projectId = HostDatabase.GetTrimmedString(p, "projectId")
            ?? HostDatabase.GetTrimmedString(p, "id")
            ?? throw HostRpcException.InvalidParams("projectId is required");

        var restored = _db.RestoreProject(projectId);
        _events.EmitTaskIndex("projects");
        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("project");
            HostDatabase.WriteProjectJson(w, restored);
            w.WriteNumber("revision", 0);
        });
        return ValueTask.FromResult(bytes);
    }

    // ── task.* ──────────────────────────────────────────────────────────────────────────────────

    private ValueTask<byte[]> HandleTaskList(JsonElement? p, CancellationToken ct)
    {
        bool includeArchived = HostDatabase.GetBool(p, "includeArchived") ?? false;
        bool includeDeleted = HostDatabase.GetBool(p, "includeDeleted") ?? false;
        long rawLimit = HostDatabase.GetInt64(p, "limit") ?? 100;
        int limit = (int)Math.Clamp(rawLimit, 1, 500);
        string? projectId = HostDatabase.GetTrimmedString(p, "projectId");

        int offset = 0;
        var cursorStr = HostDatabase.GetTrimmedString(p, "cursor") ?? HostDatabase.GetTrimmedString(p, "offset");
        if (cursorStr is not null && int.TryParse(cursorStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
            offset = parsed;

        var tasks = _db.ReadTasks(includeDeleted);
        var filtered = tasks.Where(t =>
            (includeArchived || !t.Archived)
            && (projectId is null || string.Equals(t.ProjectId, projectId, StringComparison.Ordinal)))
            .OrderByDescending(t => t.UpdatedAt)
            .ToList();

        int total = filtered.Count;
        var page = filtered.Skip(offset).Take(limit).ToList();
        string? nextCursor = (offset + page.Count < total)
            ? (offset + page.Count).ToString(CultureInfo.InvariantCulture)
            : null;

        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("items");
            w.WriteStartArray();
            foreach (var t in page)
                HostDatabase.WriteTaskMetaJson(w, t);
            w.WriteEndArray();
            w.WriteNumber("total", total);
            if (nextCursor is not null) w.WriteString("nextCursor", nextCursor);
            else w.WriteNull("nextCursor");
            w.WriteNumber("revision", 0);
        });
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleTaskGet(JsonElement? p, CancellationToken ct)
    {
        var taskId = HostDatabase.GetTrimmedString(p, "taskId")
            ?? throw HostRpcException.InvalidParams("taskId is required");
        var task = _db.GetTaskMeta(taskId)
            ?? throw HostRpcException.InvalidParams($"task.not-found: {taskId}");

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
            HostDatabase.WriteTaskMetaJson(w, task);
        return ValueTask.FromResult(buffer.WrittenSpan.ToArray());
    }

    private ValueTask<byte[]> HandleTaskMeta(JsonElement? p, CancellationToken ct)
    {
        var taskId = HostDatabase.GetTrimmedString(p, "taskId")
            ?? throw HostRpcException.InvalidParams("taskId is required");
        var task = _db.GetTaskMeta(taskId)
            ?? throw HostRpcException.InvalidParams($"task.not-found: {taskId}");

        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteString("taskId", task.TaskId);
            w.WriteString("title", task.Title);
            if (task.ProjectId is not null) w.WriteString("projectId", task.ProjectId);
            else w.WriteNull("projectId");
            w.WriteString("phase", task.Status);
            w.WriteNull("lastOutcome");
            w.WriteNumber("updatedAt", task.UpdatedAt);
            w.WriteBoolean("pinned", task.Pinned);
            w.WriteBoolean("archived", task.Archived);
        });
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleTaskMove(JsonElement? p, CancellationToken ct)
    {
        var updated = _db.MoveTask(p);
        if (!string.IsNullOrWhiteSpace(updated.WorkspacePath))
            _workspace.BindSession(updated.TaskId, updated.WorkspacePath, updated.ProjectId);
        _events.EmitTaskIndex("tasks");
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
            HostDatabase.WriteTaskMetaJson(w, updated);
        return ValueTask.FromResult(buffer.WrittenSpan.ToArray());
    }

    private ValueTask<byte[]> HandleTaskArchive(JsonElement? p, CancellationToken ct)
    {
        bool archived = HostDatabase.GetBool(p, "archived") ?? true;
        var updated = _db.MutateTask(archived ? "archiveTask" : "unarchiveTask", p);
        _events.EmitTaskIndex("tasks");
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
            HostDatabase.WriteTaskMetaJson(w, updated);
        return ValueTask.FromResult(buffer.WrittenSpan.ToArray());
    }

    private ValueTask<byte[]> HandleTaskDelete(JsonElement? p, CancellationToken ct)
    {
        var updated = _db.MutateTask("deleteTask", p);
        _events.EmitTaskIndex("tasks");
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
            HostDatabase.WriteTaskMetaJson(w, updated);
        return ValueTask.FromResult(buffer.WrittenSpan.ToArray());
    }

    // ── task.group.* ────────────────────────────────────────────────────────────────────────────

    private ValueTask<byte[]> HandleTaskGroupList(JsonElement? p, CancellationToken ct) =>
        ValueTask.FromResult(_taskGroups.ReadStructureJson());

    private ValueTask<byte[]> HandleTaskGroupSave(JsonElement? p, CancellationToken ct)
    {
        var result = _taskGroups.SaveGroup(p);
        _events.EmitTaskIndex("task-groups");
        return ValueTask.FromResult(result);
    }

    private ValueTask<byte[]> HandleTaskGroupMove(JsonElement? p, CancellationToken ct)
    {
        var result = _taskGroups.Move(p);
        _events.EmitTaskIndex("task-groups");
        return ValueTask.FromResult(result);
    }

    private ValueTask<byte[]> HandleTaskGroupUngroup(JsonElement? p, CancellationToken ct)
    {
        var groupId = HostDatabase.GetTrimmedString(p, "groupId")
            ?? HostDatabase.GetTrimmedString(p, "id")
            ?? throw HostRpcException.InvalidParams("groupId is required");
        var result = _taskGroups.Ungroup(groupId);
        _events.EmitTaskIndex("task-groups");
        return ValueTask.FromResult(result);
    }

    private ValueTask<byte[]> HandleTaskGroupReorder(JsonElement? p, CancellationToken ct)
    {
        var result = _taskGroups.Reorder(p);
        _events.EmitTaskIndex("task-groups");
        return ValueTask.FromResult(result);
    }

    private ValueTask<byte[]> HandleTaskGroupDelete(JsonElement? p, CancellationToken ct)
    {
        var groupId = HostDatabase.GetTrimmedString(p, "groupId")
            ?? HostDatabase.GetTrimmedString(p, "id")
            ?? string.Empty;
        bool deleteTasks = HostDatabase.GetBool(p, "deleteTasks") ?? false;
        var result = _taskGroups.DeleteGroup(groupId, deleteTasks);
        _events.EmitTaskIndex("task-groups");
        return ValueTask.FromResult(result);
    }

    private ValueTask<byte[]> HandleTaskGroupAdmit(JsonElement? p, CancellationToken ct)
    {
        var result = _taskGroups.Admit(p);
        _events.EmitTaskIndex("task-groups");
        return ValueTask.FromResult(result);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    private List<ProjectRecord> ReadProjectsWithSynthesisAndIcons(bool includeDeleted)
    {
        var projects = _db.ReadProjects(includeDeleted);
        var launchWs = _workspace.LaunchWorkspace;

        bool hasLaunchProject = projects.Any(proj =>
            !proj.Deleted && proj.Roots.Any(r => ZCodePaths.SamePath(r.RootPath, launchWs)));

        if (!hasLaunchProject && !string.IsNullOrWhiteSpace(launchWs))
        {
            var now = HostDatabase.NowMs();
            var name = Path.GetFileName(launchWs.TrimEnd('/', '\\'));
            if (string.IsNullOrWhiteSpace(name)) name = launchWs;
            projects.Add(new ProjectRecord(
                Id: $"host-local-{Math.Abs(StringComparer.Ordinal.GetHashCode(launchWs)):x}",
                HostId: "local",
                Name: name,
                NameOverridden: false,
                Position: projects.Count,
                Pinned: false,
                Deleted: false,
                CreatedAt: now,
                UpdatedAt: now,
                Roots: [new ProjectRootRecord(launchWs, 0, true)],
                PrimaryRootStatus: Directory.Exists(launchWs) ? "available" : "missing"));
        }

        var icons = _icons.ReadAll();
        if (icons.Count == 0) return projects;

        for (int i = 0; i < projects.Count; i++)
        {
            if (icons.TryGetValue(projects[i].Id, out var icon))
            {
                projects[i] = projects[i] with { Icon = icon };
            }
        }
        return projects;
    }

    // ── project.measure & project.purgeData (Phase 3) ───────────────────────────────────────────

    private async ValueTask<byte[]> HandleProjectMeasure(JsonElement? p, CancellationToken ct)
    {
        var ids = ReadStringArray(p, "ids");
        if (ids.Count == 0) ids = ReadStringArray(p, "projectIds");
        if (ids.Count == 0)
            throw HostRpcException.InvalidParams("ids (non-empty string array) is required");

        var allProjects = _db.ReadProjects(includeDeleted: true);
        var projectMap = allProjects.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var refsByProject = new Dictionary<string, List<TaskRefRecord>>(StringComparer.Ordinal);
        foreach (var proj in allProjects)
            refsByProject[proj.Id] = _db.ProjectTaskRefs(proj.Id);

        var targetSet = new HashSet<string>(ids, StringComparer.Ordinal);
        var deletableDirsByProject = ComputeDeletableDirectories(allProjects, refsByProject, targetSet);

        var allSessionIds = new JsonArray();
        var allDirs = new JsonArray();
        var seenSessions = new HashSet<string>(StringComparer.Ordinal);
        var seenDirs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var id in ids)
        {
            if (refsByProject.TryGetValue(id, out var refs))
            {
                foreach (var r in refs)
                {
                    if (seenSessions.Add(r.TaskId))
                        allSessionIds.Add((JsonNode)JsonValue.Create(r.TaskId)!);
                }
            }
            if (deletableDirsByProject.TryGetValue(id, out var dirs))
            {
                foreach (var d in dirs)
                {
                    if (seenDirs.Add(d))
                        allDirs.Add((JsonNode)new JsonObject { ["workspacePath"] = d });
                }
            }
        }

        var sessionBytesMap = new Dictionary<string, long>(StringComparer.Ordinal);
        var memoryBytesMap = new Dictionary<string, long>(StringComparer.Ordinal);

        if (allSessionIds.Count > 0 || allDirs.Count > 0)
        {
            var agent = await _supervisor!.EnsureAsync(_workspace.LaunchWorkspace, ct).ConfigureAwait(false);
            var res = await agent.RequestAsync("v4/storage/sessionData/measure", new JsonObject
            {
                ["sessionIds"] = allSessionIds,
                ["directories"] = allDirs,
            }, MeasureTimeout, ct).ConfigureAwait(false);

            if (res?["sessions"] is JsonArray sessArr)
            {
                foreach (var s in sessArr)
                {
                    if (s is not JsonObject sObj) continue;
                    var sid = V4ProtocolTranslator.FindString(sObj, "sessionId");
                    if (sid is not null && CasCommandRunner.TryGetInt64(sObj["bytes"], out var b))
                        sessionBytesMap[sid] = b;
                }
            }
            if (res?["directories"] is JsonArray dirArr)
            {
                foreach (var d in dirArr)
                {
                    if (d is not JsonObject dObj) continue;
                    var wp = V4ProtocolTranslator.FindString(dObj, "workspacePath");
                    if (wp is not null && CasCommandRunner.TryGetInt64(dObj["bytes"], out var b))
                        memoryBytesMap[ZCodePaths.Normalize(wp)] = b;
                }
            }
        }

        var outProjects = new JsonArray();
        foreach (var id in ids)
        {
            var refs = refsByProject.TryGetValue(id, out var rList) ? rList : [];
            var dirs = deletableDirsByProject.TryGetValue(id, out var dList) ? dList : [];
            long sessBytes = 0;
            foreach (var r in refs)
                if (sessionBytesMap.TryGetValue(r.TaskId, out var sb)) sessBytes += sb;

            long memBytes = 0;
            long cpBytes = 0;
            foreach (var d in dirs)
            {
                if (memoryBytesMap.TryGetValue(ZCodePaths.Normalize(d), out var mb)) memBytes += mb;
                cpBytes += MeasureCheckpointDirBytes(_paths!, d);
            }

            outProjects.Add((JsonNode)new JsonObject
            {
                ["id"] = id,
                ["sessions"] = refs.Count,
                ["sessionBytes"] = sessBytes,
                ["memoryBytes"] = memBytes,
                ["checkpointBytes"] = cpBytes,
            });
        }

        return ModelHandlers.SerializeNode(new JsonObject { ["projects"] = outProjects });
    }

    private async ValueTask<byte[]> HandleProjectPurgeData(JsonElement? p, CancellationToken ct)
    {
        var projectId = HostDatabase.GetTrimmedString(p, "projectId")
            ?? HostDatabase.GetTrimmedString(p, "id")
            ?? throw HostRpcException.InvalidParams("projectId is required");

        var project = _db.GetProject(projectId)
            ?? throw HostRpcException.InvalidParams($"project.not-found: {projectId}");
        if (!project.Deleted)
            throw HostRpcException.InvalidParams($"project.data-requires-removed: {projectId}");

        // Live-session guard: check active agent sessions matching projectId or project roots
        var liveAgent = _supervisor!.Current();
        if (liveAgent is not null)
        {
            int running = await CountRunningSessionsForProjectAsync(liveAgent, project, ct).ConfigureAwait(false);
            if (running > 0)
            {
                return ModelHandlers.SerializeNode(new JsonObject
                {
                    ["freedBytes"] = 0,
                    ["deletedSessions"] = 0,
                    ["runningSessions"] = running,
                    ["referencedSessions"] = 0,
                    ["failed"] = 0,
                    ["skipped"] = true,
                    ["message"] = "project data kept: a session is still running",
                });
            }
        }

        var agent = await _supervisor.EnsureAsync(_workspace.LaunchWorkspace, ct).ConfigureAwait(false);
        var tasks = _db.ProjectTaskRefs(projectId);
        long freedBytes = 0;
        int deletedSessions = 0;
        int runningSessions = 0;
        int referencedSessions = 0;
        int failed = 0;
        var deletedTaskIds = new HashSet<string>(StringComparer.Ordinal);

        if (tasks.Count > 0)
        {
            var sessIds = new JsonArray();
            foreach (var t in tasks) sessIds.Add((JsonNode)JsonValue.Create(t.TaskId)!);

            try
            {
                var res = await agent.RequestAsync("v4/storage/sessionData/purge", new JsonObject
                {
                    ["sessionIds"] = sessIds,
                    ["directories"] = new JsonArray(),
                }, PurgeTimeout, ct).ConfigureAwait(false);

                if (res?["deleted"] is JsonArray delArr)
                {
                    foreach (var item in delArr)
                    {
                        if (item is not JsonObject o) continue;
                        deletedSessions++;
                        if (CasCommandRunner.TryGetInt64(o["bytes"], out var b)) freedBytes += b;
                        var sid = V4ProtocolTranslator.FindString(o, "sessionId");
                        if (sid is not null) deletedTaskIds.Add(sid);
                    }
                }
                if (res?["kept"] is JsonArray keptArr)
                {
                    foreach (var item in keptArr)
                    {
                        if (item is not JsonObject o) continue;
                        var reason = V4ProtocolTranslator.FindString(o, "reason");
                        if (string.Equals(reason, "running", StringComparison.OrdinalIgnoreCase)) runningSessions++;
                        else if (string.Equals(reason, "referenced", StringComparison.OrdinalIgnoreCase)) referencedSessions++;
                    }
                }
                if (res?["failed"] is JsonArray failArr)
                {
                    failed += failArr.Count;
                }
            }
            catch
            {
                failed += tasks.Count;
            }
        }

        // Recompute deletable directories excluding surviving task cwds
        var allProjects = _db.ReadProjects(includeDeleted: true);
        var refsByProject = allProjects.ToDictionary(x => x.Id, x => _db.ProjectTaskRefs(x.Id), StringComparer.Ordinal);
        var survivorCwds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in tasks)
        {
            if (!deletedTaskIds.Contains(t.TaskId))
                survivorCwds.Add(ZCodePaths.Normalize(t.Cwd));
        }

        var deletableMap = ComputeDeletableDirectories(allProjects, refsByProject, [projectId]);
        var dirsToPurge = deletableMap.TryGetValue(projectId, out var rawDirs)
            ? rawDirs.Where(d => !survivorCwds.Contains(ZCodePaths.Normalize(d))).ToList()
            : [];

        if (dirsToPurge.Count > 0)
        {
            var dirArr = new JsonArray();
            foreach (var d in dirsToPurge)
                dirArr.Add((JsonNode)new JsonObject { ["workspacePath"] = d });

            try
            {
                var res = await agent.RequestAsync("v4/storage/sessionData/purge", new JsonObject
                {
                    ["sessionIds"] = new JsonArray(),
                    ["directories"] = dirArr,
                }, PurgeTimeout, ct).ConfigureAwait(false);

                if (res?["memory"] is JsonArray memArr)
                {
                    foreach (var item in memArr)
                    {
                        if (item is JsonObject o && CasCommandRunner.TryGetInt64(o["bytes"], out var b))
                            freedBytes += b;
                    }
                }
                if (res?["memoryFailed"] is JsonArray mfArr)
                    failed += mfArr.Count;
            }
            catch
            {
                failed += dirsToPurge.Count;
            }

            foreach (var d in dirsToPurge)
            {
                freedBytes += RemoveCheckpointDir(_paths!, d);
            }
        }

        if (failed == 0)
        {
            _db.PurgeTasks(tasks);
            _db.PurgeProjectIfUnreferenced(projectId);
        }
        else
        {
            _db.MarkTasksDeleted(tasks);
        }

        if (failed == 0 && runningSessions == 0)
        {
            _events.EmitTaskIndex("projects");
        }

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["freedBytes"] = freedBytes,
            ["deletedSessions"] = deletedSessions,
            ["runningSessions"] = runningSessions,
            ["referencedSessions"] = referencedSessions,
            ["failed"] = failed,
            ["skipped"] = false,
        });
    }

    private static async Task<int> CountRunningSessionsForProjectAsync(IAgentClient agent, ProjectRecord project, CancellationToken ct)
    {
        try
        {
            var res = await agent.RequestAsync("session/list", new JsonObject
            {
                ["workspace"] = CasCommandRunner.WorkspaceShape(project.Roots.FirstOrDefault()?.RootPath ?? string.Empty),
            }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

            var arr = res as JsonArray ?? res?["sessions"] as JsonArray ?? res?["result"]?["sessions"] as JsonArray;
            if (arr is null) return 0;

            int running = 0;
            foreach (var item in arr)
            {
                if (item is not JsonObject s) continue;
                var pid = V4ProtocolTranslator.FindString(s, "projectId");
                var ws = V4ProtocolTranslator.FindString(s, "workspacePath")
                    ?? V4ProtocolTranslator.FindString(s, "workspace")
                    ?? V4ProtocolTranslator.FindString(s, "cwd");

                bool matches = string.Equals(pid, project.Id, StringComparison.Ordinal)
                    || (ws is not null && project.Roots.Any(r => ZCodePaths.PathWithin(ws, r.RootPath)));
                if (!matches) continue;

                bool isRunning = (s["isRunning"] is JsonValue ir && ir.TryGetValue<bool>(out var b1) && b1)
                    || (s["running"] is JsonValue r && r.TryGetValue<bool>(out var b2) && b2);
                var st = (V4ProtocolTranslator.FindString(s, "status")
                    ?? V4ProtocolTranslator.FindString(s, "phase")
                    ?? V4ProtocolTranslator.FindString(s, "state") ?? string.Empty).ToLowerInvariant();
                if (isRunning || st is "running" or "streaming" or "working" or "busy" or "active" or "in_progress")
                    running++;
            }
            return running;
        }
        catch
        {
            return 0;
        }
    }

    private static Dictionary<string, List<string>> ComputeDeletableDirectories(
        IReadOnlyList<ProjectRecord> allProjects,
        Dictionary<string, List<TaskRefRecord>> refsByProject,
        HashSet<string> targetIds)
    {
        var protectedDirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var proj in allProjects)
        {
            if (targetIds.Contains(proj.Id)) continue;
            foreach (var r in proj.Roots)
                protectedDirs.Add(ZCodePaths.Normalize(r.RootPath));
            if (refsByProject.TryGetValue(proj.Id, out var tRefs))
            {
                foreach (var t in tRefs)
                    protectedDirs.Add(ZCodePaths.Normalize(t.Cwd));
            }
        }

        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var proj in allProjects)
        {
            if (!targetIds.Contains(proj.Id)) continue;
            var dirs = new List<string>();
            var candidates = new List<string>();
            foreach (var r in proj.Roots) candidates.Add(r.RootPath);
            if (refsByProject.TryGetValue(proj.Id, out var tRefs))
                foreach (var t in tRefs) candidates.Add(t.Cwd);

            foreach (var c in candidates)
            {
                if (string.IsNullOrWhiteSpace(c)) continue;
                var norm = ZCodePaths.Normalize(c);
                if (protectedDirs.Contains(norm) || !claimed.Add(norm))
                    continue;
                dirs.Add(c);
            }
            result[proj.Id] = dirs;
        }
        return result;
    }

    private static string CheckpointDirForWorkspace(ZCodePaths paths, string workspacePath)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workspacePath))).ToLowerInvariant();
        return Path.Combine(paths.CheckpointsDir, hash[..12]);
    }

    private static long MeasureCheckpointDirBytes(ZCodePaths paths, string workspacePath)
    {
        var dir = CheckpointDirForWorkspace(paths, workspacePath);
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var fi = new FileInfo(file);
                if (!fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    total += fi.Length;
            }
        }
        catch
        {
            // Ignore unreadable entries.
        }
        return total;
    }

    private static long RemoveCheckpointDir(ZCodePaths paths, string workspacePath)
    {
        var dir = CheckpointDirForWorkspace(paths, workspacePath);
        if (!Directory.Exists(dir)) return 0;
        long bytes = MeasureCheckpointDirBytes(paths, workspacePath);
        try { Directory.Delete(dir, recursive: true); } catch { return 0; }
        return bytes;
    }

    private static List<string> ReadStringArray(JsonElement? p, string key)
    {
        var list = new List<string>();
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prop.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s)) list.Add(s);
                }
            }
        }
        return list;
    }
}
