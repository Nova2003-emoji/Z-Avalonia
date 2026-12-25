using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// M5.2 management view models over fake services. The Rust side owns file safety; these tests
/// lock the client contract: typed DTOs, read-only protection, command wiring and the "removed
/// project" retry semantics.
/// </summary>
public sealed class ManagementTests
{
    // ── DTO / wire contract ────────────────────────────────────────────────────────────────

    [Fact]
    public void ManagementDtos_serialize_with_camel_case_names()
    {
        var json = ZCodeJson.Serialize(new McpSetEnabledParams
        {
            Name = "files",
            Enabled = false,
            ProjectPath = "/ws",
        });
        Assert.Contains("\"name\":\"files\"", json, StringComparison.Ordinal);
        Assert.Contains("\"enabled\":false", json, StringComparison.Ordinal);
        Assert.Contains("\"projectPath\":\"/ws\"", json, StringComparison.Ordinal);

        var skill = ZCodeJson.Serialize(new SkillSaveParams
        {
            SkillId = "glm:user:demo:abc",
            Name = "demo",
            Body = "body",
        });
        Assert.Contains("\"skillId\":\"glm:user:demo:abc\"", skill, StringComparison.Ordinal);
    }

    [Fact]
    public void PurgeResult_parses_skipped_and_running_counts()
    {
        var result = ZCodeJson.Deserialize<ProjectPurgeResult>(
            "{\"freedBytes\":42,\"deletedSessions\":1,\"runningSessions\":2,\"failed\":0,\"skipped\":true}");
        Assert.NotNull(result);
        Assert.True(result!.Skipped);
        Assert.Equal(2, result.RunningSessions);
        Assert.Equal(42, result.FreedBytes);
    }

    // ── MCP ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task McpViewModel_lists_saves_toggles_and_deletes()
    {
        var fake = new FakeMcpService();
        var vm = new McpViewModel(fake);
        await vm.LoadAsync();
        Assert.Single(vm.Servers);

        vm.Name = "files";
        vm.ConfigJson = "{\"command\":\"npx\",\"args\":[\"-y\"]}";
        await vm.SaveAsync();
        Assert.Equal("files", fake.LastSavedName);
        Assert.Equal(JsonValueKind.Object, fake.LastConfig?.ValueKind);
        Assert.Equal("files", vm.SelectedServer?.Name);

        await vm.ToggleAsync(vm.SelectedServer!);
        Assert.False(fake.LastEnabled);

        await vm.DeleteAsync(vm.SelectedServer!);
        Assert.Equal("files", fake.LastDeletedName);
        Assert.Single(vm.Servers);
        Assert.Equal("existing", vm.Servers[0].Name);
    }

    [Fact]
    public async Task McpViewModel_rejects_invalid_json_without_calling_hostd()
    {
        var fake = new FakeMcpService();
        var vm = new McpViewModel(fake);
        vm.Name = "broken";
        vm.ConfigJson = "{not json";
        await vm.SaveAsync();
        Assert.Null(fake.LastSavedName);
        Assert.Contains("JSON 无效", vm.StatusText, StringComparison.Ordinal);
    }

    // ── Skills ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SkillsViewModel_saves_user_skill_and_refuses_plugin_mutation()
    {
        var fake = new FakeSkillsService();
        var vm = new SkillsViewModel(fake);
        await vm.LoadAsync();
        Assert.Equal(2, vm.Skills.Count);

        var plugin = vm.Skills.First(skill => skill.ReadOnly);
        vm.SelectedSkill = plugin;
        await vm.SaveAsync();
        Assert.Null(fake.LastSaved);
        Assert.Contains("只读", vm.StatusText, StringComparison.Ordinal);

        await vm.DeleteAsync(plugin);
        Assert.Null(fake.LastDeleted);
        Assert.Contains("只读", vm.StatusText, StringComparison.Ordinal);

        var editable = vm.Skills.First(skill => !skill.ReadOnly);
        vm.SelectedSkill = editable;
        vm.Name = "demo";
        vm.Description = "描述";
        vm.Body = "正文";
        await vm.SaveAsync();
        Assert.NotNull(fake.LastSaved);
        Assert.Equal("demo", fake.LastSaved!.Name);
        Assert.Equal("user", fake.LastSaved.Scope);
    }

    // ── Subagents ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SubagentsViewModel_saves_editable_agent_and_refuses_built_in_edit()
    {
        var fake = new FakeSubagentsService();
        var vm = new SubagentsViewModel(fake);
        await vm.LoadAsync();
        Assert.Equal(2, vm.Agents.Count);

        var builtIn = vm.Agents.First(agent => agent.Scope == "built-in");
        vm.SelectedAgent = builtIn;
        await vm.SaveAsync();
        Assert.Null(fake.LastSaved);
        Assert.Contains("只读", vm.StatusText, StringComparison.Ordinal);

        var user = vm.Agents.First(agent => agent.Scope == "user");
        vm.SelectedAgent = user;
        vm.Name = "review-bot";
        vm.Description = "reviews";
        vm.ToolsText = "Read, Grep";
        await vm.SaveAsync();
        Assert.NotNull(fake.LastSaved);
        Assert.Equal("review-bot", fake.LastSaved!.Config.Name);
        Assert.Equal(2, fake.LastSaved.Config.Tools.Length);

        await vm.ToggleAsync(builtIn);
        Assert.False(fake.LastToggled);
        Assert.Equal("built-in:built-in:general-purpose", fake.LastToggledId);
    }

    [Fact]
    public async Task SubagentsViewModel_sets_built_in_model_override()
    {
        var fake = new FakeSubagentsService();
        var vm = new SubagentsViewModel(fake);
        vm.BuiltInAgentName = "general-purpose";
        vm.BuiltInProviderId = "glm";
        vm.BuiltInModelId = "glm-4.6";
        await vm.SetBuiltInModelOverrideAsync();
        Assert.NotNull(fake.LastOverride);
        Assert.Equal("general-purpose", fake.LastOverride!.AgentName);
        Assert.Equal("glm", fake.LastOverride.ModelSelection!.Value.GetProperty("providerId").GetString());
    }

    // ── Task groups ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TaskGroupViewModel_creates_renames_moves_reorders_and_deletes()
    {
        var fake = new FakeTaskGroupService();
        var vm = new TaskGroupViewModel(fake);
        await vm.LoadAsync();
        Assert.Single(vm.Groups);

        vm.NewGroupTitle = "Batch";
        await vm.CreateGroupAsync();
        Assert.Equal("Batch", fake.LastSaved?.Title);
        Assert.Equal(2, vm.Groups.Count);

        vm.SelectedGroup = vm.Groups.First(group => group.Title == "Batch");
        vm.GroupTitle = "Batch renamed";
        await vm.RenameGroupAsync();
        Assert.Equal("Batch renamed", fake.LastSaved?.Title);

        var taskEntry = vm.Entries.First(entry => entry.CanMove);
        vm.SelectedEntry = taskEntry;
        vm.SelectedGroup = vm.Groups.First(group => group.Id == fake.LastSaved!.Id);
        var selectedGroupId = vm.SelectedGroup!.Id;
        await vm.MoveSelectedTaskAsync();
        Assert.NotNull(fake.LastMove);
        Assert.Equal(selectedGroupId, fake.LastMove!.GroupId);

        vm.SelectedEntry = vm.Entries.First(entry => entry.CanMove);
        await vm.MoveSelectedTaskToRootAsync();
        Assert.Null(fake.LastMove!.GroupId);

        vm.SelectedGroup = vm.Groups.First(group => group.Id == selectedGroupId);
        await vm.MoveSelectedGroupUpAsync();
        Assert.NotNull(fake.LastReorder);

        await vm.DeleteSelectedGroupAsync();
        Assert.NotNull(fake.LastDeleted);
        Assert.Contains("任务保留", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TaskGroupViewModel_reorder_at_the_top_reports_success_without_a_write()
    {
        var fake = new FakeTaskGroupService();
        var vm = new TaskGroupViewModel(fake);
        await vm.LoadAsync();
        vm.SelectedGroup = vm.Groups.First(group => group.Title == "Default");
        // "Default" is the first root node: moving up is a no-op, but the status must still say
        // the order is settled (Windows ordering put the newly created group first, which used to
        // leave a stale status and fail the E2E assertion).
        await vm.MoveSelectedGroupUpAsync();
        Assert.Null(fake.LastReorder);
        Assert.Contains("顺序已是最前", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TaskGroupViewModel_admits_the_current_task_list()
    {
        var fake = new FakeTaskGroupService();
        var vm = new TaskGroupViewModel(fake);
        await vm.AdmitAsync([
            new TaskGroupTaskRefDto { WorkspacePath = "/ws", TaskId = "t1" },
            new TaskGroupTaskRefDto { WorkspacePath = "/ws", TaskId = "t2" },
        ]);
        Assert.NotNull(fake.LastAdmit);
        Assert.Equal(2, fake.LastAdmit!.Tasks.Length);
        Assert.Contains("已同步 2", vm.StatusText, StringComparison.Ordinal);
    }

    // ── Removed projects ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ProjectDataViewModel_restores_and_purges_removed_projects()
    {
        var projects = new FakeProjectService();
        var data = new FakeProjectDataService();
        var vm = new ProjectDataViewModel(projects, data);
        await vm.LoadRemovedAsync();
        Assert.Single(vm.RemovedProjects);

        var removed = vm.RemovedProjects[0];
        await vm.RestoreAsync(removed);
        Assert.Equal(removed.Id, data.LastRestored);
        Assert.Empty(vm.RemovedProjects);

        await vm.LoadRemovedAsync();
        data.PurgeResult = new ProjectPurgeResult { Skipped = true, RunningSessions = 1 };
        await vm.PurgeAsync(vm.RemovedProjects[0]);
        Assert.Contains("运行中", vm.StatusText, StringComparison.Ordinal);
        Assert.Single(vm.RemovedProjects);

        data.PurgeResult = new ProjectPurgeResult { Failed = 0, DeletedSessions = 3 };
        await vm.PurgeAsync(vm.RemovedProjects[0]);
        Assert.Empty(vm.RemovedProjects);
        Assert.Contains("磁盘项目文件夹保留", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectDataViewModel_removes_a_project_without_touching_the_folder()
    {
        var projects = new FakeProjectService();
        var data = new FakeProjectDataService();
        var vm = new ProjectDataViewModel(projects, data);
        var removed = await vm.RemoveProjectAsync("p1");
        Assert.True(removed);
        Assert.Equal("p1", projects.LastDeleted);
        Assert.Contains("磁盘文件夹保留", vm.StatusText, StringComparison.Ordinal);
    }

    // ── Fakes ────────────────────────────────────────────────────────────────────────────

    private sealed class FakeMcpService : IMcpService
    {
        private readonly List<McpServerDto> _servers =
        [
            new McpServerDto
            {
                Name = "existing",
                Enabled = true,
                Config = JsonDocument.Parse("{\"command\":\"x\"}").RootElement.Clone(),
            },
        ];

        public string? LastSavedName { get; private set; }
        public JsonElement? LastConfig { get; private set; }
        public string? LastDeletedName { get; private set; }
        public bool? LastEnabled { get; private set; }

        public Task<McpListResult> ListAsync(string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new McpListResult { Servers = _servers.ToArray() });

        public Task<McpListResult> SaveAsync(string name, JsonElement config, string? projectPath = null,
            string? workspacePath = null, CancellationToken ct = default)
        {
            LastSavedName = name;
            LastConfig = config;
            _servers.RemoveAll(server => server.Name == name);
            _servers.Add(new McpServerDto { Name = name, Enabled = true, Config = config });
            return Task.FromResult(new McpListResult { Servers = _servers.ToArray() });
        }

        public Task<McpListResult> DeleteAsync(string name, string? projectPath = null, string? source = null,
            string? workspacePath = null, CancellationToken ct = default)
        {
            LastDeletedName = name;
            _servers.RemoveAll(server => server.Name == name);
            return Task.FromResult(new McpListResult { Servers = _servers.ToArray() });
        }

        public Task<McpListResult> SetEnabledAsync(string name, bool enabled, string? projectPath = null,
            string? source = null, string? workspacePath = null, CancellationToken ct = default)
        {
            LastEnabled = enabled;
            var index = _servers.FindIndex(server => server.Name == name);
            if (index >= 0) _servers[index] = _servers[index] with { Enabled = enabled };
            return Task.FromResult(new McpListResult { Servers = _servers.ToArray() });
        }
    }

    private sealed class FakeSkillsService : ISkillsService
    {
        private readonly List<SkillDto> _skills =
        [
            new SkillDto
            {
                Id = "glm:user:demo:1",
                Name = "demo",
                Description = "user demo",
                Scope = "user",
                Enabled = true,
                Body = "body",
            },
            new SkillDto
            {
                Id = "glm:plugin:plugin-skill:2",
                Name = "plugin-skill",
                Description = "plugin",
                Scope = "plugin",
                ReadOnly = true,
            },
        ];

        public SkillSaveParams? LastSaved { get; private set; }
        public string? LastDeleted { get; private set; }

        public Task<SkillsListResult> ListAsync(string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new SkillsListResult { Skills = _skills.ToArray() });

        public Task<SkillReadResult> ReadAsync(string skillId, string? workspacePath = null,
            CancellationToken ct = default)
        {
            var skill = _skills.Single(candidate => candidate.Id == skillId);
            return Task.FromResult(new SkillReadResult
            {
                Id = skill.Id,
                Name = skill.Name,
                Description = skill.Description,
                Scope = skill.Scope,
                ReadOnly = skill.ReadOnly,
                Content = "---\nname: " + skill.Name + "\n---\n" + skill.Body,
            });
        }

        public Task<SkillsListResult> SaveAsync(SkillSaveParams skill, CancellationToken ct = default)
        {
            LastSaved = skill;
            return Task.FromResult(new SkillsListResult { Skills = _skills.ToArray() });
        }

        public Task<SkillsListResult> DeleteAsync(string skillId, string? workspacePath = null,
            CancellationToken ct = default)
        {
            LastDeleted = skillId;
            _skills.RemoveAll(skill => skill.Id == skillId);
            return Task.FromResult(new SkillsListResult { Skills = _skills.ToArray() });
        }

        public Task<SkillsListResult> SetEnabledAsync(string skillId, bool enabled,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new SkillsListResult { Skills = _skills.ToArray() });
    }

    private sealed class FakeSubagentsService : ISubagentsService
    {
        private readonly List<SubagentDto> _agents =
        [
            new SubagentDto
            {
                Id = "built-in:built-in:general-purpose",
                Name = "general-purpose",
                Description = "built in",
                Scope = "built-in",
                Source = "built-in",
                ReadOnly = true,
                Path = "built-in:general-purpose",
                Enabled = true,
                Tools = ["*"],
            },
            new SubagentDto
            {
                Id = "user:user:review-bot",
                Name = "review-bot",
                Description = "user",
                Scope = "user",
                Source = "user",
                Path = "agents/review-bot.md",
                Enabled = true,
            },
        ];

        public SubagentSaveParams? LastSaved { get; private set; }
        public SubagentModelOverrideParams? LastOverride { get; private set; }
        public string? LastToggledId { get; private set; }
        public bool? LastToggled { get; private set; }

        public Task<SubagentsListResult> ListAsync(string? workspacePath = null,
            CancellationToken ct = default) =>
            Task.FromResult(new SubagentsListResult { Agents = _agents.ToArray() });

        public Task<SubagentsListResult> SaveAsync(SubagentSaveParams agent,
            CancellationToken ct = default)
        {
            LastSaved = agent;
            return Task.FromResult(new SubagentsListResult { Agents = _agents.ToArray() });
        }

        public Task<SubagentsListResult> DeleteAsync(string filePath, string? agentId = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new SubagentsListResult { Agents = _agents.ToArray() });

        public Task<SubagentsListResult> SetEnabledAsync(string agentId, bool enabled,
            string? workspacePath = null, CancellationToken ct = default)
        {
            LastToggledId = agentId;
            LastToggled = enabled;
            return Task.FromResult(new SubagentsListResult { Agents = _agents.ToArray() });
        }

        public Task<SubagentsListResult> SetBuiltInModelOverrideAsync(
            SubagentModelOverrideParams model, CancellationToken ct = default)
        {
            LastOverride = model;
            return Task.FromResult(new SubagentsListResult { Agents = _agents.ToArray() });
        }
    }

    private sealed class FakeTaskGroupService : ITaskGroupService
    {
        private readonly List<TaskGroupDto> _groups = [new() { Id = "g1", Title = "Default" }];
        private readonly List<TaskGroupMemberDto> _members = [];
        private readonly List<TaskGroupOrderDto> _order =
        [
            new() { Type = "group", Key = "g1", SortOrder = 0 },
            new() { Type = "task", Key = "[\"/ws\",\"t1\"]", SortOrder = 1 },
        ];

        public TaskGroupSaveParams? LastSaved { get; private set; }
        public TaskGroupMoveParams? LastMove { get; private set; }
        public TaskGroupReorderParams? LastReorder { get; private set; }
        public string? LastDeleted { get; private set; }
        public TaskGroupAdmitParams? LastAdmit { get; private set; }

        public Task<TaskGroupStructureDto> ListAsync(CancellationToken ct = default) =>
            Task.FromResult(new TaskGroupStructureDto
            {
                Groups = _groups.ToArray(),
                Members = _members.ToArray(),
                Order = _order.ToArray(),
            });

        public Task<TaskGroupDto> SaveAsync(TaskGroupSaveParams group, CancellationToken ct = default)
        {
            LastSaved = group;
            var saved = new TaskGroupDto
            {
                Id = group.Id ?? "g" + (_groups.Count + 1),
                Title = group.Title,
            };
            var index = _groups.FindIndex(candidate => candidate.Id == saved.Id);
            if (index >= 0) _groups[index] = saved; else _groups.Add(saved);
            return Task.FromResult(saved);
        }

        public Task MoveAsync(TaskGroupMoveParams move, CancellationToken ct = default)
        {
            LastMove = move;
            return Task.CompletedTask;
        }

        public Task UngroupAsync(string groupId, CancellationToken ct = default) => Task.CompletedTask;

        public Task ReorderAsync(TaskGroupReorderParams reorder, CancellationToken ct = default)
        {
            LastReorder = reorder;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string groupId, CancellationToken ct = default)
        {
            LastDeleted = groupId;
            _groups.RemoveAll(group => group.Id == groupId);
            return Task.CompletedTask;
        }

        public Task AdmitAsync(TaskGroupAdmitParams admit, CancellationToken ct = default)
        {
            LastAdmit = admit;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeProjectService : IProjectService
    {
        public string? LastDeleted { get; private set; }

        public Task<IReadOnlyList<Project>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Project>>([]);

        public Task<Project> CreateAsync(string name, IReadOnlyList<string> roots,
            CancellationToken ct = default) =>
            Task.FromResult(new Project("p-new", name, roots.ToArray(), roots[0],
                DateTimeOffset.UtcNow, false));

        public Task<ProjectTree> GetTreeAsync(string projectId, CancellationToken ct = default) =>
            Task.FromResult(new ProjectTree(projectId, []));

        public Task DeleteAsync(string projectId, CancellationToken ct = default)
        {
            LastDeleted = projectId;
            return Task.CompletedTask;
        }

        public Task<ProjectSetIconResult> SetIconAsync(string projectId, string? icon,
            CancellationToken ct = default) =>
            Task.FromResult(new ProjectSetIconResult { ProjectId = projectId, Icon = icon });

        public Task<ProjectIconsResult> GetIconsAsync(CancellationToken ct = default) =>
            Task.FromResult(new ProjectIconsResult());
    }

    private sealed class FakeProjectDataService : IProjectDataService
    {
        public string? LastRestored { get; private set; }
        public ProjectPurgeResult PurgeResult { get; set; } = new();

        public Task<IReadOnlyList<Project>> ListDeletedAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Project>>(
            [
                new Project("p1", "Removed", ["/ws/p1"], "/ws/p1", DateTimeOffset.UtcNow, false),
            ]);

        public Task<Project> RestoreAsync(string projectId, CancellationToken ct = default)
        {
            LastRestored = projectId;
            return Task.FromResult(new Project(projectId, "Removed", ["/ws/p1"], "/ws/p1",
                DateTimeOffset.UtcNow, false));
        }

        public Task<ProjectPurgeResult> PurgeDataAsync(string projectId, CancellationToken ct = default) =>
            Task.FromResult(PurgeResult);
    }
}
