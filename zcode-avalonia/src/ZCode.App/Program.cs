using System.Text;
using Avalonia;
using TKCode.Arc;
using ZCode.App.Platform;
using ZCode.Domain.Platform;
using ZCode.Services;

namespace ZCode.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Windows pipes default to the OEM code page, which garbles Chinese log lines when stdout
        // is redirected. There may be no console handle (GUI launch / detached service), so this
        // must never be fatal.
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // No console, or the platform does not expose a writable console encoding.
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                Console.Error.WriteLine($"[fatal] AppDomain.UnhandledException terminating={e.IsTerminating}: {e.ExceptionObject}");
                Console.Error.Flush();
            }
            catch { }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try
            {
                Console.Error.WriteLine($"[error] TaskScheduler.UnobservedTaskException: {e.Exception}");
                Console.Error.Flush();
            }
            catch { }
        };

        // Portable mode (portable.flag / --portable / ZCODE_PORTABLE=1): redirect all ZCode data,
        // host SQLite DB, client plugins, and single-instance locks into <AppDir>/data/ BEFORE
        // any startup service resolves user profile paths.
        var portable = PortableRuntime.Initialize(args, AppContext.BaseDirectory);

        StartupProbe.Log(portable.IsPortable ? "process-start-portable" : "process-start");

        // Single instance: the first process owns the profile; a later one forwards its deep link
        // and exits. The lock/handoff files live under the per-user application data directory.
        var deepLink = args.FirstOrDefault(arg =>
            arg.StartsWith("zcode://", StringComparison.OrdinalIgnoreCase));
        SingleInstance? instance = null;
        if (!SingleInstance.TryAcquire(DeepLinkQueue.InstanceDirectory, deepLink, out instance))
        {
            StartupProbe.Log("instance-secondary");
            return;
        }

        try
        {
            if (instance is not null) DeepLinkQueue.Attach(instance);
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            instance?.Dispose();
            StartupProbe.Log("process-end");
        }
    }

    // Avalonia configuration; also used by the designer.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .UseArc(arc => arc
                // Selective registration: only the Arc components this shell actually uses, so the
                // rest of the design system is trimmed out of the AOT image (README: "Allows
                // NativeAOT and ILLink trimming to drop unused components").
                .UseArcControls(controls => controls
                    .UseButton()
                    .UseBadge()
                    .UseCard())
                // Fenced code blocks get Monarch syntax highlighting (pure .NET, no TextMate or
                // native libraries). The coding client needs highlighted code, and the release
                // gate keeps NativeAOT at zero IL/trim warnings with this registration on.
                .UseArcHighlighting())
            .LogToTrace();
}
