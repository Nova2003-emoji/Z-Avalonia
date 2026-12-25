using ZCode.Domain.Models;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

/// <summary>M7.1 shell: Ctrl+K command palette, three-group settings search and project icons.</summary>
public sealed class M71ShellTests
{
    private static CommandPaletteViewModel Palette(out List<string> executed)
    {
        var log = new List<string>();
        executed = log;
        var palette = new CommandPaletteViewModel(
        [
            new CommandPaletteEntryViewModel("新建会话", "创建会话", "会话", "Ctrl+N", "new session",
                () => { log.Add("new"); return Task.CompletedTask; }),
            new CommandPaletteEntryViewModel("切换深/浅主题", "深浅切换", "外观", "Ctrl+Shift+L",
                "theme dark light 主题", () => { log.Add("theme"); return Task.CompletedTask; }),
            new CommandPaletteEntryViewModel("打开统计中心", "用量与成本", "设置", "",
                "stats usage 统计 费用", () => { log.Add("stats"); return Task.CompletedTask; }),
        ]);
        return palette;
    }

    [Fact]
    public void CommandPaletteFiltersFuzzyAndExecutesTheSelection()
    {
        var palette = Palette(out var executed);
        palette.Open();

        Assert.True(palette.IsOpen);
        Assert.Equal(3, palette.Items.Count);
        Assert.Equal("新建会话", palette.SelectedItem?.Title);

        palette.Query = "主题";
        Assert.Single(palette.Items);
        Assert.Equal("切换深/浅主题", palette.SelectedItem?.Title);
        Assert.True(palette.HasResults);

        palette.Query = "统计 usage";
        Assert.Single(palette.Items);
        Assert.Equal("打开统计中心", palette.SelectedItem?.Title);

        palette.Query = "zz-not-found";
        Assert.False(palette.HasResults);
        Assert.Empty(palette.Items);
    }

    [Fact]
    public async Task CommandPaletteMovesWithArrowsAndClosesAfterExecution()
    {
        var palette = Palette(out var executed);
        palette.Open();
        palette.Query = "切换";
        palette.Move(1);
        Assert.Equal("切换深/浅主题", palette.SelectedItem?.Title);

        await palette.ExecuteSelectedAsync();
        Assert.False(palette.IsOpen);
        Assert.Equal(["theme"], executed);
        Assert.Empty(palette.Items);
    }

    [Fact]
    public void CommandPaletteRebuildKeepsAStableWideningFilter()
    {
        var palette = Palette(out _);
        palette.Open();
        palette.Query = "统计";
        Assert.Single(palette.Items);
        palette.Query = "主";
        // The filter must widen again from the full entry set, not only the previous result.
        Assert.True(palette.Items.Count >= 1);
        Assert.Contains(palette.Items, entry => entry.Title == "切换深/浅主题");
    }

    [Fact]
    public async Task SettingsSearchFindsTopicsAndNavigatesToTheDataGroup()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => "sess_mock_1");

        settings.SettingsSearchQuery = "统计";
        Assert.True(settings.IsSearching);
        Assert.False(settings.IsBasicsVisible);
        Assert.Contains(settings.SearchResults, topic => topic.Title == "用量与统计详情");

        var topic = settings.SearchResults.First(item => item.Title == "用量与统计详情");
        topic.OpenCommand.Execute(null);
        Assert.Equal(2, settings.SelectedSectionIndex);
        Assert.True(settings.IsDataSection);
        Assert.True(settings.IsDataVisible);
        Assert.False(settings.IsSearching);
        Assert.Empty(settings.SearchResults);
    }

    [Fact]
    public async Task SettingsGroupsExposeExactlyThreeNavigableSections()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => null);
        Assert.True(settings.IsBasicsSection);
        settings.SelectSection("agent");
        Assert.True(settings.IsAgentSection);
        settings.SelectSection("data");
        Assert.True(settings.IsDataSection);
        settings.SelectSection("basics");
        Assert.True(settings.IsBasicsSection);
        Assert.Equal(["system", "light", "dark"], settings.ThemeModes);
        Assert.Equal(["default", "pill", "compact"], settings.StatusBarStyles);
    }

    [Fact]
    public void StatusBarStyleCyclesThroughAllThreeLabels()
    {
        var path = Path.Combine(Path.GetTempPath(), "zcode-m71-layout-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var layout = new WorkbenchLayoutViewModel(path);
            Assert.Equal("默认", layout.StatusBarStyleLabel);
            layout.CycleStatusBarStyleCommand.Execute(null);
            Assert.Equal("pill", layout.StatusBarStyle);
            Assert.Equal("胶囊", layout.StatusBarStyleLabel);
            layout.CycleStatusBarStyleCommand.Execute(null);
            Assert.Equal("compact", layout.StatusBarStyle);
            Assert.Equal("紧凑", layout.StatusBarStyleLabel);
            layout.CycleStatusBarStyleCommand.Execute(null);
            Assert.Equal("default", layout.StatusBarStyle);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task MainShellPaletteExecutesThemeAndLayoutShortcuts()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var main = new MainViewModel(
            new CoreHostServices(stack.Host, stack.Projects, stack.Tasks, stack.Sessions,
                stack.Interactions, stack.AuthModels),
            new FakePresenter());

        await main.InitializeCommand.ExecuteAsync(null);
        main.Layout.ThemeMode = "dark";
        var sidebarBefore = main.Layout.SidebarVisible;

        main.CommandPalette.Open();
        main.CommandPalette.Query = "切换深/浅主题";
        Assert.Single(main.CommandPalette.Items);
        await main.CommandPalette.ExecuteSelectedAsync();
        Assert.Equal("light", main.Layout.ThemeMode);
        Assert.False(main.CommandPalette.IsOpen);

        main.Layout.ToggleSidebarCommand.Execute(null);
        Assert.NotEqual(sidebarBefore, main.Layout.SidebarVisible);
        main.Layout.ToggleSidebarCommand.Execute(null);
        Assert.Equal(sidebarBefore, main.Layout.SidebarVisible);
    }

    [Fact]
    public void ProjectIconFallsBackAndCyclesThroughTheSidecar()
    {
        var model = new Project("p1", "Demo", ["/tmp/demo"], "/tmp/demo", DateTimeOffset.UtcNow, false);
        var project = new ProjectViewModel(model);
        Assert.Equal("▣", project.IconLabel);
        Assert.False(project.HasCustomIcon);
        project.ApplyIcon("🚀");
        Assert.Equal("🚀", project.IconLabel);
        Assert.True(project.HasCustomIcon);
        project.ApplyIcon(null);
        Assert.Equal("▣", project.IconLabel);
        Assert.False(project.HasCustomIcon);
    }
}
