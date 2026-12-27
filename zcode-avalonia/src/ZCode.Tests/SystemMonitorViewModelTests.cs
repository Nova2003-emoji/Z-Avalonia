using Xunit;
using ZCode.ViewModels.Shell;

namespace ZCode.Tests;

public sealed class SystemMonitorViewModelTests
{
    private sealed class StubSampler(SystemMetricsSnapshot snapshot) : ISystemMetricsSampler
    {
        public SystemMetricsSnapshot Sample(string? workspacePath) => snapshot;
    }

    [Fact]
    public void Apply_populates_labels_color_bands_directional_network_and_temperature()
    {
        var snap = new SystemMetricsSnapshot(
            CpuPercent: 11.2,
            MemoryPercent: 68.4,
            MemoryUsedBytes: 22L * 1024 * 1024 * 1024,
            MemoryTotalBytes: 32L * 1024 * 1024 * 1024,
            StoragePercent: 87.1,
            StorageUsedBytes: 435L * 1024 * 1024 * 1024,
            StorageTotalBytes: 500L * 1024 * 1024 * 1024,
            StorageLabel: "C:",
            NetworkBytesPerSec: 950 * 1024,
            NetworkRxBytesPerSec: 935 * 1024,
            NetworkTxBytesPerSec: 15 * 1024,
            TemperatureCelsius: 28.4,
            AppCpuPercent: 3.1,
            AppMemoryBytes: 64L * 1024 * 1024,
            AppThreadCount: 18);

        using var vm = new SystemMonitorViewModel(sampler: new StubSampler(snap));
        vm.SampleOnce();

        Assert.True(vm.IsSystemScope);
        Assert.Equal("系统", vm.ScopeLabel);
        Assert.Equal("11%", vm.CpuLabel);
        Assert.True(vm.IsCpuNormal);
        Assert.Equal("68%", vm.MemoryLabel);
        Assert.True(vm.IsMemoryNormal);
        Assert.Equal("87%", vm.StorageLabel);
        Assert.True(vm.IsStorageWarn);
        Assert.Equal("↓935.0K/s", vm.NetworkLabel);
        Assert.True(vm.ShowTemperatureSegment);
        Assert.Equal("28°C", vm.TemperatureLabel);

        // Switch scope to ZCode 应用
        vm.SelectScopeCommand.Execute("app");
        Assert.True(vm.IsAppScope);
        Assert.Equal("应用", vm.ScopeLabel);
        Assert.Equal("3%", vm.CpuLabel);
        Assert.Equal("64MB", vm.MemoryLabel);
        Assert.Equal("18", vm.AppThreadLabel);
        Assert.False(vm.ShowNetworkSegment);
        Assert.False(vm.ShowTemperatureSegment);
        Assert.True(vm.ShowAppThreadsSegment);
    }

    [Fact]
    public void Missing_temperature_hides_sensor_instead_of_faking_zero()
    {
        var snap = new SystemMetricsSnapshot(92, 91, 1, 1, 95, 1, 1, "/", 0, 100, 2048, null);
        using var vm = new SystemMonitorViewModel(sampler: new StubSampler(snap));
        vm.SampleOnce();

        Assert.False(vm.HasTemperature);
        Assert.False(vm.ShowTemperatureSegment);
        Assert.Equal(string.Empty, vm.TemperatureLabel);
        Assert.Equal("↑2.0K/s", vm.NetworkLabel);
        Assert.True(vm.IsCpuHigh);
        Assert.True(vm.IsMemoryHigh);
        Assert.True(vm.IsStorageHigh);
    }

    [Fact]
    public void Narrow_width_and_user_toggle_control_inline_metrics()
    {
        using var vm = new SystemMonitorViewModel();
        Assert.True(vm.ShowInlineMetrics);

        vm.IsNarrowCollapsed = true;
        Assert.False(vm.ShowInlineMetrics);

        vm.IsNarrowCollapsed = false;
        Assert.True(vm.ShowInlineMetrics);

        vm.ToggleExpandedCommand.Execute(null);
        Assert.False(vm.IsExpanded);
        Assert.False(vm.ShowInlineMetrics);
    }

    [Theory]
    [InlineData(-5, "0B/s")]
    [InlineData(512, "512B/s")]
    [InlineData(16179.2, "15.8K/s")]
    [InlineData(2_621_440, "2.5M/s")]
    public void FormatRate_scales_units_cleanly(double bytesPerSec, string expected)
    {
        Assert.Equal(expected, SystemMonitorViewModel.FormatRate(bytesPerSec));
    }

    [Fact]
    public void HostSystemMetricsSampler_samples_live_os_and_process_without_throwing()
    {
        var sampler = new HostSystemMetricsSampler();
        var s = sampler.Sample(Environment.CurrentDirectory);

        Assert.InRange(s.CpuPercent, 0, 100);
        Assert.InRange(s.MemoryPercent, 0, 100);
        Assert.InRange(s.StoragePercent, 0, 100);
        Assert.True(s.MemoryTotalBytes > 0);
        Assert.True(s.StorageTotalBytes > 0);
        Assert.True(s.AppMemoryBytes > 0);
        Assert.True(s.AppThreadCount > 0);
    }
}
