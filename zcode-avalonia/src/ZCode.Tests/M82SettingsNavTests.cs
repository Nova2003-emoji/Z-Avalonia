using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Settings;
using Xunit;

namespace ZCode.Tests;

/// <summary>M8.2 two-level Settings navigation, real-time nav filtering, and contextual auth buttons.</summary>
public sealed class M82SettingsNavTests
{
    [Fact]
    public async Task AllFifteenSubPagesMapToExpectedGroupsAndTitles()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => null);

        (string Key, int Group, string Title)[] pages =
        [
            ("appearance", 0, "外观与工作台"),
            ("account", 0, "账号与模型"),
            ("providers", 0, "自定义 Provider"),
            ("remote", 0, "远端设备 (SSH)"),
            ("notifications", 0, "通知与系统偏好"),
            ("shortcuts", 0, "快捷键"),
            ("instructions", 1, "指令与记忆"),
            ("subagents", 1, "Subagents"),
            ("plugins", 1, "插件管理"),
            ("automation", 1, "自动化与 Off-Peak"),
            ("usage", 2, "用量统计中心"),
            ("projects", 2, "项目与回收站"),
            ("diagnostics", 2, "诊断与日志"),
        ];

        foreach (var (key, group, title) in pages)
        {
            settings.SelectPage(key);
            Assert.Equal(key, settings.SelectedPageKey);
            Assert.Equal(group, settings.SelectedSectionIndex);
            Assert.Equal(title, settings.SelectedPageTitle);
        }

        // Legacy mcp/skills deep-links redirect cleanly instead of showing a blank page
        // because MCP & Skills now live exclusively in Extensions Center.
        settings.SelectPage("mcp");
        Assert.Equal("instructions", settings.SelectedPageKey);
        settings.SelectPage("skills");
        Assert.Equal("instructions", settings.SelectedPageKey);
    }

    [Fact]
    public async Task LegacySectionAliasesMapToCommercialSubPages()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => null);

        settings.SelectSection("agent");
        Assert.Equal("instructions", settings.SelectedPageKey);
        Assert.True(settings.IsInstructionsPage);

        settings.SelectSection("data");
        Assert.Equal("usage", settings.SelectedPageKey);

        settings.SelectSection("stats");
        Assert.Equal("usage", settings.SelectedPageKey);

        settings.SelectSection("basics");
        Assert.Equal("appearance", settings.SelectedPageKey);
        Assert.True(settings.IsAppearancePage);
    }

    [Fact]
    public async Task NavSearchFiltersRealTimeAndAutoSelectsFirstMatch()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => null);

        Assert.Equal("appearance", settings.SelectedPageKey);
        Assert.True(settings.ShowGroupBasics);
        Assert.True(settings.ShowGroupAgent);
        Assert.True(settings.ShowGroupData);

        // MCP & Skills live in Extensions Center, not duplicated in Settings sidebar.
        Assert.False(settings.ShowNavMcp);
        Assert.False(settings.ShowNavSkills);

        settings.SettingsSearchQuery = "subagent";
        Assert.True(settings.HasAnyNavMatch);
        Assert.False(settings.ShowGroupBasics);
        Assert.True(settings.ShowGroupAgent);
        Assert.False(settings.ShowGroupData);
        Assert.True(settings.ShowNavSubagents);
        Assert.False(settings.ShowNavInstructions);
        Assert.Equal("subagents", settings.SelectedPageKey);
        Assert.True(settings.IsSubagentsPage);

        settings.SettingsSearchQuery = "zz-no-match-xyz";
        Assert.False(settings.HasAnyNavMatch);
        Assert.False(settings.ShowGroupBasics);
        Assert.False(settings.ShowGroupAgent);
        Assert.False(settings.ShowGroupData);

        settings.SettingsSearchQuery = string.Empty;
        Assert.True(settings.HasAnyNavMatch);
        Assert.True(settings.ShowGroupBasics);
        Assert.True(settings.ShowGroupAgent);
        Assert.True(settings.ShowGroupData);
    }

    [Fact]
    public async Task AccountActionButtonsReflectOnlyContextuallyValidState()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => null);

        // Signed out, idle -> only Login
        settings.SignedIn = false;
        settings.LoginPhase = "idle";
        Assert.True(settings.CanShowLoginButton);
        Assert.False(settings.CanShowCancelLoginButton);
        Assert.False(settings.CanShowLogoutButton);

        // Login in progress -> only CancelLogin
        settings.LoginPhase = "waiting";
        Assert.False(settings.CanShowLoginButton);
        Assert.True(settings.CanShowCancelLoginButton);
        Assert.False(settings.CanShowLogoutButton);

        // Signed in -> only Logout
        settings.SignedIn = true;
        settings.LoginPhase = "signed-in";
        Assert.False(settings.CanShowLoginButton);
        Assert.False(settings.CanShowCancelLoginButton);
        Assert.True(settings.CanShowLogoutButton);
    }
}
