using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

public sealed class WorkbenchLayoutTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "zcode-layout-" + Guid.NewGuid().ToString("N"));

    private string LayoutFile => Path.Combine(_dir, "avalonia-layout.json");

    public WorkbenchLayoutTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
    }

    [Fact]
    public void DefaultsMatchTheM70Contract()
    {
        var layout = new WorkbenchLayoutViewModel(LayoutFile);

        Assert.Equal("system", layout.ThemeMode);
        Assert.True(layout.SidebarVisible);
        Assert.Equal(264, layout.SidebarWidth);
        Assert.Equal("project", layout.SidebarMode);
        Assert.True(layout.RightDrawerOpen);
        Assert.Equal("home", layout.RightDrawerTab);
        Assert.Equal(420, layout.RightDrawerWidth);
        Assert.False(layout.TerminalVisible);
        Assert.Equal(220, layout.TerminalHeight);
        Assert.True(layout.StatusBarVisible);
        Assert.Equal("default", layout.StatusBarStyle);
        Assert.True(layout.IsSystemTheme);
        Assert.True(layout.IsProjectSidebar);
        Assert.True(layout.IsDefaultStatusBar);
    }

    [Fact]
    public void WidthsAndHeightsAreClamped()
    {
        var layout = new WorkbenchLayoutViewModel(LayoutFile);

        layout.SidebarWidth = 10;
        Assert.Equal(WorkbenchLayoutViewModel.MinSidebarWidth, layout.SidebarWidth);
        layout.SidebarWidth = 9000;
        Assert.Equal(WorkbenchLayoutViewModel.MaxSidebarWidth, layout.SidebarWidth);

        layout.RightDrawerWidth = 1;
        Assert.Equal(WorkbenchLayoutViewModel.MinRightDrawerWidth, layout.RightDrawerWidth);
        layout.RightDrawerWidth = double.NaN;
        Assert.Equal(WorkbenchLayoutViewModel.DefaultRightDrawerWidth, layout.RightDrawerWidth);

        layout.TerminalHeight = 5;
        Assert.Equal(WorkbenchLayoutViewModel.MinTerminalHeight, layout.TerminalHeight);
        layout.TerminalHeight = 5000;
        Assert.Equal(WorkbenchLayoutViewModel.MaxTerminalHeight, layout.TerminalHeight);
    }

    [Fact]
    public void UnknownEnumValuesFallBackToTheFirstAllowedValue()
    {
        var layout = new WorkbenchLayoutViewModel(LayoutFile)
        {
            ThemeMode = "neon",
            SidebarMode = "alphabetical",
            RightDrawerTab = "terminal",
            StatusBarStyle = "fancy",
        };

        Assert.Equal("system", layout.ThemeMode);
        Assert.Equal("project", layout.SidebarMode);
        Assert.Equal("home", layout.RightDrawerTab);
        Assert.Equal("default", layout.StatusBarStyle);
    }

    [Fact]
    public void LayoutRoundTripsThroughTheAotSafeContext()
    {
        var layout = new WorkbenchLayoutViewModel(LayoutFile)
        {
            ThemeMode = "dark",
            SidebarVisible = false,
            SidebarWidth = 333,
            SidebarMode = "unread",
            RightDrawerOpen = false,
            RightDrawerTab = "plans",
            RightDrawerWidth = 512,
            TerminalVisible = true,
            TerminalHeight = 310,
            StatusBarVisible = false,
            StatusBarStyle = "pill",
        };

        Assert.True(File.Exists(LayoutFile));
        var state = ZCodeJson.Deserialize<WorkbenchLayoutState>(File.ReadAllText(LayoutFile));
        Assert.NotNull(state);
        Assert.Equal("dark", state!.ThemeMode);

        var reloaded = new WorkbenchLayoutViewModel(LayoutFile);
        Assert.Equal("dark", reloaded.ThemeMode);
        Assert.False(reloaded.SidebarVisible);
        Assert.Equal(333, reloaded.SidebarWidth);
        Assert.Equal("unread", reloaded.SidebarMode);
        Assert.False(reloaded.RightDrawerOpen);
        Assert.Equal("plans", reloaded.RightDrawerTab);
        Assert.Equal(512, reloaded.RightDrawerWidth);
        Assert.True(reloaded.TerminalVisible);
        Assert.Equal(310, reloaded.TerminalHeight);
        Assert.False(reloaded.StatusBarVisible);
        Assert.Equal("pill", reloaded.StatusBarStyle);
        Assert.True(reloaded.IsDarkTheme);
        Assert.True(reloaded.IsPillStatusBar);
    }

    [Fact]
    public void CorruptFileFallsBackToDefaults()
    {
        File.WriteAllText(LayoutFile, "{ this is not json");

        var layout = new WorkbenchLayoutViewModel(LayoutFile);

        Assert.Equal("system", layout.ThemeMode);
        Assert.Equal(264, layout.SidebarWidth);
        Assert.Equal(420, layout.RightDrawerWidth);
        Assert.Equal(220, layout.TerminalHeight);
    }

    [Fact]
    public void OutOfRangePersistedValuesAreNormalizedOnLoad()
    {
        File.WriteAllText(LayoutFile, ZCodeJson.Serialize(new WorkbenchLayoutState
        {
            ThemeMode = "sepia",
            SidebarWidth = 9999,
            RightDrawerTab = "unknown",
            TerminalHeight = -5,
        }));

        var layout = new WorkbenchLayoutViewModel(LayoutFile);

        Assert.Equal("system", layout.ThemeMode);
        Assert.Equal(WorkbenchLayoutViewModel.MaxSidebarWidth, layout.SidebarWidth);
        Assert.Equal("home", layout.RightDrawerTab);
        Assert.Equal(WorkbenchLayoutViewModel.MinTerminalHeight, layout.TerminalHeight);
    }

    [Fact]
    public void ThemeModeChangeRaisesTheAvaloniaBridgeEvent()
    {
        var layout = new WorkbenchLayoutViewModel(LayoutFile);
        var observed = new List<string>();
        layout.ThemeModeChanged += mode => observed.Add(mode);

        layout.ThemeMode = "light";
        layout.ThemeMode = "dark";
        layout.ThemeMode = "system";

        Assert.Equal(["light", "dark", "system"], observed);
    }

    [Fact]
    public void ResetRestoresDefaultsAndPersistsThem()
    {
        var layout = new WorkbenchLayoutViewModel(LayoutFile)
        {
            ThemeMode = "dark",
            SidebarWidth = 400,
            TerminalVisible = true,
        };

        layout.ResetLayoutCommand.Execute(null);

        Assert.Equal("system", layout.ThemeMode);
        Assert.Equal(264, layout.SidebarWidth);
        Assert.False(layout.TerminalVisible);
        var reloaded = new WorkbenchLayoutViewModel(LayoutFile);
        Assert.Equal("system", reloaded.ThemeMode);
        Assert.Equal(264, reloaded.SidebarWidth);
    }

    [Fact]
    public void SaveIsAtomicAndLeavesNoTemporaryFile()
    {
        var layout = new WorkbenchLayoutViewModel(LayoutFile);
        layout.SidebarWidth = 300;
        layout.SidebarWidth = 320;

        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Single(Directory.GetFiles(_dir, "avalonia-layout.json"));
    }
}
