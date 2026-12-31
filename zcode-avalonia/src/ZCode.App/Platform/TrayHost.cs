using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace ZCode.App.Platform;

/// <summary>
/// Tray icon with 显示 / 隐藏 / 退出. Headless or StatusNotifier-less environments (Xvfb, minimal
/// containers, locked-down desktops) must not block startup: every failure is logged and skipped.
/// </summary>
public static class TrayHost
{
    public static IDisposable? TryAttach(Application app, Window window)
    {
        if (Environment.GetEnvironmentVariable("ZCODE_DISABLE_TRAY") is { Length: > 0 }) return null;
#if ZCODE_DEV_HARNESS
        // The E2E harness never shows a tray icon (headless runs must be reproducible).
        if (string.Equals(Environment.GetEnvironmentVariable("ZCODE_E2E"), "1", StringComparison.Ordinal)) return null;
#endif

        try
        {
            var show = new NativeMenuItem("显示主窗口");
            show.Click += (_, _) =>
            {
                window.Show();
                window.WindowState = WindowState.Normal;
                window.Activate();
            };

            var hide = new NativeMenuItem("隐藏到托盘");
            hide.Click += (_, _) => window.Hide();

            var quit = new NativeMenuItem("退出");
            quit.Click += (_, _) => window.Close();

            var menu = new NativeMenu();
            menu.Items.Add(show);
            menu.Items.Add(hide);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(quit);

            var tray = new TrayIcon
            {
                ToolTipText = "ZCode",
                Menu = menu,
                IsVisible = true,
            };
            if (BuildIcon() is { } icon) tray.Icon = icon;
            tray.Clicked += (_, _) =>
            {
                if (!window.IsVisible) window.Show();
                window.WindowState = WindowState.Normal;
                window.Activate();
            };

            TrayIcon.SetIcons(app, new TrayIcons { tray });
            return new TrayHandle(app, tray);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[tray] unavailable, continuing without a tray icon: " + ex.Message);
            return null;
        }
    }

    /// <summary>Loads the bundled app icon (AOT-safe embedded resource), falling back to a procedural icon.</summary>
    private static WindowIcon? BuildIcon()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://ZCode.App/Assets/icon.png"));
            return new WindowIcon(stream);
        }
        catch
        {
            // Fall through to procedural fallback below.
        }

        try
        {
            const int size = 16;
            var bitmap = new WriteableBitmap(
                new PixelSize(size, size),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul);
            using (var frame = bitmap.Lock())
            {
                var pixels = new byte[size * size * 4];
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        var offset = (y * size + x) * 4;
                        // Rounded-ish square in the Arc accent blue.
                        var edge = x is 0 or size - 1 || y is 0 or size - 1;
                        pixels[offset + 0] = (byte)(edge ? 0x60 : 0xC8); // B
                        pixels[offset + 1] = (byte)(edge ? 0x40 : 0x88); // G
                        pixels[offset + 2] = (byte)(edge ? 0x10 : 0x28); // R
                        pixels[offset + 3] = 0xFF;                        // A
                    }
                }

                Marshal.Copy(pixels, 0, frame.Address, pixels.Length);
            }

            return new WindowIcon(bitmap);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[tray] icon generation failed: " + ex.Message);
            return null;
        }
    }

    private sealed class TrayHandle(Application app, TrayIcon tray) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                TrayIcon.SetIcons(app, new TrayIcons());
                tray.Dispose();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[tray] dispose failed: " + ex.Message);
            }
        }
    }
}
