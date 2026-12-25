using Xunit;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Session;

namespace ZCode.Tests;

public sealed class M91TitleAndEmbeddedSettingsTests
{
    [Fact]
    public async Task SessionViewModel_DisplayTitle_hides_empty_matching_id_and_sess_prefix()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            PromptPermissionOnFirstSend = false,
        });
        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);

        vm.SessionId = "sess_f88ac530-b76a-437e-a358-13a347a90edb";
        vm.Title = string.Empty;
        Assert.Equal("新会话", vm.DisplayTitle);

        vm.Title = "sess_f88ac530-b76a-437e-a358-13a347a90edb";
        Assert.Equal("新会话", vm.DisplayTitle);

        vm.Title = "sess_custom_placeholder";
        Assert.Equal("新会话", vm.DisplayTitle);

        vm.SessionId = "custom-id";
        vm.Title = "custom-id";
        Assert.Equal("新会话", vm.DisplayTitle);

        vm.Title = "修复登录态刷新问题";
        Assert.Equal("修复登录态刷新问题", vm.DisplayTitle);
    }
}
