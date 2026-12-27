using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Xunit;
using ZCode.App.Views.Shell;
using ZCode.Domain.Rpc;
using ZCode.ViewModels.Session;

namespace ZCode.GuiTests;

/// <summary>T27–T34 — Inline / and @ completion (no Flyout), attachments, RightDrawer 5 tabs, Terminal dock.</summary>
public sealed class ComposerDrawerAndTerminalGuiTests
{
    [AvaloniaFact]
    public async Task T27_T28_Slash_and_At_candidates_render_inline_without_Flyout()
    {
        await using var h = await GuiTestHarness.CreateAsync();
        var input = GuiTestHarness.FindById<TextBox>(h.Window, "ComposerInput");

        // No Flyout attached to ComposerInput (IME iron law).
        Assert.Null(FlyoutBase.GetAttachedFlyout(input));

        // Slash completion candidates.
        h.ViewModel.Composer.SetCandidates(ComposerCompletionKind.Slash,
        [
            new ComposerCandidateViewModel("command", "/help", "显示帮助信息", "/help "),
            new ComposerCandidateViewModel("command", "/clear", "清空会话", "/clear "),
        ]);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.Composer.HasCandidates);
        Assert.Equal(2, h.ViewModel.Composer.Candidates.Count);

        h.ViewModel.Composer.DismissCandidates();
        GuiTestHarness.PumpUi();
        Assert.False(h.ViewModel.Composer.HasCandidates);

        // @ Mention completion candidates.
        h.ViewModel.Composer.SetCandidates(ComposerCompletionKind.Mention,
        [
            new ComposerCandidateViewModel("file", "@Program.cs", "src/ZCode.App/Program.cs", "@Program.cs "),
        ]);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.Composer.HasCandidates);
        Assert.Single(h.ViewModel.Composer.Candidates);
        Assert.Null(FlyoutBase.GetAttachedFlyout(input));
    }

    [AvaloniaFact]
    public async Task T29_T30_Adding_and_removing_attachment_updates_pill_visibility()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        Assert.False(h.ViewModel.Composer.HasAttachments);

        var attachment = new AttachmentRefDto
        {
            Ref = "att-gui-1",
            FileName = "notes.md",
            Mime = "text/markdown",
            Bytes = 128,
        };
        h.ViewModel.Composer.AddAttachment(attachment);
        GuiTestHarness.PumpUi();

        Assert.True(h.ViewModel.Composer.HasAttachments);
        Assert.Equal(1, h.ViewModel.Composer.AttachmentCount);

        h.ViewModel.Composer.RemoveAttachment(attachment);
        GuiTestHarness.PumpUi();

        Assert.False(h.ViewModel.Composer.HasAttachments);
        Assert.Equal(0, h.ViewModel.Composer.AttachmentCount);
    }

    [AvaloniaFact]
    public async Task T31_T32_RightDrawer_5_tabs_switch_cleanly_without_error()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        if (!h.ViewModel.Layout.RightDrawerOpen)
        {
            h.ViewModel.Layout.ToggleRightDrawerCommand.Execute(null);
            GuiTestHarness.PumpUi();
        }

        var drawer = GuiTestHarness.FindAll<RightDrawerView>(h.Window).Single();
        Assert.True(drawer.IsVisible);

        var tabs = new (string key, Func<bool> check)[]
        {
            ("home", () => h.ViewModel.Layout.IsHomeTab && h.ViewModel.IsHomePanelVisible),
            ("files", () => h.ViewModel.Layout.IsFilesTab),
            ("git", () => h.ViewModel.Layout.IsGitTab),
            ("plans", () => h.ViewModel.Layout.IsPlansTab),
            ("workflows", () => h.ViewModel.Layout.IsWorkflowsTab),
            ("background", () => h.ViewModel.Layout.IsBackgroundTab),
        };

        foreach (var (key, check) in tabs)
        {
            h.ViewModel.Layout.SetRightDrawerTabCommand.Execute(key);
            GuiTestHarness.PumpUi();
            Assert.True(check(), $"Expected RightDrawer tab '{key}' to be active.");
        }

        // Clicking '+' returns to New Tab ("新标签页") and closing tabs falls back cleanly.
        var newTabBtn = GuiTestHarness.FindById<Button>(h.Window, "DrawerNewTabButton");
        GuiTestHarness.ClickButton(newTabBtn);
        Assert.True(h.ViewModel.IsHomePanelVisible);
        Assert.Contains(h.ViewModel.OpenRightDrawerTabs, t => t.Key == "home" && t.IsActive);

        // Launcher "打开" button for 审查 opens the git tab.
        var openGitBtn = GuiTestHarness.FindById<Button>(h.Window, "DrawerHomeOpenGit");
        GuiTestHarness.ClickButton(openGitBtn);
        Assert.True(h.ViewModel.IsGitPanelVisible);
        Assert.Contains(h.ViewModel.OpenRightDrawerTabs, t => t.Key == "git" && t.IsActive);

        // Closing the active git tab switches back cleanly without leaving an empty tab bar.
        h.ViewModel.CloseRightDrawerTabCommand.Execute("git");
        GuiTestHarness.PumpUi();
        Assert.DoesNotContain(h.ViewModel.OpenRightDrawerTabs, t => t.Key == "git");
        Assert.Contains(h.ViewModel.OpenRightDrawerTabs, t => t.IsActive);
    }

    [AvaloniaFact]
    public async Task T33_T34_Terminal_panel_opens_and_closes_updating_visibility()
    {
        await using var h = await GuiTestHarness.CreateAsync();
        var terminalHost = h.Window.FindControl<Border>("TerminalHost")!;
        var termBtn = GuiTestHarness.FindById<Button>(h.Window, "ToggleTerminalButton");

        var initial = terminalHost.IsHitTestVisible;
        GuiTestHarness.ClickButton(termBtn);
        Assert.Equal(!initial, terminalHost.IsHitTestVisible);
        Assert.Equal(!initial, h.ViewModel.Layout.TerminalVisible);
        Assert.Equal(!initial ? h.ViewModel.Layout.TerminalHeight : 0.0, h.ViewModel.Layout.TerminalAnimatedHeight);

        GuiTestHarness.ClickButton(termBtn);
        Assert.Equal(initial, terminalHost.IsHitTestVisible);
        Assert.Equal(initial, h.ViewModel.Layout.TerminalVisible);
        Assert.Equal(initial ? h.ViewModel.Layout.TerminalHeight : 0.0, h.ViewModel.Layout.TerminalAnimatedHeight);
    }
}
