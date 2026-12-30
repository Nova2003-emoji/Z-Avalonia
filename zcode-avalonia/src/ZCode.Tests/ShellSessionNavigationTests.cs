using ZCode.Domain.Models;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// Shell session navigation: a click opens the session exactly once, a task belonging to another
/// project opens on *its* workspace, and a fork lands on the forked session.
/// </summary>
public sealed class ShellSessionNavigationTests
{
    [Fact]
    public async Task Select_task_opens_once_and_uses_the_tasks_own_project_workspace()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var main = NewShell(stack);
        await main.InitializeCommand.ExecuteAsync(null);

        var calls = new List<string>();
        stack.Transport.Log += entry =>
        {
            lock (calls) calls.Add(entry.Message);
        };

        var notes = Assert.Single(main.Projects.Projects, project => project.Id == "proj-notes");
        var zcode = Assert.Single(main.Projects.Projects, project => project.Id == "proj-zcode");
        main.Projects.Select(zcode);
        Assert.Equal(zcode.Id, main.Projects.SelectedProject?.Id);

        // A real session in the (non-selected) notes project — exactly what a sidebar task row opens.
        var info = await stack.Sessions.CreateAsync(notes.Id, notes.PrimaryRoot, title: "跨项目会话");
        var task = new TaskItemViewModel(new TaskItem(
            info.SessionId, notes.Id, "跨项目会话", "idle", null, DateTimeOffset.UtcNow, false, false));
        main.Tasks.Items.Add(task);

        // Observe the switch completion via PropertyChanged so a coalesced background
        // ScheduleSidebarRefresh (150ms after CreateAsync) overwriting StatusText cannot race the poll.
        var sawSwitchedStatus = false;
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.StatusText) &&
                main.StatusText == "已切换会话：跨项目会话")
            {
                Volatile.Write(ref sawSwitchedStatus, true);
            }
        };

        // The sidebar ListBox selects the row (Tasks.SelectedTask), which must open it exactly once.
        main.StatusText = string.Empty;
        main.Tasks.SelectedTask = task;
        await WaitUntilAsync(() => Volatile.Read(ref sawSwitchedStatus) && main.Session.SessionId == info.SessionId);

        Assert.Equal(info.SessionId, main.Session.SessionId);
        // The workspace follows the task's project, not the sidebar's selected project.
        Assert.Equal(notes.PrimaryRoot, main.Session.WorkspacePath);
        // One open → exactly one subscribe (a double OpenTaskAsync would subscribe twice).
        Assert.Equal(1, Count(calls, "session.subscribe"));

        // Re-selecting the already-open row is idempotent: no reopen (no second subscribe).
        main.Tasks.SelectedTask = null;
        main.Tasks.SelectedTask = task;
        await Task.Delay(150);
        Assert.Equal(info.SessionId, main.Session.SessionId);
        Assert.Equal(notes.PrimaryRoot, main.Session.WorkspacePath);
        Assert.Equal(1, Count(calls, "session.subscribe"));
    }

    [Fact]
    public async Task Fork_switches_to_the_forked_session_and_keeps_status_feedback()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var main = NewShell(stack);
        await main.InitializeCommand.ExecuteAsync(null);
        Assert.True(main.Session.HasSession);

        var result = await main.ForkAsync();

        Assert.NotNull(result);
        Assert.Equal("sess_mock_fork", result!.SessionId);
        Assert.Equal("sess_mock_fork", main.Session.SessionId);
        Assert.Contains("已分叉新会话：sess_mock_fork", main.StatusText, StringComparison.Ordinal);
    }

    private static int Count(List<string> messages, string fragment)
    {
        lock (messages) return messages.Count(message => message.Contains(fragment, StringComparison.Ordinal));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20);
        }

        throw new TimeoutException("session switch did not settle");
    }

    private static MainViewModel NewShell(MockStack stack) => new(
        new CoreHostServices(stack.Host, stack.Projects, stack.Tasks, stack.Sessions,
            stack.Interactions, stack.AuthModels),
        new FakePresenter());
}
