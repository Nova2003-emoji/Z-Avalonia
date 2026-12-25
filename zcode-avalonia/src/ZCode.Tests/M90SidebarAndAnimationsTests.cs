using Xunit;
using ZCode.Domain.Models;
using ZCode.ViewModels.Shell;

namespace ZCode.Tests;

public sealed class M90SidebarAndAnimationsTests
{
    [Fact]
    public void RelativeTimeLabel_formats_recent_and_older_timestamps()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal("刚刚", TaskItemViewModel.FormatRelativeTime(now.AddSeconds(-15), now));
        Assert.Equal("5分钟", TaskItemViewModel.FormatRelativeTime(now.AddMinutes(-5), now));
        Assert.Equal("3小时", TaskItemViewModel.FormatRelativeTime(now.AddHours(-3), now));
        Assert.Equal("2天", TaskItemViewModel.FormatRelativeTime(now.AddDays(-2), now));
    }

    [Fact]
    public void ProjectTree_groups_tasks_shows_5_by_default_and_expands_all()
    {
        var tree = new ProjectTreeViewModel();
        var p1 = new ProjectViewModel(new Project("proj_1", "Alpha", ["/tmp/a"], "/tmp/a", DateTimeOffset.UtcNow, false, null));
        var p2 = new ProjectViewModel(new Project("proj_2", "Beta", ["/tmp/b"], "/tmp/b", DateTimeOffset.UtcNow, false, null));
        tree.Projects.Add(p1);
        tree.Projects.Add(p2);
        tree.Select(p1);

        var now = DateTimeOffset.UtcNow;
        var tasks = new List<TaskItemViewModel>();
        for (var i = 1; i <= 7; i++)
        {
            tasks.Add(new TaskItemViewModel(new TaskItem(
                $"t{i}", "proj_1", $"任务 {i}", "idle", null, now.AddMinutes(-i), false, false)));
        }
        // Orphan task with empty ProjectId must fall back to primary/selected project (proj_1).
        tasks.Add(new TaskItemViewModel(new TaskItem(
            "t_orphan", "", "孤立任务", "idle", null, now, false, false)));
        tasks.Add(new TaskItemViewModel(new TaskItem(
            "t_beta", "proj_2", "Beta 任务", "idle", null, now, false, false)));

        tree.SyncTasks(tasks, null);

        Assert.Equal(5, p1.VisibleTasks.Count);
        Assert.True(p1.HasMoreTasks);
        Assert.Equal("显示更多 (3)", p1.RemainingTasksLabel);
        Assert.Equal("孤立任务", p1.VisibleTasks[0].DisplayTitle);
        Assert.Single(p2.VisibleTasks);
        Assert.False(p2.HasMoreTasks);

        p1.ExpandAllTasksCommand.Execute(null);
        Assert.Equal(8, p1.VisibleTasks.Count);
        Assert.False(p1.HasMoreTasks);
    }

    [Fact]
    public void ProjectTree_search_shows_all_matching_tasks_without_limit()
    {
        var tree = new ProjectTreeViewModel();
        var p1 = new ProjectViewModel(new Project("proj_1", "Alpha", ["/tmp/a"], "/tmp/a", DateTimeOffset.UtcNow, false, null));
        tree.Projects.Add(p1);
        var now = DateTimeOffset.UtcNow;
        var tasks = Enumerable.Range(1, 8)
            .Select(i => new TaskItemViewModel(new TaskItem(
                $"t{i}", "proj_1", $"修复问题 {i}", "idle", null, now.AddMinutes(-i), false, false)))
            .ToList();

        tree.SyncTasks(tasks, "修复问题");

        Assert.Equal(8, p1.VisibleTasks.Count);
        Assert.False(p1.HasMoreTasks);
    }

    [Fact]
    public void WorkbenchLayout_animated_dimensions_reflect_visibility_state()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"zcode-m90-{Guid.NewGuid():N}.json");
        try
        {
            var layout = new WorkbenchLayoutViewModel(tmp);
            layout.SidebarWidth = 252;
            layout.RightDrawerWidth = 400;
            layout.TerminalHeight = 200;

            layout.SidebarVisible = true;
            layout.RightDrawerOpen = true;
            layout.TerminalVisible = true;

            Assert.Equal(252, layout.SidebarAnimatedWidth);
            Assert.Equal(1.0, layout.SidebarOpacity);
            Assert.Equal(400, layout.RightDrawerAnimatedWidth);
            Assert.Equal(1.0, layout.RightDrawerOpacity);
            Assert.Equal(200, layout.TerminalAnimatedHeight);
            Assert.Equal(1.0, layout.TerminalOpacity);

            layout.SidebarVisible = false;
            layout.RightDrawerOpen = false;
            layout.TerminalVisible = false;

            Assert.Equal(0.0, layout.SidebarAnimatedWidth);
            Assert.Equal(0.0, layout.SidebarOpacity);
            Assert.Equal(0.0, layout.RightDrawerAnimatedWidth);
            Assert.Equal(0.0, layout.RightDrawerOpacity);
            Assert.Equal(0.0, layout.TerminalAnimatedHeight);
            Assert.Equal(0.0, layout.TerminalOpacity);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void WorkbenchLayout_CycleSidebarMode_cycles_all_four_modes()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"zcode-m90-mode-{Guid.NewGuid():N}.json");
        try
        {
            var layout = new WorkbenchLayoutViewModel(tmp) { SidebarMode = "project" };
            Assert.Equal("项目", layout.SidebarModeLabel);

            layout.CycleSidebarModeCommand.Execute(null);
            Assert.Equal("pinned", layout.SidebarMode);
            Assert.Equal("固定", layout.SidebarModeLabel);

            layout.CycleSidebarModeCommand.Execute(null);
            Assert.Equal("timeline", layout.SidebarMode);
            Assert.Equal("时间线", layout.SidebarModeLabel);

            layout.CycleSidebarModeCommand.Execute(null);
            Assert.Equal("unread", layout.SidebarMode);
            Assert.Equal("未读", layout.SidebarModeLabel);

            layout.CycleSidebarModeCommand.Execute(null);
            Assert.Equal("project", layout.SidebarMode);
            Assert.Equal("项目", layout.SidebarModeLabel);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
