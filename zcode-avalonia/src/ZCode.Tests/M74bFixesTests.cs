using Xunit;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;

namespace ZCode.Tests;

public sealed class M74bFixesTests
{
    [Fact]
    public void WorkbenchLayout_PersistsPinnedTaskIds_AndClampsSidebarWidth200()
    {
        var path = Path.Combine(Path.GetTempPath(), $"zcode-layout-{Guid.NewGuid():N}.json");
        try
        {
            var vm = new WorkbenchLayoutViewModel(path);
            vm.SidebarWidth = 150;
            Assert.Equal(200, vm.SidebarWidth);
            vm.SetTaskPinned("t-alpha", true);
            vm.SetTaskPinned("t-beta", true);
            vm.SetTaskPinned("t-alpha", false);

            var reloaded = new WorkbenchLayoutViewModel(path);
            Assert.Equal(200, reloaded.SidebarWidth);
            Assert.False(reloaded.IsTaskPinned("t-alpha"));
            Assert.True(reloaded.IsTaskPinned("t-beta"));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void TaskList_FiltersPinnedTimelineUnread_AndSeparatesPinFromUnread()
    {
        var list = new TaskListViewModel();
        var t1 = new TaskItemViewModel(new TaskItem("t1", "p1", "旧任务", "idle", null,
            DateTimeOffset.UtcNow.AddHours(-2), false, false));
        var t2 = new TaskItemViewModel(new TaskItem("t2", "p1", "新任务", "running", null,
            DateTimeOffset.UtcNow, false, false));
        list.Items.Add(t1);
        list.Items.Add(t2);
        list.SetUnread("t1", true);
        list.ApplyPinnedIds(["t2"]);

        Assert.True(t1.IsUnread);
        Assert.False(t1.IsPinned);
        Assert.True(t2.IsPinned);
        Assert.False(t2.IsUnread);
        Assert.Single(list.PinnedItems);
        Assert.Equal("t2", list.PinnedItems[0].TaskId);
        Assert.Single(list.UnreadItems);
        Assert.Equal("t1", list.UnreadItems[0].TaskId);
        Assert.Equal(2, list.TimelineItems.Count);
        Assert.Equal("t2", list.TimelineItems[0].TaskId);
        Assert.Equal("新任务", t2.ToString());
    }

    [Fact]
    public void ToolDetail_LoadsCardFields_AndBuildsCopyText()
    {
        var card = new TranscriptCardViewModel("k1", TranscriptCardKind.Tool, "p1", 42)
        {
            ToolName = "Edit",
            ToolIcon = "✎",
            Summary = "src/App.cs",
            Meta = "120ms",
            Text = "applied 1 hunk",
            HasError = false,
        };
        card.DiffLines.Add(new TranscriptDiffLine("+new line", true, false, false));

        var detail = new ToolDetailViewModel();
        Assert.False(detail.HasDetail);
        detail.LoadFrom(card);

        Assert.True(detail.HasDetail);
        Assert.Equal("Edit", detail.ToolName);
        Assert.Equal("成功", detail.StatusLabel);
        Assert.Equal("120ms", detail.DurationText);
        Assert.True(detail.HasDiff);
        Assert.Contains("+new line", detail.DiffText);
        Assert.Contains("Edit (成功)", detail.CopyText);
    }

    [Fact]
    public void CommandPalette_DarkQuery_DoesNotMatchUnrelatedEntries()
    {
        var palette = new CommandPaletteViewModel(
        [
            new CommandPaletteEntryViewModel("切换深色/浅色主题", "theme", "外观", "Ctrl+Shift+L", "dark light 主题"),
            new CommandPaletteEntryViewModel("打开工作区", "open folder", "文件", "Ctrl+O", "workspace"),
            new CommandPaletteEntryViewModel("删除项目数据", "danger purge recycle bin", "数据", "", "remove"),
            new CommandPaletteEntryViewModel("刷新 Git 状态", "refresh status diff branch", "Git", "", "commit"),
            new CommandPaletteEntryViewModel("自动化与定时任务", "automation schedule run history", "自动化", "", "cron"),
        ]);
        palette.Open();
        palette.Query = "dark";

        Assert.Single(palette.Items);
        Assert.Equal("切换深色/浅色主题", palette.Items[0].Title);
        Assert.Equal("切换深色/浅色主题", palette.Items[0].ToString());
    }

    [Fact]
    public void ProviderRow_PreservesApiTypeAndModelIds_AndToStringIsReadable()
    {
        var dto = new ProviderDto
        {
            ProviderId = "prov-1",
            ProviderName = "My Provider",
            Enabled = true,
            BaseUrl = "https://api.example.com/v1",
            ApiType = "anthropic-messages",
            HasApiKey = true,
            Models =
            [
                new ProviderModelDto { ModelId = "claude-a", ContextWindow = 128_000, Enabled = true },
                new ProviderModelDto { ModelId = "claude-b", ContextWindow = 128_000, Enabled = true },
            ],
        };
        var row = new ProviderRowViewModel(dto);
        Assert.Equal("anthropic-messages", row.ApiType);
        Assert.Equal(128_000, row.DefaultContextWindow);
        Assert.Equal(2, row.ModelIds.Length);
        Assert.Equal("My Provider (已启用)", row.ToString());
    }

    [Fact]
    public void LocalizedOptions_AndLoginPhaseLabel_AreChinese()
    {
        var opt = new LocalizedOption("dark", "深色");
        Assert.Equal("深色", opt.ToString());

        var project = new ProjectViewModel(new Project("p1", "Demo", ["/tmp/demo"], "git", DateTimeOffset.UtcNow, false));
        Assert.Equal("Demo", project.ToString());

        var removed = new RemovedProjectViewModel(new Project("p2", "Old", ["/tmp/old"], "git", DateTimeOffset.UtcNow, true));
        Assert.Equal("Old", removed.ToString());
    }
}
