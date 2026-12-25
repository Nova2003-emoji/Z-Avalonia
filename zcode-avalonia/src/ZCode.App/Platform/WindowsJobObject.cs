using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ZCode.Rpc;

namespace ZCode.App.Platform;

/// <summary>
/// Windows kill-on-close Job Object. Assigning <c>zcode-hostd</c> to a job owned by the UI process
/// means a UI crash closes the job handle and the kernel terminates hostd, which in turn closes
/// hostd's own job for the agent (architecture §3.3). No P/Invoke on Unix: hostd relies on stdin EOF
/// plus its own <c>PR_SET_PDEATHSIG</c>, so the null job is the correct implementation there.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsJobObject : IProcessJob
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    private nint _handle;
    private readonly IRpcLogger _log;

    public WindowsJobObject(IRpcLogger? logger = null)
    {
        _log = logger ?? NullRpcLogger.Instance;
        _handle = CreateJobObjectW(nint.Zero, null);
        if (_handle == nint.Zero)
        {
            _log.Log(RpcLogLevel.Warning, $"CreateJobObject failed: {Marshal.GetLastWin32Error()}");
            return;
        }

        var info = new JobObjectExtendedLimitInformationStruct
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose,
            },
        };

        if (!SetInformationJobObject(_handle, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformationStruct>()))
        {
            _log.Log(RpcLogLevel.Warning, $"SetInformationJobObject failed: {Marshal.GetLastWin32Error()}");
            CloseHandle(_handle);
            _handle = nint.Zero;
        }
    }

    public string Name => "windows-job:kill-on-close";

    public bool TryAssign(System.Diagnostics.Process process, out string? error)
    {
        error = null;
        if (_handle == nint.Zero)
        {
            error = "job object is not initialized";
            return false;
        }

        try
        {
            if (!AssignProcessToJobObject(_handle, process.Handle))
            {
                error = $"AssignProcessToJobObject failed: {Marshal.GetLastWin32Error()}";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void Dispose()
    {
        if (_handle == nint.Zero) return;
        CloseHandle(_handle);
        _handle = nint.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformationStruct
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObjectW(nint securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        nint job, int infoClass, ref JobObjectExtendedLimitInformationStruct info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);
}

/// <summary>Chooses the platform-appropriate process job; never throws on unsupported OSes.</summary>
public static class ProcessJobFactory
{
    public static IProcessJob Create(IRpcLogger? logger = null)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return new WindowsJobObject(logger);
            }
            catch (Exception ex)
            {
                logger?.Log(RpcLogLevel.Warning, "job object creation failed; continuing without it: " + ex.Message);
            }
        }

        return NullProcessJob.Instance;
    }
}
