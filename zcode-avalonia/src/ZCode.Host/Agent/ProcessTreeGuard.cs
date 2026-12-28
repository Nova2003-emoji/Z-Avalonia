using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ZCode.Host.Agent;

/// <summary>
/// Ensures child Node agent processes and all their descendants terminate when the host exits
/// (Windows Job Object with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>; Unix process-tree kill),
/// plus cross-platform process RSS / private memory / thread sampling for <c>host.metrics</c>.
/// </summary>
public sealed partial class ProcessTreeGuard : IDisposable
{
    private nint _jobHandle;
    private int _disposed;

    public static ProcessTreeGuard? TryAttach(Process process)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            var job = NativeMethods.CreateJobObjectW(nint.Zero, null);
            if (job == nint.Zero)
                return null;

            var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            // The struct is fully blittable, so it can be passed by read-only reference; the
            // source-generated stub takes the address of the caller's (shadow) copy.
            if (!NativeMethods.SetInformationJobObject(
                    job,
                    NativeMethods.JobObjectExtendedLimitInformation,
                    in info,
                    (uint)Unsafe.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                NativeMethods.CloseHandle(job);
                return null;
            }

            if (!NativeMethods.AssignProcessToJobObject(job, process.Handle))
            {
                NativeMethods.CloseHandle(job);
                return null;
            }

            return new ProcessTreeGuard(job);
        }
        catch
        {
            return null;
        }
    }

    private ProcessTreeGuard(nint jobHandle)
    {
        _jobHandle = jobHandle;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_jobHandle != nint.Zero)
        {
            try
            {
                NativeMethods.CloseHandle(_jobHandle);
            }
            catch
            {
                // Best-effort handle cleanup.
            }
            _jobHandle = nint.Zero;
        }
    }

    public static void KillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Process may have already exited.
        }
    }

    public readonly record struct ProcessMemorySample(double? RssMb, double? PrivateMb, int? Threads);

    public static ProcessMemorySample SampleProcess(int pid)
    {
        if (OperatingSystem.IsLinux())
            return SampleLinuxProc(pid);

        try
        {
            using var proc = Process.GetProcessById(pid);
            double rss = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 2);
            double priv = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 2);
            int? threads = null;
            try { threads = proc.Threads.Count; } catch { }
            return new ProcessMemorySample(rss, priv, threads);
        }
        catch
        {
            return new ProcessMemorySample(null, null, null);
        }
    }

    private static ProcessMemorySample SampleLinuxProc(int pid)
    {
        double? rssMb = null;
        double? privMb = null;
        int? threads = null;

        try
        {
            var statusPath = $"/proc/{pid}/status";
            if (File.Exists(statusPath))
            {
                foreach (var line in File.ReadLines(statusPath))
                {
                    if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                    {
                        if (TryParseProcKb(line, out var kb))
                            rssMb = Math.Round(kb / 1024.0, 2);
                    }
                    else if (line.StartsWith("Threads:", StringComparison.Ordinal))
                    {
                        var part = line["Threads:".Length..].Trim();
                        if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t))
                            threads = t;
                    }
                }
            }
        }
        catch
        {
            // Ignore race if process exited.
        }

        try
        {
            var smapsPath = $"/proc/{pid}/smaps_rollup";
            if (File.Exists(smapsPath))
            {
                foreach (var line in File.ReadLines(smapsPath))
                {
                    if (line.StartsWith("Private_Dirty:", StringComparison.Ordinal))
                    {
                        if (TryParseProcKb(line, out var kb))
                            privMb = Math.Round(kb / 1024.0, 2);
                        break;
                    }
                }
            }
        }
        catch
        {
            // smaps_rollup may require elevated permissions or not exist.
        }

        return new ProcessMemorySample(rssMb, privMb, threads);
    }

    private static bool TryParseProcKb(string line, out long kb)
    {
        kb = 0;
        var colon = line.IndexOf(':');
        if (colon < 0) return false;
        var span = line.AsSpan(colon + 1).Trim();
        int end = 0;
        while (end < span.Length && char.IsAsciiDigit(span[end]))
            end++;
        return end > 0 && long.TryParse(span[..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out kb);
    }

    /// <summary>
    /// Win32 Job Object bindings. Layout of every struct matches the native headers exactly
    /// (<c>JOBOBJECT_EXTENDED_LIMIT_INFORMATION</c> is 144 bytes on 64-bit) and is regression-tested
    /// by <c>Win32InteropLayoutTests</c>.
    /// </summary>
    internal static partial class NativeMethods
    {
        public const int JobObjectExtendedLimitInformation = 9;
        public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

        [StructLayout(LayoutKind.Sequential)]
        internal struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
        internal struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        internal static partial nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool SetInformationJobObject(
            nint hJob,
            int jobObjectInfoClass,
            in JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
            uint cbJobObjectInfoLength);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool AssignProcessToJobObject(nint hJob, nint hProcess);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool CloseHandle(nint hObject);
    }
}
