using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// M6.1: automation / off-peak management + desktop task notifications, exercised over the
/// offline Mock host (transport → RPC → service → view model) so no Rust binary is needed.
/// </summary>
public sealed class M61AutomationNotificationTests
{
    [Fact]
    public async Task Automation_and_offpeak_lifecycle_round_trips_through_the_view_model()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var vm = new AutomationOffPeakViewModel(stack.AutomationOffPeak);
        Assert.True(vm.IsAvailable);

        await vm.LoadAsync();
        Assert.Single(vm.OffPeakTasks);
        Assert.Contains("取号不可用", vm.OffPeakSupportText, StringComparison.Ordinal);

        // Create → pause → resume → save → delete.
        vm.Title = "夜间构建";
        vm.Prompt = "run the nightly build";
        vm.CronExpr = "0 2 * * *";
        vm.WorkspacePath = "/mock/workspace";
        await vm.CreateAsync();
        var created = Assert.Single(vm.Automations);
        Assert.Equal("夜间构建", created.Title);
        Assert.Contains("夜间构建", vm.StatusText, StringComparison.Ordinal);

        vm.SelectedAutomation = created;
        await vm.PauseAsync();
        Assert.False(vm.SelectedAutomation!.Enabled);
        Assert.Equal("paused", vm.SelectedAutomation.Automation.LifecycleStatus);

        await vm.ResumeAsync();
        Assert.True(vm.SelectedAutomation!.Enabled);

        vm.SelectedAutomation.Title = "夜间构建 v2";
        await vm.SaveAsync();
        Assert.Equal("夜间构建 v2", vm.SelectedAutomation.Title);

        await vm.RunNowAsync();
        Assert.Contains("已排队运行", vm.StatusText, StringComparison.Ordinal);

        await vm.DeleteAsync();
        Assert.Empty(vm.Automations);

        // Off-peak: pause → resume → rename → delete; creation is intentionally not offered.
        var offPeak = Assert.Single(vm.OffPeakTasks);
        vm.SelectedOffPeak = offPeak;
        await vm.PauseOffPeakAsync();
        Assert.Equal("paused", vm.SelectedOffPeak!.Task.Status);
        await vm.ResumeOffPeakAsync();
        Assert.Equal("queued", vm.SelectedOffPeak!.Task.Status);

        vm.OffPeakTitle = "夜间整理 v2";
        await vm.SaveOffPeakAsync();
        Assert.Equal("夜间整理 v2", vm.SelectedOffPeak!.Task.Title);

        await vm.DeleteOffPeakAsync();
        Assert.Empty(vm.OffPeakTasks);
    }

    [Fact]
    public async Task Offpeak_support_reports_the_honest_local_boundary()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var support = await stack.AutomationOffPeak.GetOffPeakSupportAsync();
        Assert.False(support.Supported);
        Assert.False(support.TicketService);
        Assert.Contains("pause", support.LocalCapabilities);
    }

    [Fact]
    public async Task Creating_an_automation_requires_a_title_and_prompt()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        await Assert.ThrowsAsync<ArgumentException>(() =>
            stack.AutomationOffPeak.CreateAutomationAsync(new AutomationSaveParams
            {
                Title = "only title",
                Prompt = string.Empty,
                CronExpr = "* * * * *",
            }));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            stack.AutomationOffPeak.CreateAutomationAsync(new AutomationSaveParams
            {
                Title = "no schedule",
                Prompt = "run",
            }));
    }

    [Fact]
    public async Task Notification_event_payload_deserializes_and_drives_the_shell()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var presenter = new FakePresenter();
        var feed = new FakeNotificationFeed();
        using var vm = new MainViewModel(
            new CoreHostServices(stack.Host, stack.Projects, stack.Tasks, stack.Sessions, stack.Interactions, stack.AuthModels),
            presenter,
            new WorkspaceFeatureServices(Notifications: feed));
        await vm.InitializeCommand.ExecuteAsync(null);
        Assert.True(vm.IsConnected);

        var received = new List<TaskNotification>();
        vm.NotificationReceived += received.Add;

        // The feed hands over what hostd emits; the view model only counts/forwards it.
        var dto = JsonSerializer.Deserialize(
            """{"id":"turn_completed-1","kind":"turn_completed","title":"夜间任务","body":"回合已完成","taskId":"sess_x","sessionId":"sess_x","workspacePath":"/ws"}""",
            ZCodeJson.Info<TaskNotificationDto>())!;
        Assert.Equal("turn_completed", dto.Kind);
        feed.Emit(TaskNotification.From(dto));

        Assert.Equal(1, vm.NotificationCount);
        Assert.Equal("turn_completed", vm.LastNotificationKind);
        Assert.Equal("sess_x", vm.LastNotificationSessionId);
        Assert.Single(received);

        // Focus reporting is what lets hostd suppress the visible session.
        await vm.ReportNotificationFocusAsync(false);
        Assert.False(vm.IsSessionForeground);
        Assert.Contains(feed.FocusReports, report => !report.Focused);

        // Notification click → switch to the task's session (resume via draftSessionId).
        Assert.True(await vm.ActivateSessionAsync("sess_notified", "/mock/workspace"));
        Assert.Equal("sess_notified", vm.Session.SessionId);
        Assert.Contains(feed.FocusReports,
            report => report.SessionId == "sess_notified" && report.Focused);
    }

    [Fact]
    public void Probe_notification_sink_is_importable_by_the_harness_contract()
    {
        // Wire guard: every kind hostd may emit maps to a known notification kind.
        foreach (var kind in new[]
                 {
                     "turn_completed", "permission_required", "ask_user", "automation_completed",
                 })
        {
            var notification = new TaskNotification(
                "id", kind, "t", "b", "task", "sess", "/ws");
            Assert.Equal(kind is "permission_required" or "ask_user", notification.IsPermission);
            Assert.Equal(kind == "automation_completed", notification.IsAutomation);
        }
    }

    private sealed class FakeNotificationFeed : ITaskNotificationFeed
    {
        public event Action<TaskNotification>? Received;

        public List<(string? SessionId, bool Focused)> FocusReports { get; } = [];

        public void Emit(TaskNotification notification) => Received?.Invoke(notification);

        public Task ReportFocusAsync(string? sessionId, bool focused, CancellationToken ct = default)
        {
            FocusReports.Add((sessionId, focused));
            return Task.CompletedTask;
        }
    }
}
