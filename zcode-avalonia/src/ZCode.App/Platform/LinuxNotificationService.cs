using System.Diagnostics;
using ZCode.Rpc;
using ZCode.Services;

namespace ZCode.App.Platform;

/// <summary>
/// Linux desktop notifications through <c>notify-send</c> (freedesktop). Deliberately minimal:
/// no D-Bus client, no extra dependency. When the binary or a notification daemon is missing the
/// call fails fast and is swallowed, so a headless session never blocks on startup or on a turn.
/// <para>
/// Linux notifications have no click callback: activation is a Windows capability here.
/// </para>
/// </summary>
public sealed class LinuxNotificationService : INotificationService
{
    private readonly IRpcLogger _log;
    private readonly string? _notifySend;

    public LinuxNotificationService(IRpcLogger? logger = null)
    {
        _log = logger ?? NullRpcLogger.Instance;
        _notifySend = FindExecutable("notify-send");
        if (_notifySend is null)
        {
            _log.Log(RpcLogLevel.Info,
                "notify-send not found; desktop notifications degrade to no-op");
        }
    }

    public string Name => "linux.notify-send";

    public bool IsSupported => _notifySend is not null;

    public event Action<TaskNotification>? Activated
    {
        // Never raised on Linux; the event is part of the shared contract.
        add { }
        remove { }
    }

    public Task ShowAsync(TaskNotification notification, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (_notifySend is null || ct.IsCancellationRequested) return Task.CompletedTask;

        try
        {
            var start = new ProcessStartInfo(_notifySend)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            start.ArgumentList.Add("--app-name=ZCode");
            start.ArgumentList.Add("--urgency=normal");
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(notification.Title);
            start.ArgumentList.Add(notification.Body);

            using var process = Process.Start(start);
            if (process is null) return Task.CompletedTask;
            // Fire-and-forget: notify-send exits immediately; a missing daemon must not throw
            // into the UI thread. Wait briefly so the zombie is reaped without blocking a turn.
            _ = Task.Run(() =>
            {
                try
                {
                    process.WaitForExit(2000);
                }
                catch (Exception ex)
                {
                    _log.Log(RpcLogLevel.Info, "notify-send wait failed: " + ex.Message);
                }
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Info, "notify-send failed: " + ex.Message);
        }

        return Task.CompletedTask;
    }

    /// <summary>PATH lookup without spawning a process (cheap, safe on startup).</summary>
    private static string? FindExecutable(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
                // Malformed PATH entry: skip it.
            }
        }

        return null;
    }

    public void Dispose()
    {
    }
}
