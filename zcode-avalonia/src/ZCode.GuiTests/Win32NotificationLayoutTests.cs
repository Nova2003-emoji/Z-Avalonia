using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;
using ZCode.App.Platform;

namespace ZCode.GuiTests;

/// <summary>
/// Compile-time ABI guard for the source-generated <c>[LibraryImport]</c> Win32 balloon structs in
/// <see cref="WindowsNotificationService"/>. Runs directly against <c>ZCode.App</c> internals (no
/// vacuous reflection fallback).
/// </summary>
public sealed class Win32NotificationLayoutTests
{
    [Fact]
    public void Win32BalloonNotifyStructs_MatchWin32Layout()
    {
        int wndClassSize = Unsafe.SizeOf<WindowsNotificationService.NotificationIcon.WndClassEx>();
        int notifySize = Unsafe.SizeOf<WindowsNotificationService.NotificationIcon.NotifyIconData>();

        Assert.Equal(wndClassSize, Marshal.SizeOf<WindowsNotificationService.NotificationIcon.WndClassEx>());
        Assert.Equal(notifySize, Marshal.SizeOf<WindowsNotificationService.NotificationIcon.NotifyIconData>());

        if (IntPtr.Size == 8)
        {
            Assert.Equal(80, wndClassSize);
            Assert.Equal(976, notifySize);
        }

        Assert.Equal(128, FixedBufferLength(typeof(WindowsNotificationService.NotificationIcon.NotifyIconData), "szTip"));
        Assert.Equal(256, FixedBufferLength(typeof(WindowsNotificationService.NotificationIcon.NotifyIconData), "szInfo"));
        Assert.Equal(64, FixedBufferLength(typeof(WindowsNotificationService.NotificationIcon.NotifyIconData), "szInfoTitle"));
    }

    private static int FixedBufferLength(Type type, string fieldName)
    {
        var field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{type}.{fieldName} missing");
        var attr = field.GetCustomAttribute<FixedBufferAttribute>();
        Assert.NotNull(attr);
        return attr!.Length;
    }
}
