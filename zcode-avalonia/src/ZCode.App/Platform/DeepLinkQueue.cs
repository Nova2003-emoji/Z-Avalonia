using System.Collections.Concurrent;
using ZCode.Domain.Platform;
using ZCode.Services;

namespace ZCode.App.Platform;

/// <summary>
/// Startup deep-link queue. A secondary instance forwards its <c>zcode://</c> link to the primary
/// over <see cref="SingleInstance"/>; links that arrive before the main window is ready are
/// queued here and drained when the handler is installed.
/// </summary>
public static class DeepLinkQueue
{
    private static readonly ConcurrentQueue<string> Pending = new();
    private static Action<string>? _handler;

    /// <summary>Profile directory used for the instance lock/port files.</summary>
    public static string InstanceDirectory
    {
        get
        {
            var portableDir = PortableRuntime.GetActivePortableDir();
            if (!string.IsNullOrWhiteSpace(portableDir))
            {
                return Path.Combine(portableDir, "instance");
            }

            var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(root))
            {
                root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }

            if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
            return Path.Combine(root, "ZCode", "instance");
        }
    }

    public static void Attach(SingleInstance instance)
    {
        instance.SetHandler(line =>
        {
            var handler = _handler;
            if (handler is null)
            {
                Pending.Enqueue(line);
                return;
            }

            handler(line);
        });
    }

    public static void SetHandler(Action<string> handler)
    {
        _handler = handler;
        while (Pending.TryDequeue(out var line)) handler(line);
    }
}
