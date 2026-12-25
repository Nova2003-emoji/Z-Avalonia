using ZCode.Domain.Models;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Interaction;
using ZCode.ViewModels.Session;
using Xunit;

namespace ZCode.Tests;

public sealed class SessionStreamingTests
{
    [Fact]
    public async Task Streamed_frames_are_coalesced_into_the_transcript()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 10,
            StreamChunks = 12,
            PromptPermissionOnFirstSend = false,
        });

        var session = await stack.Sessions.CreateAsync("proj-zcode");
        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        var updates = new List<TranscriptUpdate>();
        vm.TranscriptUpdated += update =>
        {
            lock (updates) updates.Add(update);
        };

        await vm.LoadAsync(session);

        // v4 frames arrive as whole rows plus text deltas; replay them in order into the VM.
        var events = new List<object>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stack.Sessions.RowReceived += row =>
        {
            lock (events) events.Add(row);
        };
        stack.Sessions.DeltaReceived += delta =>
        {
            lock (events) events.Add(delta);
            if (delta.Kind == TranscriptDeltaKind.TurnEnd) ended.TrySetResult();
        };

        var receipt = await vm.SendAsync("你好，测试流式");
        Assert.True(receipt.Accepted);
        Assert.False(string.IsNullOrEmpty(receipt.UserPartId), "session.send must return the user row id");

        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));

        object[] snapshot;
        lock (events) snapshot = events.ToArray();
        foreach (var item in snapshot)
        {
            switch (item)
            {
                case TranscriptRow row:
                    vm.ApplyRow(row);
                    break;
                case TranscriptDelta delta:
                    vm.ApplyDelta(delta);
                    break;
            }
        }

        vm.FlushPending();

        var assistant = vm.Messages.LastOrDefault(m => m.Role == TranscriptRole.Assistant);
        Assert.NotNull(assistant);
        Assert.Contains("Mock 回复", assistant!.Text);
        Assert.Contains("你好，测试流式", assistant.Text);
        Assert.Equal(300, vm.MaxResidentRows);
        Assert.Single(vm.Messages, m => m.PartId == receipt.UserPartId);

        int appendUpdates;
        lock (updates) appendUpdates = updates.Count(u => u.Kind == TranscriptUpdateKind.Append);
        int deltaFrames = snapshot.OfType<TranscriptDelta>().Count(d => d.Kind == TranscriptDeltaKind.PartDelta);
        Assert.True(deltaFrames >= 10, $"expected multiple delta frames, got {deltaFrames}");
        Assert.True(appendUpdates < deltaFrames,
            $"coalescing should produce fewer UI updates ({appendUpdates}) than deltas ({deltaFrames})");
    }

    [Fact]
    public async Task Optimistic_user_row_merges_with_the_server_row_by_turn_id()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 2,
            PromptPermissionOnFirstSend = false,
        });

        var session = await stack.Sessions.CreateAsync("proj-zcode");
        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        await vm.LoadAsync(session);

        const string text = "首轮只应出现一条用户消息";
        var receipt = await vm.SendAsync(text);
        Assert.Single(vm.Messages);

        // The real agent names the row by its own entity id while session.send returned the turn
        // id; the two identities must merge, not append a second “你” block.
        var now = DateTimeOffset.UtcNow;
        vm.ApplyRow(new TranscriptRow(
            session.SessionId,
            RowId: 1,
            PartId: "server-user-entity",
            Role: TranscriptRole.User,
            Kind: "text",
            Text: text,
            ToolName: null,
            Status: "complete",
            CreatedAt: now,
            IsFinal: true,
            TurnId: receipt.TurnId));
        vm.ApplyRow(new TranscriptRow(
            session.SessionId,
            RowId: 2,
            PartId: "server-assistant-entity",
            Role: TranscriptRole.Assistant,
            Kind: "text",
            Text: "首轮回复",
            ToolName: null,
            Status: "complete",
            CreatedAt: now,
            IsFinal: true,
            TurnId: receipt.TurnId));

        Assert.Equal(2, vm.Messages.Count);
        Assert.Single(vm.Messages, message => message.Role == TranscriptRole.User && message.Text == text);
        Assert.Equal(["server-user-entity", "server-assistant-entity"], vm.Messages.Select(m => m.PartId));
    }

    [Fact]
    public async Task Snapshot_after_send_still_renders_one_user_row()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 2,
            PromptPermissionOnFirstSend = false,
        });

        var session = await stack.Sessions.CreateAsync("proj-zcode");
        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        await vm.LoadAsync(session);
        await vm.SendAsync("快照去重");

        var now = DateTimeOffset.UtcNow;
        vm.ApplySnapshot(new SessionSnapshot(
            session.SessionId,
            "epoch",
            [
                new TranscriptMessage("server-user-entity", TranscriptRole.User, "快照去重", now),
                new TranscriptMessage("server-assistant-entity", TranscriptRole.Assistant, "回复", now),
            ],
            WindowStart: 1,
            TotalRows: 2,
            Title: "标题",
            Model: "provider/model",
            Mode: "build",
            CanStop: false));

        Assert.Equal(2, vm.Messages.Count);
        Assert.Single(vm.Messages, message => message.Role == TranscriptRole.User);
    }

    [Fact]
    public async Task Permission_prompt_roundtrips_through_coordinator()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 4,
            StreamChunks = 3,
        });

        var presenter = new FakePresenter { PermissionAnswer = "allow_session" };
        using var coordinator = new InteractionCoordinator(stack.Interactions, presenter);

        var resolved = new TaskCompletionSource<InteractionResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        stack.Interactions.Resolved += r => resolved.TrySetResult(r);

        var session = await stack.Sessions.CreateAsync("proj-zcode");
        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        await vm.LoadAsync(session);

        await vm.SendAsync("触发 mock 权限弹窗");

        var request = await WaitForAsync(() => presenter.PermissionPrompts.Count == 1
            ? presenter.PermissionPrompts[0].Request
            : null, TimeSpan.FromSeconds(5));

        Assert.Equal(PermissionKind.Permission, request.Kind);
        Assert.Equal("shell", request.ToolName);

        var resolution = await resolved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(request.InteractionId, resolution.InteractionId);
        Assert.Equal("allow_session", resolution.Decision);
    }

    [Fact]
    public async Task Dismissed_prompt_is_cancelled_so_the_host_never_hangs()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 4,
            StreamChunks = 3,
        });

        var presenter = new FakePresenter { PermissionAnswer = null };
        using var coordinator = new InteractionCoordinator(stack.Interactions, presenter);

        var resolved = new TaskCompletionSource<InteractionResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        stack.Interactions.Resolved += r => resolved.TrySetResult(r);

        var session = await stack.Sessions.CreateAsync("proj-zcode");
        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        await vm.LoadAsync(session);
        await vm.SendAsync("dismiss test");

        var resolution = await resolved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("cancel", resolution.Decision);
    }

    private static async Task<T> WaitForAsync<T>(Func<T?> probe, TimeSpan timeout) where T : class
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (probe() is { } value) return value;
            await Task.Delay(10);
        }

        throw new TimeoutException("condition not met in " + timeout);
    }
}

public sealed class TaskListTests
{
    [Fact]
    public async Task Cursor_paging_walks_the_whole_task_list()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var vm = new ZCode.ViewModels.Shell.TaskListViewModel(stack.Tasks) { PageSize = 50 };

        await vm.LoadAsync(null);
        Assert.Equal(50, vm.Items.Count);
        Assert.True(vm.HasMore);

        await vm.LoadMoreAsync();
        Assert.Equal(100, vm.Items.Count);

        await vm.LoadMoreAsync();
        Assert.False(vm.HasMore);
        Assert.Equal(123, vm.Items.Count);
        Assert.Equal(vm.Items.Count, vm.Items.Select(t => t.TaskId).Distinct().Count());
    }
}

public sealed class MockServiceTests
{
    [Fact]
    public async Task Projects_tasks_models_and_auth_are_available_offline()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });

        Assert.True(stack.Host.IsMock);
        Assert.Equal("zcode.domain/1", stack.Host.Info.Protocol);
        Assert.Contains(ZCode.Domain.Rpc.DomainProtocol.Capabilities.MemoryMetrics, stack.Host.Info.Capabilities);

        var projects = await stack.Projects.ListAsync();
        Assert.Equal(2, projects.Count);

        var tree = await stack.Projects.GetTreeAsync(projects[0].Id);
        Assert.NotEmpty(tree.Roots);
        Assert.NotEmpty(tree.Roots[0].Children);

        var tasks = await stack.Tasks.ListAsync(projects[0].Id, limit: 5);
        Assert.Equal(5, tasks.Items.Count);
        Assert.NotNull(tasks.NextCursor);

        var models = await stack.AuthModels.ListModelsAsync();
        Assert.Contains(models, m => m.Selected);

        var status = await stack.AuthModels.GetStatusAsync();
        Assert.True(status.SignedIn);
    }
}
