using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;
using ZCode.Host.Agent;
using ZCode.Host.SystemIo;

namespace ZCode.Host.Tests;

/// <summary>
/// ABI guard for the source-generated <c>[LibraryImport]</c> Win32 structs: the managed layout must be
/// byte-identical to the native headers, otherwise job objects / ConPTY / Shell_NotifyIcon would
/// silently receive truncated or misaligned records. Exact sizes are asserted on 64-bit platforms; the
/// <c>sizeof</c>/<c>Marshal.SizeOf</c> self-consistency checks run everywhere.
/// </summary>
public sealed class Win32InteropLayoutTests
{
    private static bool Is64Bit => IntPtr.Size == 8;

    [Fact]
    public void JobObjectExtendedLimitInformation_MatchesWin32Layout()
    {
        Assert.Equal(
            Unsafe.SizeOf<ProcessTreeGuard.NativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION>(),
            Marshal.SizeOf<ProcessTreeGuard.NativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION>());

        int size = Unsafe.SizeOf<ProcessTreeGuard.NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        Assert.Equal(size, Marshal.SizeOf<ProcessTreeGuard.NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());

        if (!Is64Bit)
            return;

        Assert.Equal(48, Unsafe.SizeOf<ProcessTreeGuard.NativeMethods.IO_COUNTERS>());
        // JOBOBJECT_BASIC_LIMIT_INFORMATION = 8 + 8 + 4 (+4 pad) + 8 + 8 + 4 (+4 pad) + 8 + 4 + 4 = 64.
        Assert.Equal(64, Unsafe.SizeOf<ProcessTreeGuard.NativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION>());
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION = 64 + 48 + 4 * 8 = 144.
        Assert.Equal(144, size);
    }

    [Fact]
    public void Coord_IsTwoShorts()
    {
        Assert.Equal(4, Unsafe.SizeOf<PtyManager.WindowsConPtySession.COORD>());
    }

    [Fact]
    public void StartupInfo_And_StartupInfoEx_MatchWin32Layout()
    {
        Assert.Equal(
            Unsafe.SizeOf<PtyManager.WindowsConPtySession.STARTUPINFO>(),
            Marshal.SizeOf<PtyManager.WindowsConPtySession.STARTUPINFO>());

        int exSize = Unsafe.SizeOf<PtyManager.WindowsConPtySession.STARTUPINFOEX>();
        Assert.Equal(exSize, Marshal.SizeOf<PtyManager.WindowsConPtySession.STARTUPINFOEX>());

        if (!Is64Bit)
            return;

        // STARTUPINFOW is 104 bytes on x64; STARTUPINFOEXW adds the attribute-list pointer.
        Assert.Equal(104, Unsafe.SizeOf<PtyManager.WindowsConPtySession.STARTUPINFO>());
        Assert.Equal(112, exSize);
    }

    [Fact]
    public void ProcessInformation_MatchWin32Layout()
    {
        Assert.Equal(
            Unsafe.SizeOf<PtyManager.WindowsConPtySession.PROCESS_INFORMATION>(),
            Marshal.SizeOf<PtyManager.WindowsConPtySession.PROCESS_INFORMATION>());

        if (!Is64Bit)
            return;

        // hProcess + hThread + dwProcessId + dwThreadId = 8 + 8 + 4 + 4 = 24.
        Assert.Equal(24, Unsafe.SizeOf<PtyManager.WindowsConPtySession.PROCESS_INFORMATION>());
    }
}
