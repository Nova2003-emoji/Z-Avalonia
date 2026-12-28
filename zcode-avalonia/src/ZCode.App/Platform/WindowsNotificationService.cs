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
// `partial` is required by the `[LibraryImport]` source generator: every enclosing type of a
// source-generated partial P/Invoke must itself be partial.
public sealed partial class WindowsNotificationService : INotificationService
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
    internal static partial class NotificationIcon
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

        // ---- Blittable Win32 structs (byte-identical to the native headers) ----
        // These are declared locally on purpose: a struct imported from another assembly is fed to the
        // [LibraryImport] generator as an opaque, non-blittable type (SYSLIB1051), so the imports below
        // would need runtime marshalling. Layouts are pinned by Win32NotificationLayoutTests in
        // ZCode.GuiTests (which references ZCode.App directly via InternalsVisibleTo). WNDCLASSEXW
        // is 80 bytes / NOTIFYICONDATAW is 976 bytes on x64; text fields are raw UTF-16 buffers
        // filled via `fixed` instead of the reflection marshaller.

        [StructLayout(LayoutKind.Sequential)]
        internal unsafe struct WndClassEx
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
            public char* lpszMenuName;
            public char* lpszClassName;
            public IntPtr hIconSm;
        }

        internal const int TipCapacity = 128;
        internal const int InfoCapacity = 256;
        internal const int InfoTitleCapacity = 64;

        /// <summary><c>NOTIFYICONDATAW</c>: no <c>CharSet.Unicode</c> hint (it would make the generator
        /// treat the struct as non-blittable); the natural layout is already the Unicode layout.</summary>
        [StructLayout(LayoutKind.Sequential)]
        internal unsafe struct NotifyIconData
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            public fixed char szTip[TipCapacity];
            public uint dwState;
            public uint dwStateMask;
            public fixed char szInfo[InfoCapacity];
            public uint uTimeoutOrVersion;
            public fixed char szInfoTitle[InfoTitleCapacity];
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }
        private const string IconTip = "ZCode";

        private static readonly Lock Gate = new();
        private static Action<TaskNotification>? _activated;
        private static IntPtr _hwnd;
        private static IntPtr _icon;
        private static bool _iconAdded;
        private static TaskNotification? _pending;

        // ---- Win32 bindings (source-generated, NativeAOT-safe) ----

        [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
        private static partial ushort RegisterClassExW(in WndClassEx wndClass);

        [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        private static partial IntPtr CreateWindowExW(
            uint exStyle, string className, string windowName, uint style,
            int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DestroyWindow(IntPtr hwnd);

        [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
        private static partial IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [LibraryImport("user32.dll", EntryPoint = "LoadImageW")]
        private static partial IntPtr LoadImageW(
            IntPtr instance, IntPtr name, int type, int cx, int cy, uint load);

        [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
        private static partial IntPtr GetModuleHandleW(string? moduleName);

        [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool Shell_NotifyIconW(uint message, in NotifyIconData data);

        public static bool EnsureWindow(Action<TaskNotification> activated)
        {
            lock (Gate)
            {
                _activated = activated;
                if (_hwnd != IntPtr.Zero) return true;

                var instance = GetModuleHandleW(null);
                unsafe
                {
                    fixed (char* className = WindowClass)
                    {
                        var wndClass = new WndClassEx
                        {
                            cbSize = (uint)sizeof(WndClassEx),
                            style = 0,
                            lpfnWndProc = WindowProcPointer(),
                            hInstance = instance,
                            lpszMenuName = null,
                            lpszClassName = className,
                        };
                        // A duplicate class registration (second App instance) is fine: create still works.
                        _ = RegisterClassExW(in wndClass);
                    }
                }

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
                unsafe
                {
                    var data = new NotifyIconData
                    {
                        cbSize = (uint)sizeof(NotifyIconData),
                        hWnd = _hwnd,
                        uID = IconId,
                        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_INFO | NIF_SHOWTIP,
                        uCallbackMessage = CallbackMessage,
                        hIcon = _icon,
                        uTimeoutOrVersion = 10_000,
                        dwInfoFlags = NIIF_INFO | NIIF_RESPECT_QUIET_TIME,
                    };
                    WriteFixed(data.szTip, TipCapacity, IconTip);
                    WriteFixed(data.szInfo, InfoCapacity, notification.Body);
                    WriteFixed(data.szInfoTitle, InfoTitleCapacity, notification.Title);

                    const uint message = NIM_MODIFY;
                    if (!_iconAdded)
                    {
                        if (Shell_NotifyIconW(NIM_ADD, in data))
                        {
                            _iconAdded = true;
                            return true;
                        }

                        return false;
                    }

                    return Shell_NotifyIconW(message, in data);
                }
            }
        }

        public static void Dispose()
        {
            lock (Gate)
            {
                if (_iconAdded)
                {
                    unsafe
                    {
                        var data = new NotifyIconData
                        {
                            cbSize = (uint)sizeof(NotifyIconData),
                            hWnd = _hwnd,
                            uID = IconId,
                        };
                        _ = Shell_NotifyIconW(NIM_DELETE, in data);
                    }
                    _iconAdded = false;
                }

                if (_hwnd != IntPtr.Zero)
                {
                    _ = DestroyWindow(_hwnd);
                    _hwnd = IntPtr.Zero;
                }
            }
        }

        /// <summary>
        /// Copies <paramref name="value"/> into a fixed Win32 UTF-16 field, truncating to
        /// <paramref name="capacity"/> - 1 characters, always NUL terminated, and never splitting a
        /// surrogate pair at the truncation boundary.
        /// </summary>
        private static unsafe void WriteFixed(char* destination, int capacity, string value)
        {
            int max = capacity - 1;
            int length = value.Length;
            if (length > max)
            {
                length = max;
                if (length > 0 && char.IsHighSurrogate(value[length - 1]))
                    length--;
            }

            new Span<char>(destination, capacity).Clear();
            value.AsSpan(0, length).CopyTo(new Span<char>(destination, length));
        }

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
