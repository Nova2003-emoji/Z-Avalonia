using ZCode.Domain.Models;
using ZCode.Services.DeepLinks;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Git;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;
using ZCode.ViewModels.Terminal;
using Xunit;

namespace ZCode.Tests;

public sealed class GitPanelTests
{
    [Fact]
    public async Task Status_diff_stage_commit_and_commit_message_flow_through_the_panel()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var panel = new GitPanelViewModel(stack.Git, stack.Worktrees, () => "/mock/workspace");

        await panel.RefreshAsync();
        Assert.True(panel.IsRepository);
        Assert.Equal(2, panel.Files.Count);
        Assert.Contains("main", panel.BranchLabel);
        Assert.Contains("2 个变更", panel.CountLabel);

        var first = panel.Files[0];
        await panel.LoadDiffAsync(first);
        Assert.Contains("mock diff", panel.DiffText);
        Assert.Contains(first.RepoRelativePath, panel.DiffLabel);

        await panel.StageAsync(first);
        Assert.Contains(panel.Files, file => file.IsStaged);
        Assert.Contains("已暂存", panel.StatusLabel);

        await panel.GenerateCommitMessageAsync();
        Assert.Contains("生成提交信息", panel.CommitMessage);

        await panel.CommitAsync();
        Assert.Contains("已提交", panel.StatusLabel);
        Assert.Equal(string.Empty, panel.CommitMessage);
    }

    [Fact]
    public async Task Worktrees_are_created_listed_and_removed_with_confirmation()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var panel = new GitPanelViewModel(stack.Git, stack.Worktrees, () => "/mock/workspace")
        {
            ConfirmAsync = _ => Task.FromResult(true),
        };

        await panel.CreateWorktreeAsync();
        Assert.Contains("已创建", panel.WorktreeStatus);

        await panel.RefreshWorktreesAsync();
        Assert.Single(panel.Worktrees);

        await panel.RemoveWorktreeAsync(panel.Worktrees[0]);
        Assert.Contains("已删除", panel.WorktreeStatus);
        Assert.Empty(panel.Worktrees);
    }

    [Fact]
    public async Task Discard_respects_a_cancelled_confirmation()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var panel = new GitPanelViewModel(stack.Git, stack.Worktrees, () => "/mock/workspace");
        await panel.RefreshAsync();

        bool asked = false;
        panel.ConfirmAsync = _ =>
        {
            asked = true;
            return Task.FromResult(false);
        };

        var before = panel.Files.Count;
        await panel.DiscardAsync(panel.Files[0]);
        Assert.True(asked);
        Assert.Equal(before, panel.Files.Count);
    }
}

public sealed class TerminalPanelTests
{
    [Fact]
    public async Task Open_write_resize_and_close_drive_the_host_pty()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var terminal = new TerminalViewModel(stack.Pty, () => "/mock/workspace");

        await terminal.OpenAsync();
        Assert.True(terminal.IsOpen);
        Assert.Equal("mock-shell", terminal.ShellLabel);

        terminal.Input = "echo hi";
        await terminal.SubmitAsync();
        Assert.Equal(string.Empty, terminal.Input);

        await WaitUntilAsync(() => terminal.Output.Contains("mock-output", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5));

        terminal.Cols = 100;
        terminal.Rows = 30;
        await terminal.ResizeAsync();
        Assert.Contains("100×30", terminal.StatusText);

        await terminal.CloseAsync();
        Assert.False(terminal.IsOpen);
        Assert.Contains("已关闭", terminal.StatusText);
    }

    [Fact]
    public async Task Output_is_bounded()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var terminal = new TerminalViewModel(stack.Pty, () => "/mock/workspace");
        await terminal.OpenAsync();

        for (int i = 0; i < 40; i++)
        {
            await terminal.WriteRawAsync(new string('x', 8_000));
        }

        await WaitUntilAsync(() => terminal.Output.Length >= TerminalViewModel.MaxOutputChars,
            TimeSpan.FromSeconds(5));
        Assert.True(terminal.Output.Length <= TerminalViewModel.MaxOutputChars);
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

public sealed class SettingsTests
{
    [Fact]
    public async Task Load_reads_account_catalog_and_metrics()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => "sess_mock_1");

        await settings.LoadAsync();

        Assert.True(settings.SignedIn);
        Assert.Equal("mock-user", settings.Account);
        Assert.Contains("已登录", settings.AuthStatusText);
        Assert.Equal(2, settings.Providers.Count);
        Assert.Equal(2, settings.Models.Count);
        Assert.Contains("RSS", settings.MetricsText);
        Assert.Contains("private", settings.MetricsText);
        Assert.Contains("agent", settings.AgentStateText);
    }

    [Fact]
    public async Task Login_opens_the_browser_and_finishes_the_polling_flow()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => "sess_mock_1");
        var opened = new List<string>();
        settings.OpenBrowser = url =>
        {
            opened.Add(url);
            return Task.CompletedTask;
        };

        await settings.LoadAsync();
        await settings.LoginProviderAsync("mock");

        Assert.Equal("done", settings.LoginPhase);
        Assert.True(settings.SignedIn);
        Assert.Single(opened);
        Assert.Contains("example.invalid", opened[0]);

        await settings.LogoutAsync();
        Assert.False(settings.SignedIn);
        Assert.Equal("未登录", settings.Account);
    }
}

public sealed class ModelAndDeepLinkTests
{
    [Fact]
    public async Task Model_picker_selection_is_session_scoped()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 5,
        });

        using var main = CreateMain(stack);
        await main.InitializeCommand.ExecuteAsync(null);
        Assert.NotEmpty(main.Composer.Models);

        var target = main.Composer.Models.First(model => !model.Selected && model.Available);

        // StatusText is a one-line "latest message" surface and the sidebar refresh scheduled by
        // session.create can overwrite the switch notice right after it is written. Record the
        // notifications instead of sampling the final value: the switch itself always raises one.
        var sawSwitch = false;
        void OnStatusChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.StatusText)
                && main.StatusText.Contains("模型已切换", StringComparison.Ordinal))
            {
                sawSwitch = true;
            }
        }

        main.PropertyChanged += OnStatusChanged;
        try
        {
            main.Composer.SelectedModel = target;

            await WaitUntilAsync(() => main.Session.Model.Contains(target.ModelId, StringComparison.Ordinal),
                TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => sawSwitch, TimeSpan.FromSeconds(5));
        }
        finally
        {
            main.PropertyChanged -= OnStatusChanged;
        }
    }

    [Fact]
    public async Task Mode_switch_goes_through_session_set()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 5,
        });

        using var main = CreateMain(stack);
        await main.InitializeCommand.ExecuteAsync(null);

        main.Composer.Mode = "plan";
        await WaitUntilAsync(() => string.Equals(main.Session.Mode, "plan", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5));
        Assert.Contains("模式：plan", main.StatusText);
    }

    [Fact]
    public async Task Workspace_deep_link_confirms_in_a_window_then_opens_the_workspace()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 5,
        });

        var presenter = new FakePresenter { ConfirmOpenWorkspaceResult = true };
        using var main = CreateMain(stack, presenter);
        await main.InitializeCommand.ExecuteAsync(null);

        var workspace = Path.Combine(Path.GetTempPath(), "deep-link-ws");
        Assert.True(DeepLinkParser.TryParse(
            $"zcode://workspace/open?path={Uri.EscapeDataString(workspace)}", out var link, out _));
        await main.HandleDeepLinkAsync(link!);

        Assert.Equal([workspace], presenter.ConfirmedWorkspacePaths);
        Assert.Contains("已打开工作区", main.StatusText);
        Assert.Equal(workspace, main.Session.WorkspacePath);
    }

    [Fact]
    public async Task Workspace_deep_link_can_be_cancelled()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 5,
        });

        var presenter = new FakePresenter { ConfirmOpenWorkspaceResult = false };
        using var main = CreateMain(stack, presenter);
        await main.InitializeCommand.ExecuteAsync(null);
        var before = main.Session.SessionId;

        Assert.True(DeepLinkParser.TryParse(
            $"zcode://workspace/open?path={Uri.EscapeDataString(Path.Combine(Path.GetTempPath(), "other"))}",
            out var link, out _));
        await main.HandleDeepLinkAsync(link!);

        Assert.Contains("已取消打开工作区", main.StatusText);
        Assert.Equal(before, main.Session.SessionId);
    }

    [Fact]
    public async Task Oauth_callback_is_forwarded_to_hostd()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 5,
        });

        using var main = CreateMain(stack);
        await main.InitializeCommand.ExecuteAsync(null);

        Assert.True(DeepLinkParser.TryParse("zcode://oauth/callback?state=state-1&code=code-1", out var link, out _));
        await main.HandleDeepLinkAsync(link!);

        Assert.Contains("OAuth 回调", main.StatusText);
    }

    private static MainViewModel CreateMain(MockStack stack, FakePresenter? presenter = null) =>
        new(new CoreHostServices(stack.Host, stack.Projects, stack.Tasks, stack.Sessions, stack.Interactions, stack.AuthModels),
            presenter ?? new FakePresenter(),
            new WorkspaceFeatureServices(Git: stack.Git, Worktrees: stack.Worktrees, Pty: stack.Pty));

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
