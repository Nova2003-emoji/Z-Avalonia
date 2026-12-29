using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Local crash reports and the redacted diagnostics export (M6.4). Reading and exporting happen
/// entirely inside hostd; the view model only renders the returned metadata/text.
/// </summary>
public sealed partial class DiagnosticsViewModel : ObservableObject
{
    private readonly IDiagnosticsService? _diagnostics;

    public DiagnosticsViewModel(IDiagnosticsService? diagnostics = null)
    {
        _diagnostics = diagnostics;
        StatusText = diagnostics is null ? "未连接 hostd（诊断不可用）" : "诊断未加载";
    }

    public ObservableCollection<CrashRowViewModel> Crashes { get; } = [];

    public bool IsAvailable => _diagnostics is not null;

    [ObservableProperty]
    public partial CrashRowViewModel? SelectedCrash { get; set; }

    [ObservableProperty]
    public partial string Directory { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ReportText { get; set; } = "选择一个崩溃报告查看内容。";

    [ObservableProperty]
    public partial string ExportPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public string CountLabel => $"{Crashes.Count} 个崩溃报告";

    [RelayCommand]
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_diagnostics is null) return;
        IsBusy = true;
        try
        {
            var result = await _diagnostics.ListCrashesAsync(ct).ConfigureAwait(true);
            Crashes.Clear();
            foreach (var entry in result.Crashes) Crashes.Add(CrashRowViewModel.From(entry));
            Directory = result.Directory;
            StatusText = result.Warnings.Length == 0
                ? CountLabel
                : CountLabel + $" · {result.Warnings.Length} 个警告";
        }
        catch (Exception ex)
        {
            StatusText = "诊断列表加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ReadSelectedAsync(CancellationToken ct = default)
    {
        if (_diagnostics is null || SelectedCrash is null) return;
        IsBusy = true;
        try
        {
            var result = await _diagnostics.ReadCrashAsync(SelectedCrash.File, ct)
                .ConfigureAwait(true);
            ReportText = result.Report.ValueKind == JsonValueKind.Undefined
                ? "（空报告）"
                : result.Report.GetRawText();
            StatusText = "崩溃报告已读取：" + result.File;
        }
        catch (Exception ex)
        {
            StatusText = "读取崩溃报告失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ExportAsync(CancellationToken ct = default)
    {
        if (_diagnostics is null) return;
        IsBusy = true;
        try
        {
            var result = await _diagnostics.ExportAsync(ct).ConfigureAwait(true);
            ExportPath = result.Path;
            StatusText = $"诊断快照已导出（{result.Bytes} 字节，已脱敏）";
        }
        catch (Exception ex)
        {
            StatusText = "导出诊断快照失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed record CrashRowViewModel
{
    public string File { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public long UpdatedAt { get; init; }
    public string? Kind { get; init; }
    public string? Time { get; init; }
    public string? Message { get; init; }

    public string Label => string.IsNullOrEmpty(Message) ? File : $"{File} — {Message}";
    public string MetaLabel => $"{Kind ?? "crash"} · {SizeBytes} B";

    public static CrashRowViewModel From(CrashEntryDto dto) => new()
    {
        File = dto.File,
        SizeBytes = dto.SizeBytes,
        UpdatedAt = dto.UpdatedAt,
        Kind = dto.Kind,
        Time = dto.Time,
        Message = dto.Message,
    };
}
