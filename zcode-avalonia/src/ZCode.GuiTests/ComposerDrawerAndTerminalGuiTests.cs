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

        // Opening a Markdown file creates its own dedicated tab with rendered Markdown preview,
        // while keeping the Files explorer tab open for one-click return.
        await h.ViewModel.OpenFilesCommand.ExecuteAsync(null);
        await h.ViewModel.Files.OpenFileAsync("README.md");
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.IsFileViewerPanelVisible);
        Assert.False(h.ViewModel.IsFilesPanelVisible);
        Assert.Contains(h.ViewModel.OpenRightDrawerTabs, t => t.Key == "files" && !t.IsActive);
        Assert.Contains(h.ViewModel.OpenRightDrawerTabs, t => t.Key == "file:README.md" && t.IsActive && t.Title == "README.md");
        Assert.NotNull(h.ViewModel.ActiveFileTab);
        Assert.True(h.ViewModel.ActiveFileTab!.ShowMarkdownPreview);

        // Closing the file tab removes it cleanly and falls back to an active drawer tab,
        // and selecting the Files tab returns immediately to the directory explorer.
        h.ViewModel.CloseRightDrawerTabCommand.Execute("file:README.md");
        GuiTestHarness.PumpUi();
        Assert.False(h.ViewModel.IsFileViewerPanelVisible);
        Assert.DoesNotContain(h.ViewModel.OpenRightDrawerTabs, t => t.Key == "file:README.md");
        Assert.Contains(h.ViewModel.OpenRightDrawerTabs, t => t.IsActive);

        h.ViewModel.SelectRightDrawerTabCommand.Execute("files");
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.IsFilesPanelVisible);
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

    [AvaloniaFact]
    public async Task T35_Input_queue_strip_renders_coexists_with_Stop_and_buttons_work()
    {
        await using var h = await GuiTestHarness.CreateAsync();
        var sessionId = h.ViewModel.Session.SessionId!;

        var queueStrip = GuiTestHarness.FindById<Border>(h.Window, "InputQueueStrip");
        var sendBtn = GuiTestHarness.FindById<Button>(h.Window, "SendButton");
        var queueBtn = GuiTestHarness.FindById<Button>(h.Window, "QueueButton");
        var stopBtn = GuiTestHarness.FindById<Button>(h.Window, "StopButton");
        var input = GuiTestHarness.FindById<TextBox>(h.Window, "ComposerInput");

        Assert.False(queueStrip.IsVisible);
        Assert.True(sendBtn.IsVisible);
        Assert.False(queueBtn.IsVisible);
        Assert.False(stopBtn.IsVisible);

        // Simulate an active streaming turn: both QueueButton and StopButton are accessible.
        h.ViewModel.Session.ApplyDelta(new ZCode.Domain.Models.TranscriptDelta(
            sessionId,
            string.Empty,
            ZCode.Domain.Models.TranscriptDeltaKind.TurnStart,
            null,
            null,
            ZCode.Domain.Models.TranscriptRole.Assistant,
            IsFinal: false));
        GuiTestHarness.PumpUi();

        Assert.True(h.ViewModel.Session.IsStreaming);
        Assert.False(sendBtn.IsVisible);
        Assert.True(queueBtn.IsVisible);
        Assert.True(stopBtn.IsVisible);
        Assert.False(queueBtn.IsEnabled);

        // Type first follow-up and click QueueButton.
        h.ViewModel.Composer.Text = "第一条排队消息";
        GuiTestHarness.PumpUi();
        Assert.True(queueBtn.IsEnabled);
        GuiTestHarness.ClickButton(queueBtn);

        Assert.True(queueStrip.IsVisible);
        Assert.Equal(string.Empty, input.Text ?? string.Empty);
        var countLabel = GuiTestHarness.FindById<TextBlock>(h.Window, "InputQueueCountLabel");
        Assert.Equal("待发送队列 (1)", countLabel.Text);

        // Attach a file, type second follow-up, click QueueButton.
        h.ViewModel.Composer.AddAttachment(new AttachmentRefDto
        {
            Ref = "att-gui-q2",
            FileName = "plan.md",
            Mime = "text/markdown",
            Bytes = 64,
        });
        h.ViewModel.Composer.Text = "第二条排队消息";
        GuiTestHarness.PumpUi();
        GuiTestHarness.ClickButton(queueBtn);

        Assert.Equal("待发送队列 (2)", countLabel.Text);
        Assert.Equal(["第一条排队消息", "第二条排队消息"],
            h.ViewModel.Composer.QueuedMessages.Select(q => q.Text));

        // Click Move Up on the second item -> reorders to front.
        var moveUpButtons = GuiTestHarness.FindAll<Button>(queueStrip)
            .Where(b => string.Equals(Avalonia.Automation.AutomationProperties.GetAutomationId(b),
                "QueueItemMoveUpButton", StringComparison.Ordinal) && b.IsVisible)
            .ToList();
        Assert.Single(moveUpButtons);
        GuiTestHarness.ClickButton(moveUpButtons[0]);
        Assert.Equal(["第二条排队消息", "第一条排队消息"],
            h.ViewModel.Composer.QueuedMessages.Select(q => q.Text));

        // Click Stop -> pauses queue without discarding items, shows paused badge and Resume button.
        GuiTestHarness.ClickButton(stopBtn);
        await GuiTestHarness.WaitUntilAsync(() => !h.ViewModel.Session.IsStreaming);

        var pausedBadge = GuiTestHarness.FindById<Border>(h.Window, "InputQueuePausedBadge");
        var resumeBtn = GuiTestHarness.FindById<Button>(h.Window, "InputQueueResumeButton");
        Assert.True(pausedBadge.IsVisible);
        Assert.True(resumeBtn.IsVisible);
        Assert.Equal(2, h.ViewModel.Composer.QueuedCount);

        // Click Edit on the first item ("第二条排队消息") -> moves text + attachment back to ComposerInput.
        var editButtons = GuiTestHarness.FindAll<Button>(queueStrip)
            .Where(b => string.Equals(Avalonia.Automation.AutomationProperties.GetAutomationId(b),
                "QueueItemEditButton", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, editButtons.Count);
        GuiTestHarness.ClickButton(editButtons[0]);

        Assert.Equal("第二条排队消息", h.ViewModel.Composer.Text);
        Assert.Single(h.ViewModel.Composer.PendingAttachments);
        Assert.Equal(1, h.ViewModel.Composer.QueuedCount);

        // Click Clear -> empties queue and hides strip.
        var clearBtn = GuiTestHarness.FindById<Button>(h.Window, "InputQueueClearButton");
        GuiTestHarness.ClickButton(clearBtn);
        Assert.False(h.ViewModel.Composer.HasQueuedMessages);
        Assert.False(queueStrip.IsVisible);
    }
}
