using ZCode.Rpc;
using ZCode.Services;

namespace ZCode.App.Platform;

/// <summary>
/// Cross-platform desktop notification sink for <c>evt.notification.task</c>.
/// <para>
/// hostd decides *when* a notification is warranted (background session, idle window); this
/// abstraction only presents it. Click activation is supported where the platform allows it
/// (Windows balloon/toast); Linux uses <c>notify-send</c> and degrades silently when no desktop
/// notification daemon exists.
/// </para>
/// </summary>
public interface INotificationService : IDisposable
{
    /// <summary>Diagnostic name, e.g. <c>win32.balloon</c>, <c>linux.notify-send</c>, <c>probe</c>.</summary>
    string Name { get; }

    /// <summary>False when no OS notification path exists; <see cref="ShowAsync"/> becomes a no-op.</summary>
    bool IsSupported { get; }

    /// <summary>Present one notification. Never throws and never blocks the UI thread.</summary>
    Task ShowAsync(TaskNotification notification, CancellationToken ct = default);

    /// <summary>Raised when the user clicks a notification (Windows only).</summary>
    event Action<TaskNotification>? Activated;
}

/// <summary>
/// Picks the platform implementation. Headless E2E and <c>ZCODE_NOTIFICATIONS=off</c> use the
/// probe so a test run never opens real popups (and never blocks on a missing daemon).
/// </summary>
public static class NotificationServiceFactory
{
    public static INotificationService Create(IRpcLogger? logger = null)
    {
        var mode = Environment.GetEnvironmentVariable("ZCODE_NOTIFICATIONS");
#if ZCODE_DEV_HARNESS
        if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mode, "probe", StringComparison.OrdinalIgnoreCase) ||
            E2eHarness.Enabled)
        {
            return new ProbeNotificationService();
        }
#else
        // Production image: the probe harness is not compiled in; "off" silences notifications and
        // any other platform fallback is a no-op sink instead of a recording probe.
        if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
        {
            return new NullNotificationService();
        }
#endif

        if (OperatingSystem.IsWindows())
        {
            return new WindowsNotificationService(logger);
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxNotificationService(logger);
        }

#if ZCODE_DEV_HARNESS
        return new ProbeNotificationService();
#else
        return new NullNotificationService();
#endif
    }
}

/// <summary>
/// No-op sink for <c>ZCODE_NOTIFICATIONS=off</c> and platforms without a native implementation in
/// production builds. Unlike the probe it records nothing, so no notification content is retained.
/// </summary>
public sealed class NullNotificationService : INotificationService
{
    public string Name => "noop";

    public bool IsSupported => false;

    // Explicit no-op accessors: notifications are never presented, so the event is never raised
    // (an auto-event here would be an unused-field warning CS0067).
    public event Action<TaskNotification>? Activated
    {
        add { }
        remove { }
    }

    public Task ShowAsync(TaskNotification notification, CancellationToken ct = default) =>
        Task.CompletedTask;

    public void Dispose()
    {
    }
}
