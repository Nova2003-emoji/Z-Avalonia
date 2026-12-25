using ZCode.Domain.Models;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

/// <summary>Programmable task service: the sidebar refresh logic without RPC.</summary>
internal sealed class FakeTaskService : ITaskService
{
    public List<TaskItem> Items { get; } = [];

    public long Revision { get; set; } = 1;

    public int ListCalls { get; private set; }

    public event Action<TaskIndexChanged>? IndexChanged;

    public Task<TaskPage> ListAsync(string? projectId = null, string? cursor = null, int limit = 50,
        CancellationToken ct = default)
    {
        ListCalls++;
        int offset = int.TryParse(cursor, out var parsed) ? parsed : 0;
        var page = Items.Skip(offset).Take(limit).ToArray();
        var next = offset + page.Length < Items.Count ? (offset + page.Length).ToString() : null;
        return Task.FromResult(new TaskPage(page, next, Revision));
    }

    public List<string> DeletedIds { get; } = [];
    public List<string> ArchivedIds { get; } = [];

    public Task DeleteAsync(string taskId, string? workspacePath = null, CancellationToken ct = default)
    {
        DeletedIds.Add(taskId);
        Items.RemoveAll(t => t.TaskId == taskId);
        return Task.CompletedTask;
    }

    public Task ArchiveAsync(string taskId, bool archived = true, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArchivedIds.Add(taskId);
        return Task.CompletedTask;
    }

    public void RaiseIndex(params string[] changedTaskIds) =>
        IndexChanged?.Invoke(new TaskIndexChanged(Revision, changedTaskIds));

    public void Dispose()
    {
    }

    public static TaskItem MakeTask(string id, string title, string projectId = "proj-1") =>
        new(id, projectId, title, "running", "ok", DateTimeOffset.UtcNow, false, false);
}

public sealed class SidebarEventTests
{
    [Fact]
    public async Task Refresh_reconciles_added_removed_and_renamed_tasks_in_place()
    {
        var service = new FakeTaskService();
        service.Items.AddRange([
            FakeTaskService.MakeTask("t1", "任务一"),
            FakeTaskService.MakeTask("t2", "任务二"),
            FakeTaskService.MakeTask("t3", "任务三"),
        ]);

        var tasks = new TaskListViewModel(service);
        await tasks.LoadAsync("proj-1");
        Assert.Equal(3, tasks.Items.Count);

        var second = tasks.Items[1];

        // Host-side change: t2 renamed, t1 removed (archived/deleted), t4 created.
        service.Items.Clear();
        service.Items.AddRange([
            FakeTaskService.MakeTask("t2", "任务二（已重命名）"),
            FakeTaskService.MakeTask("t3", "任务三"),
            FakeTaskService.MakeTask("t4", "新任务"),
        ]);
        service.Revision = 2;

        await tasks.RefreshAsync();

        Assert.Equal(3, tasks.Items.Count);
        Assert.Equal(["t2", "t3", "t4"], tasks.Items.Select(item => item.TaskId));
        Assert.Same(second, tasks.Items[0]); // resident VM objects are reconciled, not recreated
        Assert.Equal("任务二（已重命名）", tasks.Items[0].Title);
        Assert.Equal("3 项", tasks.CountLabel);
    }

    [Fact]
    public async Task Title_event_updates_the_matching_task_row()
    {
        var service = new FakeTaskService();
        service.Items.AddRange([
            FakeTaskService.MakeTask("sess_1", "旧标题"),
            FakeTaskService.MakeTask("sess_2", "其他"),
        ]);

        var tasks = new TaskListViewModel(service);
        await tasks.LoadAsync(null);

        tasks.ApplyTitle("sess_1", "新标题");
        Assert.Equal("新标题", tasks.Items[0].Title);
        Assert.Equal("其他", tasks.Items[1].Title);

        // Unknown ids are ignored.
        tasks.ApplyTitle("missing", "x");
        Assert.Equal(2, tasks.Items.Count);
    }

    [Fact]
    public async Task Evt_task_index_triggers_a_coalesced_sidebar_refresh()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 5,
        });

        var presenter = new FakePresenter();
        using var main = new MainViewModel(
            new CoreHostServices(stack.Host, stack.Projects, stack.Tasks, stack.Sessions, stack.Interactions, stack.AuthModels),
            presenter,
            new WorkspaceFeatureServices(Git: stack.Git, Worktrees: stack.Worktrees, Pty: stack.Pty));

        await main.InitializeCommand.ExecuteAsync(null);
        Assert.True(main.IsConnected);

        stack.Transport.EmitTaskIndex("task-001");

        await WaitUntilAsync(() => main.StatusText.Contains("侧栏已更新（task.index）", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5));
        Assert.Contains("task.index", main.StatusText);
    }

    [Fact]
    public async Task Evt_session_index_from_a_new_session_refreshes_the_sidebar()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 5,
        });

        var presenter = new FakePresenter();
        using var main = new MainViewModel(
            new CoreHostServices(stack.Host, stack.Projects, stack.Tasks, stack.Sessions, stack.Interactions, stack.AuthModels),
            presenter,
            new WorkspaceFeatureServices(Git: stack.Git, Worktrees: stack.Worktrees, Pty: stack.Pty));

        await main.InitializeCommand.ExecuteAsync(null);
        Assert.True(main.Session.HasSession);

        // The mock emits evt.session.index (+ evt.task.index) on session.create; both are
        // coalesced into one sidebar refresh (the last reason wins).
        await main.NewSessionCommand.ExecuteAsync(null);

        await WaitUntilAsync(() => main.StatusText.Contains("侧栏已更新", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5));
        Assert.Contains("侧栏已更新", main.StatusText);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }

        throw new TimeoutException("condition not met in " + timeout);
    }
}

public sealed class MockEventHookTests
{
    [Fact]
    public async Task Task_index_event_reaches_the_service()
    {
        await using var stack = await MockStack.CreateAsync(new ZCode.Services.Mock.MockHostOptions { Realtime = false });
        var received = new TaskCompletionSource<TaskIndexChanged>(TaskCreationOptions.RunContinuationsAsynchronously);
        stack.Tasks.IndexChanged += change => received.TrySetResult(change);
        stack.Transport.EmitTaskIndex("task-001");
        var change = await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["task-001"], change.ChangedTaskIds);
    }

    [Fact]
    public async Task Session_index_event_reaches_the_service()
    {
        await using var stack = await MockStack.CreateAsync(new ZCode.Services.Mock.MockHostOptions { Realtime = false });
        var received = new TaskCompletionSource<SessionIndexChanged>(TaskCreationOptions.RunContinuationsAsynchronously);
        stack.Sessions.IndexChanged += change => received.TrySetResult(change);
        stack.Transport.EmitSessionIndex(new ZCode.Domain.Rpc.SessionIndexEntryDto
        {
            SessionId = "sess_x",
            Title = "t",
        });
        var change = await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("sess_x", change.Upserted[0].SessionId);
    }
}
