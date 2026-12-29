using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Services;

namespace ZCode.ViewModels.Shell;

/// <summary>Snapshot of host OS and current ZCode process resource metrics.</summary>
public sealed record SystemMetricsSnapshot(
    double CpuPercent,
    double MemoryPercent,
    long MemoryUsedBytes,
    long MemoryTotalBytes,
    double StoragePercent,
    long StorageUsedBytes,
    long StorageTotalBytes,
    string StorageLabel,
    double NetworkBytesPerSec,
    double NetworkRxBytesPerSec,
    double NetworkTxBytesPerSec,
    double? TemperatureCelsius,
    double AppCpuPercent = 0,
    long AppMemoryBytes = 0,
    int AppThreadCount = 0);

/// <summary>Pluggable host metrics sampler so unit tests stay deterministic.</summary>
public interface ISystemMetricsSampler
{
    SystemMetricsSnapshot Sample(string? workspacePath);
}

/// <summary>
/// Cross-platform, NativeAOT-safe host &amp; app resource sampler (zero WMI/reflection/admin requirement).
/// Windows: <c>GetSystemTimes</c> + <c>GlobalMemoryStatusEx</c> + <c>DriveInfo</c> + <c>NetworkInterface</c>.
/// Linux: <c>/proc/stat</c> + <c>/proc/meminfo</c> + <c>/sys/class/thermal</c> + <c>DriveInfo</c> + <c>NetworkInterface</c>.
/// </summary>
public sealed partial class HostSystemMetricsSampler : ISystemMetricsSampler
{
    private readonly Lock _gate = new();
    private bool _hasPrevCpu;
    private ulong _prevCpuIdle;
    private ulong _prevCpuTotal;
    private bool _hasPrevAppCpu;
    private TimeSpan _prevAppCpuTime;
    private DateTimeOffset _prevAppCpuAt;
    private bool _hasPrevNet;
    private long _prevNetRx;
    private long _prevNetTx;
    private DateTimeOffset _prevNetAt;

    public SystemMetricsSnapshot Sample(string? workspacePath)
    {
        lock (_gate)
        {
            var cpu = ReadCpuPercent();
            var (memPct, memUsed, memTotal) = ReadMemory();
            var (diskPct, diskUsed, diskTotal, diskName) = ReadStorage(workspacePath);
            var (netTotal, netRx, netTx) = ReadNetwork();
            var temp = ReadTemperatureCelsius();
            var (appCpu, appMem, appThreads) = ReadAppProcess();

            return new SystemMetricsSnapshot(
                CpuPercent: cpu,
                MemoryPercent: memPct,
                MemoryUsedBytes: memUsed,
                MemoryTotalBytes: memTotal,
                StoragePercent: diskPct,
                StorageUsedBytes: diskUsed,
                StorageTotalBytes: diskTotal,
                StorageLabel: diskName,
                NetworkBytesPerSec: netTotal,
                NetworkRxBytesPerSec: netRx,
                NetworkTxBytesPerSec: netTx,
                TemperatureCelsius: temp,
                AppCpuPercent: appCpu,
                AppMemoryBytes: appMem,
                AppThreadCount: appThreads);
        }
    }

    private (double CpuPercent, long WorkingSetBytes, int Threads) ReadAppProcess()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            var mem = proc.WorkingSet64;
            var threads = proc.Threads.Count;
            var cpuTime = proc.TotalProcessorTime;
            var now = DateTimeOffset.UtcNow;

            double cpuPct = 0;
            if (!_hasPrevAppCpu)
            {
                _hasPrevAppCpu = true;
                _prevAppCpuTime = cpuTime;
                _prevAppCpuAt = now;
            }
            else
            {
                var elapsedMs = (now - _prevAppCpuAt).TotalMilliseconds;
                var deltaCpuMs = (cpuTime - _prevAppCpuTime).TotalMilliseconds;
                _prevAppCpuTime = cpuTime;
                _prevAppCpuAt = now;
                if (elapsedMs > 50 && deltaCpuMs >= 0)
                {
                    var cores = Math.Max(1, Environment.ProcessorCount);
                    cpuPct = Math.Clamp(deltaCpuMs / (elapsedMs * cores) * 100.0, 0, 100);
                }
            }

            return (cpuPct, mem, threads);
        }
        catch
        {
            return (0, 0, 0);
        }
    }

    private double ReadCpuPercent()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
                var total = kernel + user;
                return ComputeCpuDelta(idle, total);
            }

            if (OperatingSystem.IsLinux() && File.Exists("/proc/stat"))
            {
                using var reader = new StreamReader("/proc/stat");
                var line = reader.ReadLine();
                if (line is not null && line.StartsWith("cpu ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 5)
                    {
                        ulong sum = 0;
                        ulong idle = 0;
                        for (var i = 1; i < parts.Length; i++)
                        {
                            if (!ulong.TryParse(parts[i], out var v)) continue;
                            sum += v;
                            if (i == 4 || i == 5) idle += v;
                        }

                        return ComputeCpuDelta(idle, sum);
                    }
                }
            }
        }
        catch
        {
            // Best-effort telemetry; never throw into UI loop.
        }

        return 0;
    }

    private double ComputeCpuDelta(ulong idle, ulong total)
    {
        if (!_hasPrevCpu)
        {
            _hasPrevCpu = true;
            _prevCpuIdle = idle;
            _prevCpuTotal = total;
            return 0;
        }

        var dIdle = idle >= _prevCpuIdle ? idle - _prevCpuIdle : 0;
        var dTotal = total >= _prevCpuTotal ? total - _prevCpuTotal : 0;
        _prevCpuIdle = idle;
        _prevCpuTotal = total;
        if (dTotal == 0) return 0;
        var busy = dTotal > dIdle ? dTotal - dIdle : 0;
        return Math.Clamp(busy * 100.0 / dTotal, 0, 100);
    }

    private static (double Percent, long UsedBytes, long TotalBytes) ReadMemory()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                if (GlobalMemoryStatusEx(ref status) && status.TotalPhys > 0)
                {
                    var total = (long)Math.Min(status.TotalPhys, long.MaxValue);
                    var avail = (long)Math.Min(status.AvailPhys, long.MaxValue);
                    var used = Math.Max(0, total - avail);
                    var pct = status.MemoryLoad > 0
                        ? Math.Clamp(status.MemoryLoad, 0, 100)
                        : Math.Clamp(used * 100.0 / total, 0, 100);
                    return (pct, used, total);
                }
            }

            if (OperatingSystem.IsLinux() && File.Exists("/proc/meminfo"))
            {
                long totalKb = 0;
                long availKb = 0;
                long freeKb = 0;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                        totalKb = ParseLeadingLong(line);
                    else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                        availKb = ParseLeadingLong(line);
                    else if (line.StartsWith("MemFree:", StringComparison.Ordinal))
                        freeKb = ParseLeadingLong(line);

                    if (totalKb > 0 && availKb > 0) break;
                }

                if (totalKb > 0)
                {
                    var effectiveAvail = availKb > 0 ? availKb : freeKb;
                    var total = totalKb * 1024L;
                    var used = Math.Max(0, (totalKb - effectiveAvail) * 1024L);
                    return (Math.Clamp(used * 100.0 / total, 0, 100), used, total);
                }
            }
        }
        catch
        {
            // Ignore transient OS read failures.
        }

        return (0, 0, 0);
    }

    private static (double Percent, long UsedBytes, long TotalBytes, string Label) ReadStorage(string? workspacePath)
    {
        try
        {
            var probe = !string.IsNullOrWhiteSpace(workspacePath) && Directory.Exists(workspacePath)
                ? workspacePath
                : Environment.CurrentDirectory;
            var root = Path.GetPathRoot(probe);
            if (string.IsNullOrWhiteSpace(root))
            {
                root = OperatingSystem.IsWindows() ? "C:\\" : "/";
            }

            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.TotalSize > 0)
            {
                var used = Math.Max(0, drive.TotalSize - drive.AvailableFreeSpace);
                var pct = Math.Clamp(used * 100.0 / drive.TotalSize, 0, 100);
                var label = drive.Name.TrimEnd('\\');
                if (string.IsNullOrEmpty(label)) label = "/";
                return (pct, used, drive.TotalSize, label);
            }
        }
        catch
        {
            // Ignore unmounted/inaccessible drives.
        }

        return (0, 0, 0, "/");
    }

    private (double TotalPerSec, double RxPerSec, double TxPerSec) ReadNetwork()
    {
        try
        {
            long rx = 0;
            long tx = 0;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                try
                {
                    var stats = nic.GetIPStatistics();
                    rx += stats.BytesReceived;
                    tx += stats.BytesSent;
                }
                catch
                {
                    // Skip virtual/transient adapters.
                }
            }

            var now = DateTimeOffset.UtcNow;
            if (!_hasPrevNet)
            {
                _hasPrevNet = true;
                _prevNetRx = rx;
                _prevNetTx = tx;
                _prevNetAt = now;
                return (0, 0, 0);
            }

            var elapsed = (now - _prevNetAt).TotalSeconds;
            var dRx = rx >= _prevNetRx ? rx - _prevNetRx : 0;
            var dTx = tx >= _prevNetTx ? tx - _prevNetTx : 0;
            _prevNetRx = rx;
            _prevNetTx = tx;
            _prevNetAt = now;
            if (elapsed <= 0.05) return (0, 0, 0);

            var rxRate = dRx / elapsed;
            var txRate = dTx / elapsed;
            return (rxRate + txRate, rxRate, txRate);
        }
        catch
        {
            return (0, 0, 0);
        }
    }

    private static double? ReadTemperatureCelsius()
    {
        try
        {
            if (OperatingSystem.IsLinux() && Directory.Exists("/sys/class/thermal"))
            {
                double? fallback = null;
                foreach (var dir in Directory.EnumerateDirectories("/sys/class/thermal", "thermal_zone*"))
                {
                    var tempPath = Path.Combine(dir, "temp");
                    if (!File.Exists(tempPath)) continue;
                    var raw = File.ReadAllText(tempPath).Trim();
                    if (!long.TryParse(raw, out var milli)) continue;
                    var c = milli > 1000 ? milli / 1000.0 : milli;
                    if (c is < 5 or > 125) continue;

                    var typePath = Path.Combine(dir, "type");
                    var type = File.Exists(typePath) ? File.ReadAllText(typePath).Trim() : string.Empty;
                    if (type.Contains("pkg", StringComparison.OrdinalIgnoreCase) ||
                        type.Contains("cpu", StringComparison.OrdinalIgnoreCase) ||
                        type.Contains("core", StringComparison.OrdinalIgnoreCase) ||
                        type.Contains("k10", StringComparison.OrdinalIgnoreCase))
                    {
                        return c;
                    }

                    fallback ??= c;
                }

                return fallback;
            }
        }
        catch
        {
            // Ignore unreadable thermal zones.
        }

        return null;
    }

    private static long ParseLeadingLong(string line)
    {
        var colon = line.IndexOf(':');
        if (colon < 0) return 0;
        var span = line.AsSpan(colon + 1).TrimStart();
        var end = 0;
        while (end < span.Length && char.IsDigit(span[end])) end++;
        return end > 0 && long.TryParse(span[..end], out var value) ? value : 0;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }
}

/// <summary>
/// Live host &amp; ZCode process telemetry bar rendered in the top title bar
/// (scope switcher: 整机系统 / ZCode 应用; CPU, Memory, Storage, Network, optional Temp).
/// </summary>
public sealed partial class SystemMonitorViewModel : ObservableObject, IDisposable
{
    private const double MeterTrackWidth = 44.0;

    private readonly ISystemMetricsSampler _sampler;
    private readonly Func<string?> _workspacePath;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeSpan _interval;
    private CancellationTokenSource? _cts;
    private SystemMetricsSnapshot? _lastSnapshot;
    private int _disposed;

    /// <summary><c>system</c> (整机系统) or <c>app</c> (ZCode 应用).</summary>
    [ObservableProperty]
    public partial string Scope { get; set; } = "system";

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    [ObservableProperty]
    public partial bool IsDetailOpen { get; set; }

    [ObservableProperty]
    public partial bool IsNarrowCollapsed { get; set; }

    [ObservableProperty]
    public partial double CpuPercent { get; set; }

    [ObservableProperty]
    public partial double MemoryPercent { get; set; }

    [ObservableProperty]
    public partial double StoragePercent { get; set; }

    [ObservableProperty]
    public partial string CpuLabel { get; set; } = "0%";

    [ObservableProperty]
    public partial string MemoryLabel { get; set; } = "0%";

    [ObservableProperty]
    public partial string StorageLabel { get; set; } = "0%";

    [ObservableProperty]
    public partial string NetworkLabel { get; set; } = "↓0B/s";

    [ObservableProperty]
    public partial string TemperatureLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasTemperature { get; set; }

    [ObservableProperty]
    public partial string MemoryDetail { get; set; } = "—";

    [ObservableProperty]
    public partial string StorageDetail { get; set; } = "—";

    [ObservableProperty]
    public partial string NetworkDetail { get; set; } = "↓ 0B/s · ↑ 0B/s";

    [ObservableProperty]
    public partial string AppThreadLabel { get; set; } = "—";

    public SystemMonitorViewModel(
        Func<string?>? workspacePath = null,
        IUiDispatcher? dispatcher = null,
        ISystemMetricsSampler? sampler = null,
        TimeSpan? interval = null)
    {
        _workspacePath = workspacePath ?? (() => null);
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        _sampler = sampler ?? new HostSystemMetricsSampler();
        _interval = interval ?? TimeSpan.FromMilliseconds(2500);
    }

    public bool IsSystemScope => Scope == "system";
    public bool IsAppScope => Scope == "app";

    public string ScopeLabel => IsAppScope ? "应用" : "系统";

    public bool ShowInlineMetrics => IsExpanded && !IsNarrowCollapsed;

    public bool ShowNetworkSegment => IsSystemScope;

    public bool ShowTemperatureSegment => IsSystemScope && HasTemperature;

    public bool ShowAppThreadsSegment => IsAppScope;

    public string ExpandToggleLabel => IsExpanded ? "收起顶栏指标" : "展开顶栏指标";

    public string CpuCoreLabel => $"{Environment.ProcessorCount} 逻辑核心";

    public double CpuBarWidth => Math.Clamp(CpuPercent, 0, 100) / 100.0 * MeterTrackWidth;
    public double MemoryBarWidth => Math.Clamp(MemoryPercent, 0, 100) / 100.0 * MeterTrackWidth;
    public double StorageBarWidth => Math.Clamp(StoragePercent, 0, 100) / 100.0 * MeterTrackWidth;

    public bool IsCpuNormal => CpuPercent < 65;
    public bool IsCpuWarn => CpuPercent is >= 65 and < 85;
    public bool IsCpuHigh => CpuPercent >= 85;

    public bool IsMemoryNormal => MemoryPercent < 70;
    public bool IsMemoryWarn => MemoryPercent is >= 70 and < 85;
    public bool IsMemoryHigh => MemoryPercent >= 85;

    public bool IsStorageNormal => StoragePercent < 75;
    public bool IsStorageWarn => StoragePercent is >= 75 and < 90;
    public bool IsStorageHigh => StoragePercent >= 90;

    partial void OnScopeChanged(string value)
    {
        OnPropertyChanged(nameof(IsSystemScope));
        OnPropertyChanged(nameof(IsAppScope));
        OnPropertyChanged(nameof(ScopeLabel));
        OnPropertyChanged(nameof(ShowNetworkSegment));
        OnPropertyChanged(nameof(ShowTemperatureSegment));
        OnPropertyChanged(nameof(ShowAppThreadsSegment));
        if (_lastSnapshot is not null)
        {
            ProjectSnapshot(_lastSnapshot);
        }
    }

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInlineMetrics));
        OnPropertyChanged(nameof(ExpandToggleLabel));
    }

    partial void OnIsNarrowCollapsedChanged(bool value) =>
        OnPropertyChanged(nameof(ShowInlineMetrics));

    [RelayCommand]
    private void ToggleDetail() => IsDetailOpen = !IsDetailOpen;

    [RelayCommand]
    private void SelectScope(string? target)
    {
        Scope = string.Equals(target, "app", StringComparison.OrdinalIgnoreCase) ? "app" : "system";
        IsDetailOpen = false;
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        IsExpanded = !IsExpanded;
        IsDetailOpen = false;
    }

    [RelayCommand]
    private void RefreshNow() => SampleOnce();

    public bool IsRunning => _cts is not null;

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_cts is not null) return;

        SampleOnce();

        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = RunLoopAsync(cts.Token);
    }

    public void Stop()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch { /* already cancelled */ }
        cts.Dispose();
        IsDetailOpen = false;
    }

    public void SampleOnce()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var snapshot = _sampler.Sample(_workspacePath());
        _dispatcher.Post(() => Apply(snapshot));
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(_interval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var snapshot = _sampler.Sample(_workspacePath());
                _dispatcher.Post(() => Apply(snapshot));
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    public void Apply(SystemMetricsSnapshot s)
    {
        _lastSnapshot = s;
        ProjectSnapshot(s);
    }

    private void ProjectSnapshot(SystemMetricsSnapshot s)
    {
        if (IsAppScope)
        {
            CpuPercent = Math.Clamp(s.AppCpuPercent, 0, 100);
            CpuLabel = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(CpuPercent):0}%");

            var appMemPct = s.MemoryTotalBytes > 0
                ? Math.Clamp(s.AppMemoryBytes * 100.0 / s.MemoryTotalBytes, 0, 100)
                : 0;
            MemoryPercent = appMemPct;
            MemoryLabel = FormatMiB(s.AppMemoryBytes);
            MemoryDetail = s.MemoryTotalBytes > 0
                ? $"ZCode {FormatMiB(s.AppMemoryBytes)} ({appMemPct:0.0}% / {FormatGiB(s.MemoryTotalBytes)})"
                : $"ZCode {FormatMiB(s.AppMemoryBytes)}";
            AppThreadLabel = $"{s.AppThreadCount}";
        }
        else
        {
            CpuPercent = Math.Clamp(s.CpuPercent, 0, 100);
            CpuLabel = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(CpuPercent):0}%");

            MemoryPercent = Math.Clamp(s.MemoryPercent, 0, 100);
            MemoryLabel = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(MemoryPercent):0}%");
            MemoryDetail = s.MemoryTotalBytes > 0
                ? $"{FormatGiB(s.MemoryUsedBytes)} / {FormatGiB(s.MemoryTotalBytes)}"
                : "—";
        }

        StoragePercent = Math.Clamp(s.StoragePercent, 0, 100);
        StorageLabel = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(StoragePercent):0}%");
        StorageDetail = s.StorageTotalBytes > 0
            ? $"{s.StorageLabel} · {FormatGiB(s.StorageUsedBytes)} / {FormatGiB(s.StorageTotalBytes)}"
            : "—";

        var dominantArrow = s.NetworkTxBytesPerSec > s.NetworkRxBytesPerSec ? "↑" : "↓";
        var dominantRate = Math.Max(s.NetworkRxBytesPerSec, s.NetworkTxBytesPerSec);
        NetworkLabel = dominantArrow + FormatRate(dominantRate > 0 ? dominantRate : s.NetworkBytesPerSec);
        NetworkDetail = $"↓ {FormatRate(s.NetworkRxBytesPerSec)} · ↑ {FormatRate(s.NetworkTxBytesPerSec)}";

        if (s.TemperatureCelsius is { } t)
        {
            HasTemperature = true;
            TemperatureLabel = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(t):0}°C");
        }
        else
        {
            HasTemperature = false;
            TemperatureLabel = string.Empty;
        }

        OnPropertyChanged(nameof(ShowTemperatureSegment));
        OnPropertyChanged(nameof(CpuBarWidth));
        OnPropertyChanged(nameof(MemoryBarWidth));
        OnPropertyChanged(nameof(StorageBarWidth));
        OnPropertyChanged(nameof(IsCpuNormal));
        OnPropertyChanged(nameof(IsCpuWarn));
        OnPropertyChanged(nameof(IsCpuHigh));
        OnPropertyChanged(nameof(IsMemoryNormal));
        OnPropertyChanged(nameof(IsMemoryWarn));
        OnPropertyChanged(nameof(IsMemoryHigh));
        OnPropertyChanged(nameof(IsStorageNormal));
        OnPropertyChanged(nameof(IsStorageWarn));
        OnPropertyChanged(nameof(IsStorageHigh));
    }

    public static string FormatRate(double bytesPerSec)
    {
        if (bytesPerSec < 0 || double.IsNaN(bytesPerSec) || double.IsInfinity(bytesPerSec)) return "0B/s";
        if (bytesPerSec < 1024) return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec:0}B/s");
        if (bytesPerSec < 1024 * 1024) return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / 1024.0:0.0}K/s");
        if (bytesPerSec < 1024.0 * 1024 * 1024) return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / (1024.0 * 1024):0.0}M/s");
        return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / (1024.0 * 1024 * 1024):0.00}G/s");
    }

    private static string FormatMiB(long bytes) =>
        bytes <= 0
            ? "0MB"
            : string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):0}MB");

    private static string FormatGiB(long bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024 * 1024):0.0} GB");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            _cts?.Cancel();
            _cts?.Dispose();
        }
        catch
        {
            // Ignore disposal races.
        }
        _cts = null;
    }
}
