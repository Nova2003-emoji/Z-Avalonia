using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

public sealed class ComposerTests
{
    [Fact]
    public void Enter_does_not_send_during_ime_composition()
    {
        var composer = new ComposerViewModel { Text = "你好", IsComposing = true };
        string? sent = null;
        composer.SendRequested += text => sent = text;

        Assert.False(composer.CanSend);
        composer.SendCommand.Execute(null);

        Assert.Null(sent);
        Assert.Equal("你好", composer.Text);
    }

    [Fact]
    public void Sends_trimmed_text_and_clears_after_commit()
    {
        var composer = new ComposerViewModel { Text = "  你好，世界  " };
        string? sent = null;
        composer.SendRequested += text => sent = text;

        Assert.True(composer.CanSend);
        composer.SendCommand.Execute(null);

        Assert.Equal("你好，世界", sent);
        Assert.Equal(string.Empty, composer.Text);
        Assert.False(composer.CanSend);
    }

    [Fact]
    public void Blank_text_never_sends()
    {
        var composer = new ComposerViewModel { Text = "   " };
        bool sent = false;
        composer.SendRequested += _ => sent = true;

        composer.SendCommand.Execute(null);
        Assert.False(sent);
    }

    [Fact]
    public void Disabled_composer_blocks_sending()
    {
        var composer = new ComposerViewModel { Text = "hi", IsEnabled = false };
        bool sent = false;
        composer.SendRequested += _ => sent = true;

        composer.SendCommand.Execute(null);
        Assert.False(sent);
        Assert.Equal("hi", composer.Text);
    }
}

public sealed class MainViewModelTests
{
    [Fact]
    public async Task Initializes_against_the_mock_host_and_wires_the_shell()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 420,
            StreamChunks = 6,
            PromptPermissionOnFirstSend = false,
        });

        var presenter = new FakePresenter { RenameResult = "新标题", SearchResult = "分页" };
        using var main = new MainViewModel(
            new CoreHostServices(stack.Host, stack.Projects, stack.Tasks, stack.Sessions, stack.Interactions, stack.AuthModels),
            presenter);

        await main.InitializeCommand.ExecuteAsync(null);

        Assert.True(main.IsConnected);
        Assert.True(main.IsMock);
        Assert.Equal("mock:offline", main.TransportLabel);
        Assert.NotEmpty(main.Projects.Projects);
        Assert.True(main.Session.HasSession);
        Assert.Equal(200, main.Session.ResidentCount);
        Assert.Contains("rows", main.Session.WindowLabel);
        Assert.Contains("agent", main.AgentStatusText);

        await main.LoadOlderCommand.ExecuteAsync(null);
        Assert.True(main.Session.ResidentCount <= 300);

        await main.RenameCommand.ExecuteAsync(null);
        Assert.Equal("新标题", main.Session.Title);

        string? search = null;
        main.SearchRequested += query => search = query;
        await main.SearchCommand.ExecuteAsync(null);
        Assert.Equal("分页", search);

        var sawSentStatus = 0;
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.StatusText) &&
                main.StatusText.Contains("已发送", StringComparison.Ordinal))
            {
                Volatile.Write(ref sawSentStatus, 1);
            }
        };

        main.Composer.Text = "中文输入验证";
        main.SendCommand.Execute(null);

        await WaitUntilAsync(
            () => Volatile.Read(ref sawSentStatus) != 0 && main.Session.Messages.Any(m => m.Text.Contains("Mock 回复")),
            TimeSpan.FromSeconds(15));

        Assert.True(main.Session.Messages.Count <= 300);
        Assert.True(Volatile.Read(ref sawSentStatus) != 0, $"Expected StatusText to report '已发送' (current: '{main.StatusText}')");
    }

    [Fact]
    public async Task Permission_demo_window_is_exercised_without_rpc()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false, SeedMessages = 10 });
        var presenter = new FakePresenter { PermissionAnswer = "deny" };
        using var main = new MainViewModel(
            new CoreHostServices(stack.Host, stack.Projects, stack.Tasks, stack.Sessions, stack.Interactions, stack.AuthModels),
            presenter);

        await main.InitializeCommand.ExecuteAsync(null);
        await main.ShowPermissionDemoCommand.ExecuteAsync(null);

        Assert.Single(presenter.PermissionPrompts);
        Assert.Contains("deny", main.StatusText);
    }

    [Fact]
    public async Task Switching_and_creating_sessions_unsubscribes_previous_session()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 20,
            PromptPermissionOnFirstSend = false,
        });
        var presenter = new FakePresenter();
        using var main = new MainViewModel(
            new CoreHostServices(stack.Host, stack.Projects, stack.Tasks, stack.Sessions, stack.Interactions, stack.AuthModels),
            presenter);

        await main.InitializeCommand.ExecuteAsync(null);
        var firstId = main.Session.SessionId!;
        Assert.Equal(1, stack.Sessions.GetCacheStats().SubscribedCount);

        await main.NewSessionCommand.ExecuteAsync(null);
        var secondId = main.Session.SessionId!;
        Assert.NotEqual(firstId, secondId);
        Assert.Equal(1, stack.Sessions.GetCacheStats().SubscribedCount);

        await main.ActivateSessionAsync(firstId, main.Projects.SelectedProject?.PrimaryRoot);
        Assert.Equal(firstId, main.Session.SessionId);
        Assert.Equal(1, stack.Sessions.GetCacheStats().SubscribedCount);

        await main.OpenWorkspaceAsync("/tmp/zcode-switch-test");
        Assert.Equal(1, stack.Sessions.GetCacheStats().SubscribedCount);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20);
        }

        throw new TimeoutException("condition not met in " + timeout);
    }
}
