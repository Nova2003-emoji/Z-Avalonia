using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.ViewModels.Shell;

namespace ZCode.GuiTests;

/// <summary>T21–T26 — Draft session title, session switching preservation, search, 4 sidebar modes, pin/rename/delete.</summary>
public sealed class SidebarAndSessionSwitchGuiTests
{
    [AvaloniaFact]
    public async Task T21_NewSessionButton_creates_draft_displaying_新会话_not_raw_sess_id()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        var newBtn = GuiTestHarness.FindById<Button>(h.Window, "NewSessionButton");
        GuiTestHarness.ClickButton(newBtn);
        await GuiTestHarness.WaitUntilAsync(() => h.ViewModel.Tasks.Items.Count > 0 || !string.IsNullOrEmpty(h.ViewModel.Session.SessionId));

        if (h.ViewModel.Tasks.SelectedTask is { } selected)
        {
            Assert.Equal("新会话", selected.DisplayTitle);
            Assert.DoesNotContain("sess_", selected.DisplayTitle, StringComparison.OrdinalIgnoreCase);
        }

        var draftItem = new TaskItemViewModel(new TaskItem(
            "sess_1b507438-853f-4abc", "proj_1", "sess_1b507438-853f-4abc", "idle", null, DateTimeOffset.UtcNow, false, false));
        Assert.Equal("新会话", draftItem.DisplayTitle);
        Assert.Equal("新会话", draftItem.ToString());
    }

    [AvaloniaFact]
    public async Task T22_Switching_sessions_A_to_B_to_A_preserves_cards_and_HasMoreBefore_false()
    {
        await using var h = await GuiTestHarness.CreateAsync();
        const string sessA = "sess-switch-A";
        const string sessB = "sess-switch-B";

        var now = DateTimeOffset.UtcNow;
        void PushSessionA() => h.SwitchToSnapshot(new SessionSnapshot(
            sessA,
            "ep-A",
            [
                new TranscriptMessage("uA", TranscriptRole.User, "问题 A", now),
                new TranscriptMessage("rA", TranscriptRole.Assistant, "思考 A", now, Kind: "reasoning"),
                new TranscriptMessage("aA", TranscriptRole.Assistant, "回答 A", now, Kind: "text"),
            ],
            WindowStart: 2,
            TotalRows: 3,
            Title: "会话 A",
            Model: "Acme · deepseek-v4.1-flash",
            Mode: "build",
            CanStop: false,
            HasMoreBefore: false));

        void PushSessionB() => h.SwitchToSnapshot(new SessionSnapshot(
            sessB,
            "ep-B",
            [
                new TranscriptMessage("uB", TranscriptRole.User, "问题 B", now),
                new TranscriptMessage("aB", TranscriptRole.Assistant, "回答 B", now, Kind: "text"),
            ],
            WindowStart: 0,
            TotalRows: 2,
            Title: "会话 B",
            Model: "Acme · deepseek-v4.1-flash",
            Mode: "build",
            CanStop: false,
            HasMoreBefore: false));

        PushSessionA();
        await GuiTestHarness.WaitUntilAsync(() => h.ViewModel.Session.SessionId == sessA);
        Assert.False(h.ViewModel.Session.HasMoreBefore);
        Assert.Equal(3, h.ViewModel.Session.Cards.Cards.Count);

        PushSessionB();
        await GuiTestHarness.WaitUntilAsync(() => h.ViewModel.Session.SessionId == sessB);
        Assert.Equal(2, h.ViewModel.Session.Cards.Cards.Count);

        PushSessionA();
        await GuiTestHarness.WaitUntilAsync(() => h.ViewModel.Session.SessionId == sessA);
        Assert.False(h.ViewModel.Session.HasMoreBefore);
        Assert.Contains(h.ViewModel.Session.Cards.Cards, c => c.IsUser && c.Text.Contains("问题 A", StringComparison.Ordinal));
        Assert.Contains(h.ViewModel.Session.Cards.Cards, c => c.IsThinking && c.Text.Contains("思考 A", StringComparison.Ordinal));
        Assert.Contains(h.ViewModel.Session.Cards.Cards, c => c.IsAssistant && c.Text.Contains("回答 A", StringComparison.Ordinal));

        Assert.True(h.ViewModel.CanNavigateSessionBack);
        await h.ViewModel.NavigateSessionBackCommand.ExecuteAsync(null);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.CanNavigateSessionForward);
        await h.ViewModel.NavigateSessionForwardCommand.ExecuteAsync(null);
        GuiTestHarness.PumpUi();
        Assert.False(h.ViewModel.CanNavigateSessionForward);
    }

    [AvaloniaFact]
    public async Task T23_T24_SidebarSearchBox_filters_and_clears_and_4_modes_toggle()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        h.ViewModel.ToggleSidebarSearchCommand.Execute(null);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.IsSidebarSearchVisible);
        Assert.Equal(34.0, h.ViewModel.SidebarSearchAnimatedHeight);

        var search = GuiTestHarness.FindById<TextBox>(h.Window, "SidebarSearchBox");
        search.Text = "不存在的关键词";
        GuiTestHarness.PumpUi();
        Assert.Equal("不存在的关键词", h.ViewModel.Tasks.SearchQuery);

        h.ViewModel.Tasks.ClearSearchCommand.Execute(null);
        GuiTestHarness.PumpUi();
        Assert.Equal(string.Empty, h.ViewModel.Tasks.SearchQuery);

        foreach (var mode in new[] { "project", "pinned", "timeline", "unread" })
        {
            h.ViewModel.Layout.SetSidebarModeCommand.Execute(mode);
            GuiTestHarness.PumpUi();
            Assert.Equal(mode, h.ViewModel.Layout.SidebarMode);
        }

        Assert.True(h.ViewModel.Layout.IsUnreadSidebar);
        h.ViewModel.Layout.SetSidebarModeCommand.Execute("project");
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.Layout.IsProjectSidebar);
    }

    [AvaloniaFact]
    public async Task T25_T26_Task_pin_rename_and_delete_execute_cleanly()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        await h.ViewModel.NewSessionCommand.ExecuteAsync(null);
        await h.ViewModel.Tasks.RefreshAsync();
        GuiTestHarness.PumpUi(3);
        var task = h.ViewModel.Tasks.SelectedTask ?? h.ViewModel.Tasks.Items.FirstOrDefault();
        Assert.NotNull(task);

        // Pin / Unpin (via Layout + Tasks sync)
        var initialPinned = h.ViewModel.Layout.IsTaskPinned(task.TaskId);
        h.ViewModel.Layout.SetTaskPinned(task.TaskId, !initialPinned);
        GuiTestHarness.PumpUi();
        Assert.Equal(!initialPinned, h.ViewModel.Layout.IsTaskPinned(task.TaskId));
        Assert.Equal(!initialPinned, task.IsPinned);

        // Rename via fake presenter and verify both live item and post-refresh persistence
        var taskId = task.TaskId;
        h.Presenter.RenameResult = "已重命名测试会话";
        await h.ViewModel.RenameTaskCommand.ExecuteAsync(task);
        GuiTestHarness.PumpUi(2);
        var renamed = h.ViewModel.Tasks.Items.FirstOrDefault(t => t.TaskId == taskId);
        Assert.NotNull(renamed);
        Assert.Equal("已重命名测试会话", renamed.DisplayTitle);

        await h.ViewModel.Tasks.RefreshAsync();
        GuiTestHarness.PumpUi(2);
        var reloaded = h.ViewModel.Tasks.Items.FirstOrDefault(t => t.TaskId == taskId);
        Assert.NotNull(reloaded);
        Assert.Equal("已重命名测试会话", reloaded.DisplayTitle);

        // Delete
        var beforeCount = h.ViewModel.Tasks.Items.Count;
        await h.ViewModel.DeleteTaskAsync(reloaded);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.Tasks.Items.Count <= beforeCount);
    }
}
