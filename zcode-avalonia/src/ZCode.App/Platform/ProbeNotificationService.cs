using ZCode.Services;

#if ZCODE_DEV_HARNESS

namespace ZCode.App.Platform;

/// <summary>
/// Notification sink used by headless E2E and <c>ZCODE_NOTIFICATIONS=off</c>: records what would
/// have been shown so the harness can assert <c>evt.notification.task</c> end-to-end without a
/// desktop daemon, and can simulate a click to exercise focus/activation.
/// </summary>
public sealed class ProbeNotificationService : INotificationService
{
    private readonly object _gate = new();
    private readonly List<TaskNotification> _shown = [];

    public string Name => "probe";

    public bool IsSupported => true;

    public event Action<TaskNotification>? Activated;

    public IReadOnlyList<TaskNotification> Shown
    {
        get
        {
            lock (_gate) return _shown.ToArray();
        }
    }

    public Task ShowAsync(TaskNotification notification, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        lock (_gate)
        {
            _shown.Add(notification);
            NotificationProbe.Record(notification);
        }

        Console.Error.WriteLine(
            $"[notification] probe {notification.Kind}: {notification.Title} — {notification.Body}");
        return Task.CompletedTask;
    }

    /// <summary>Simulate the user clicking the most recent notification (E2E / unit tests).</summary>
    public TaskNotification? SimulateClick()
    {
        TaskNotification? last;
        lock (_gate) last = _shown.Count == 0 ? null : _shown[^1];
        if (last is null) return null;
        Activated?.Invoke(last);
        return last;
    }

    public void Dispose()
    {
    }
}

/// <summary>Process-wide probe buffer readable by the E2E harness (no reflection, plain list).</summary>
public static class NotificationProbe
{
    private static readonly object Gate = new();
    private static readonly List<TaskNotification> Items = [];

    public static void Record(TaskNotification notification)
    {
        lock (Gate) Items.Add(notification);
    }

    public static IReadOnlyList<TaskNotification> Snapshot()
    {
        lock (Gate) return Items.ToArray();
    }

    public static void Clear()
    {
        lock (Gate) Items.Clear();
    }
}

#endif
