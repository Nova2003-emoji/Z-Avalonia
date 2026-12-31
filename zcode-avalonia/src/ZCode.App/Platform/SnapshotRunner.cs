using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ZCode.App.Views;
using ZCode.ViewModels.Shell;

#if ZCODE_DEV_HARNESS

namespace ZCode.App.Platform;

/// <summary>
/// Headless screenshot mode (<c>ZCODE_SNAPSHOT_DIR=&lt;dir&gt;</c>). Drives the real shell into a
/// deterministic state, renders the live Avalonia visual tree with <see cref="RenderTargetBitmap"/>
/// and exits with code 0. No platform screenshot tool (scrot/import/Windows Snipping) is involved,
/// so the same code path works on Linux/Xvfb and Windows.
/// </summary>
public static class SnapshotRunner
{
    public static bool Enabled =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ZCODE_SNAPSHOT_DIR"));

    public static void Begin(IClassicDesktopStyleApplicationLifetime lifetime, Window mainWindow,
        MainViewModel viewModel)
    {
        Dispatcher.UIThread.Post(
            () => _ = RunAsync(lifetime, mainWindow, viewModel),
            DispatcherPriority.Background);
    }

    private static async Task RunAsync(IClassicDesktopStyleApplicationLifetime lifetime, Window mainWindow,
        MainViewModel viewModel)
    {
        try
        {
            var directory = Environment.GetEnvironmentVariable("ZCODE_SNAPSHOT_DIR")!;
            Directory.CreateDirectory(directory);

            // Wait for the shell's own InitializeCommand (wired to MainWindow.Opened) to finish.
            var ready = await WaitAsync(
                () => viewModel.IsConnected && !viewModel.IsBusy && viewModel.Session.HasSession,
                TimeSpan.FromSeconds(60));
            if (!ready)
            {
                Console.Error.WriteLine("[snapshot] shell did not become ready; rendering current state");
            }

            var layout = viewModel.Layout;
            layout.SidebarVisible = true;
            layout.SidebarWidth = 264;
            layout.SidebarMode = "project";
            layout.RightDrawerOpen = true;
            layout.RightDrawerTab = "git";
            layout.RightDrawerWidth = 420;
            layout.TerminalVisible = false;
            layout.StatusBarVisible = true;
            layout.StatusBarStyle = "default";

            // 1) main-light-1280x800.png
            await SetWindowSizeAsync(mainWindow, 1280, 800);
            layout.ThemeMode = "light";
            await SettleAsync(900);
            Save(mainWindow, Path.Combine(directory, "main-light-1280x800.png"));

            // 1b) context-popover-light.png (real rendered ContextInspectorPopup card)
            viewModel.Context.IsPopoverOpen = true;
            await SettleAsync(450);
            SaveControl(
                mainWindow.FindControl<ZCode.App.Views.Shell.ComposerView>("Composer")
                    ?.FindControl<Avalonia.Controls.Primitives.Popup>("ContextInspectorPopup")
                    ?.Child,
                Path.Combine(directory, "context-popover-light.png"));
            viewModel.Context.IsPopoverOpen = false;
            await SettleAsync(150);

            // 2) main-dark-1280x800.png
            layout.ThemeMode = "dark";
            await SettleAsync(700);
            Save(mainWindow, Path.Combine(directory, "main-dark-1280x800.png"));

            // 3) main-dark-drawer-1600x960.png (wide layout, files drawer, status bar pills)
            await SetWindowSizeAsync(mainWindow, 1600, 960);
            layout.RightDrawerTab = "files";
            layout.StatusBarStyle = "pill";
            await SettleAsync(900);
            Save(mainWindow, Path.Combine(directory, "main-dark-drawer-1600x960.png"));

            // 3b) file-tab-markdown-light/dark + source mode previews (dedicated file tabs + rendered Markdown)
            await SetWindowSizeAsync(mainWindow, 1280, 800);
            layout.ThemeMode = "light";
            layout.RightDrawerWidth = 480;
            layout.StatusBarStyle = "default";
            await viewModel.Files.OpenFileAsync("src/ZCode.App/Views/Shell/TitleBarView.axaml.cs");
            await viewModel.Files.OpenFileAsync("README.md");
            await SettleAsync(800);
            Save(mainWindow, Path.Combine(directory, "file-tab-markdown-light-1280x800.png"));

            layout.ThemeMode = "dark";
            await SettleAsync(700);
            Save(mainWindow, Path.Combine(directory, "file-tab-markdown-dark-1280x800.png"));

            layout.ThemeMode = "light";
            viewModel.ActiveFileTab?.SwitchToSourceCommand.Execute(null);
            await SettleAsync(500);
            Save(mainWindow, Path.Combine(directory, "file-tab-source-light-1280x800.png"));
            viewModel.ActiveFileTab?.SwitchToPreviewCommand.Execute(null);

            // 3c) drawer-home-light-1600x960.png (wide 2-column New Tab launcher with recent file)
            await SetWindowSizeAsync(mainWindow, 1600, 960);
            layout.ThemeMode = "light";
            layout.RightDrawerWidth = 600;
            viewModel.SelectRightDrawerTabCommand.Execute("home");
            await SettleAsync(700);
            Save(mainWindow, Path.Combine(directory, "drawer-home-light-1600x960.png"));

            // 3c) drawer-home-dark-1280x800.png (compact 1-column New Tab launcher)
            layout.ThemeMode = "dark";
            layout.RightDrawerWidth = 420;
            await SetWindowSizeAsync(mainWindow, 1280, 800);
            await SettleAsync(700);
            Save(mainWindow, Path.Combine(directory, "drawer-home-dark-1280x800.png"));

            // 4) command-palette-dark-1280x800.png (Ctrl+K command center overlay).
            await SetWindowSizeAsync(mainWindow, 1280, 800);
            layout.RightDrawerTab = "git";
            layout.StatusBarStyle = "default";
            viewModel.CommandPalette.Open();
            await SettleAsync(700);
            Save(mainWindow, Path.Combine(directory, "command-palette-dark-1280x800.png"));
            viewModel.CommandPalette.Close();
            await SettleAsync(200);

            // 5-6) settings-light-1280x800.png + settings-dark-1280x800.png + plugins-light-1280x800.png
            await SetWindowSizeAsync(mainWindow, 1280, 800);
            layout.ThemeMode = "light";
            await viewModel.OpenSettingsAtCommand.ExecuteAsync("basics");
            await SettleAsync(1000);
            Save(mainWindow, Path.Combine(directory, "settings-light-1280x800.png"));

            layout.ThemeMode = "dark";
            await SettleAsync(700);
            Save(mainWindow, Path.Combine(directory, "settings-dark-1280x800.png"));

            // 6) settings-stats-dark-1280x800.png (usage + statistics detail center).
            viewModel.Settings.SelectSection("data");
            try
            {
                await viewModel.Settings.UsageDetail.RefreshCommand.ExecuteAsync(null);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[snapshot] usage detail refresh failed: " + ex.Message);
            }

            await SettleAsync(1000);
            Save(mainWindow, Path.Combine(directory, "settings-stats-dark-1280x800.png"));
            viewModel.CloseSettings();
            await SettleAsync(200);

            // 6b) plugins-light-1280x800.png (unified Extensions Center workspace)
            layout.ThemeMode = "light";
            await viewModel.OpenPluginsPageCommand.ExecuteAsync(null);
            await SettleAsync(800);
            Save(mainWindow, Path.Combine(directory, "plugins-light-1280x800.png"));
            viewModel.CloseSettings();
            await SettleAsync(200);

            // 7) empty-welcome-dark-1280x800.png (clean Welcome empty state with starter prompts).
            await SetWindowSizeAsync(mainWindow, 1280, 800);
            layout.ThemeMode = "dark";
            layout.RightDrawerOpen = false;
            layout.StatusBarStyle = "default";
            viewModel.Session.Cards.Clear();
            await SettleAsync(600);
            Save(mainWindow, Path.Combine(directory, "empty-welcome-dark-1280x800.png"));

            Console.Error.WriteLine("[snapshot] wrote 7 PNGs to " + directory);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[snapshot] failed: " + ex);
        }
        finally
        {
            // Give layout saves and the composition disposal a moment, then exit cleanly.
            mainWindow.Close();
            await Task.Delay(400);
            lifetime.Shutdown(0);
        }
    }

    private static async Task SetWindowSizeAsync(Window window, int width, int height)
    {
        window.WindowState = WindowState.Normal;
        window.Width = width;
        window.Height = height;
        await SettleAsync(250);
    }

    /// <summary>Pump the dispatcher at render priority, then wait for template/layout animations.</summary>
    private static async Task SettleAsync(int milliseconds)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(milliseconds);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
    }

    private static void Save(Window window, string path)
    {
        var width = (int)Math.Round(window.ClientSize.Width);
        var height = (int)Math.Round(window.ClientSize.Height);
        if (width <= 0 || height <= 0)
        {
            width = Math.Max(1, (int)Math.Round(window.Bounds.Width));
            height = Math.Max(1, (int)Math.Round(window.Bounds.Height));
        }

        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        bitmap.Render(window);
        bitmap.Save(path, PngBitmapEncoderOptions.Default);
        var bytes = new FileInfo(path).Length;
        Console.Error.WriteLine($"[snapshot] {Path.GetFileName(path)} {width}x{height} {bytes} bytes");
    }

    private static void SaveControl(Control? control, string path)
    {
        if (control is null) return;
        var width = Math.Max(1, (int)Math.Ceiling(control.Bounds.Width));
        var height = Math.Max(1, (int)Math.Ceiling(control.Bounds.Height));
        if (width <= 1 || height <= 1) return;

        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        bitmap.Render(control);
        bitmap.Save(path, PngBitmapEncoderOptions.Default);
        var bytes = new FileInfo(path).Length;
        Console.Error.WriteLine($"[snapshot] {Path.GetFileName(path)} {width}x{height} {bytes} bytes");
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(100);
        }

        return false;
    }
}

#endif
