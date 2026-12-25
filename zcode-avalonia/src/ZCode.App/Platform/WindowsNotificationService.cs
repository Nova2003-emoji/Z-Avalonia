using System.Runtime.InteropServices;
using ZCode.Rpc;
using ZCode.Services;

namespace ZCode.App.Platform;

/// <summary>
/// Windows desktop notifications through the native shell (<c>Shell_NotifyIcon</c> balloon).
/// <para>
/// No WinRT projection and no external package: a hidden message-only window owns one tray icon,
/// and the shell elevates the balloon to a toast on Windows 10/11. Clicking it raises
/// <see cref="Activated"/> so the app can restore the window and switch to the task. The design is
/// NativeAOT-safe: one <c>[UnmanagedCallersOnly]</c> callback, blittable structs, zero reflection.
/// </para>
/// </summary>
public sealed class WindowsNotificationService : INotificationService
{
    private readonly IRpcLogger _log;
    private bool _supported;

    public WindowsNotificationService(IRpcLogger? logger = null)
    {
        _log = logger ?? NullRpcLogger.Instance;
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            _supported = NotificationIcon.EnsureWindow(OnActivated);
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Info, "notification window init failed: " + ex.Message);
        }
    }

    public string Name => "win32.balloon";

    public bool IsSupported => _supported;

    public event Action<TaskNotification>? Activated;

    public Task ShowAsync(TaskNotification notification, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (!_supported) return Task.CompletedTask;
        try
        {
            if (!NotificationIcon.Show(notification))
            {
                _log.Log(RpcLogLevel.Info, "Shell_NotifyIcon rejected the balloon");
            }
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Info, "notification show failed: " + ex.Message);
        }

        return Task.CompletedTask;
    }

    private void OnActivated(TaskNotification notification) => Activated?.Invoke(notification);

    public void Dispose() => NotificationIcon.Dispose();

    /// <summary>Hidden message-only window + one Shell_NotifyIcon entry.</summary>
    private static class NotificationIcon
    {
        private const int NIM_ADD = 0x00000000;
        private const int NIM_MODIFY = 0x00000001;
        private const int NIM_DELETE = 0x00000002;
        private const int NIF_MESSAGE = 0x00000001;
        private const int NIF_ICON = 0x00000002;
        private const int NIF_TIP = 0x00000004;
        private const int NIF_INFO = 0x00000010;
        private const int NIF_SHOWTIP = 0x00000080;
        private const uint NIIF_INFO = 0x00000001;
        private const uint NIIF_RESPECT_QUIET_TIME = 0x00000080;
        private const uint NIN_BALLOONUSERCLICK = 0x0405;
        private const uint CallbackMessage = 0x8000 + 0x2A;
        private const uint WM_QUIT = 0x0012;
        private const int IMAGE_ICON = 1;
        private const uint LR_SHARED = 0x8000;
        private const int IDI_INFORMATION = 32516;
        private const uint IconId = 0x5A43; // "ZC"
        private static readonly IntPtr HwndMessage = new(-3);
        private const string WindowClass = "ZCodeNotificationWindow";

        private static readonly object Gate = new();
        private static Action<TaskNotification>? _activated;
        private static IntPtr _hwnd;
        private static IntPtr _icon;
        private static bool _iconAdded;
        private static TaskNotification? _pending;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WndClassEx
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NotifyIconData
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassExW(ref WndClassEx wndClass);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(
            uint exStyle, string className, string windowName, uint style,
            int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadImageW(
            IntPtr instance, IntPtr name, int type, int cx, int cy, uint load);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string? moduleName);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);

        public static bool EnsureWindow(Action<TaskNotification> activated)
        {
            lock (Gate)
            {
                _activated = activated;
                if (_hwnd != IntPtr.Zero) return true;

                var instance = GetModuleHandleW(null);
                var wndClass = new WndClassEx
                {
                    cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                    style = 0,
                    lpfnWndProc = WindowProcPointer(),
                    hInstance = instance,
                    lpszClassName = WindowClass,
                };
                // A duplicate class registration (second App instance) is fine: create still works.
                _ = RegisterClassExW(ref wndClass);

                _hwnd = CreateWindowExW(
                    0, WindowClass, string.Empty, 0, 0, 0, 0, 0,
                    HwndMessage, IntPtr.Zero, instance, IntPtr.Zero);
                if (_hwnd == IntPtr.Zero) return false;

                _icon = LoadImageW(IntPtr.Zero, new IntPtr(IDI_INFORMATION), IMAGE_ICON, 0, 0, LR_SHARED);
                _iconAdded = false;
                return true;
            }
        }

        public static bool Show(TaskNotification notification)
        {
            lock (Gate)
            {
                if (_hwnd == IntPtr.Zero) return false;
                _pending = notification;
                var data = new NotifyIconData
                {
                    cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
                    hWnd = _hwnd,
                    uID = IconId,
                    uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_INFO | NIF_SHOWTIP,
                    uCallbackMessage = CallbackMessage,
                    hIcon = _icon,
                    szTip = "ZCode",
                    szInfo = Clamp(notification.Body, 255),
                    uTimeoutOrVersion = 10_000,
                    szInfoTitle = Clamp(notification.Title, 63),
                    dwInfoFlags = NIIF_INFO | NIIF_RESPECT_QUIET_TIME,
                };

                const uint message = NIM_MODIFY;
                if (!_iconAdded)
                {
                    if (Shell_NotifyIconW(NIM_ADD, ref data))
                    {
                        _iconAdded = true;
                        return true;
                    }

                    return false;
                }

                return Shell_NotifyIconW(message, ref data);
            }
        }

        public static void Dispose()
        {
            lock (Gate)
            {
                if (_iconAdded)
                {
                    var data = new NotifyIconData
                    {
                        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
                        hWnd = _hwnd,
                        uID = IconId,
                    };
                    _ = Shell_NotifyIconW(NIM_DELETE, ref data);
                    _iconAdded = false;
                }

                if (_hwnd != IntPtr.Zero)
                {
                    _ = DestroyWindow(_hwnd);
                    _hwnd = IntPtr.Zero;
                }
            }
        }

        private static string Clamp(string value, int max) =>
            value.Length <= max ? value : value[..max];

        private static IntPtr WindowProcPointer()
        {
            unsafe
            {
                return (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&WindowProc;
            }
        }

        [UnmanagedCallersOnly]
        private static IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (msg == CallbackMessage)
                {
                    var code = (uint)(lParam.ToInt64() & 0xFFFF);
                    if (code == NIN_BALLOONUSERCLICK)
                    {
                        var notification = Interlocked.Exchange(ref _pending, null);
                        if (notification is not null) _activated?.Invoke(notification);
                    }
                }
            }
            catch
            {
                // A managed exception must never cross the native callback boundary.
            }

            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }
}
