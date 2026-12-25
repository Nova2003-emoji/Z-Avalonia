using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Settings → Usage tab. Reads the agent's real usage DB through <c>usage.stats</c>; no local
/// fallback or fabricated numbers. Range changes require an explicit refresh so a slow agent query
/// never blocks the rest of the settings window.
/// </summary>
public sealed partial class UsageViewModel : ObservableObject
{
    private readonly IUsageService? _usage;

    [ObservableProperty]
    private string _selectedRange = "7d";

    [ObservableProperty]
    private string _timeZone = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusText = "用量未加载";

    [ObservableProperty]
    private string _summaryText = "—";

    [ObservableProperty]
    private string _tokensText = "—";

    [ObservableProperty]
    private string _sessionsText = "—";

    [ObservableProperty]
    private string _favoriteModelText = "—";

    [ObservableProperty]
    private string _heatmapText = "—";

    [ObservableProperty]
    private string _generatedText = string.Empty;

    public UsageViewModel(IUsageService? usage = null)
    {
        _usage = usage;
        StatusText = usage is null ? "未连接 hostd（用量不可用）" : "用量未加载";
    }

    public string[] Ranges { get; } = ["7d", "30d", "all"];

    public ObservableCollection<string> ModelLines { get; } = [];

    public ObservableCollection<string> ToolLines { get; } = [];

    public bool IsAvailable => _usage is not null;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_usage is null || IsLoading) return;
        IsLoading = true;
        StatusText = "正在读取用量…";
        try
        {
            var snapshot = await _usage.GetStatsAsync(
                SelectedRange,
                string.IsNullOrWhiteSpace(TimeZone) ? null : TimeZone.Trim());
            Apply(snapshot);
            StatusText = $"用量已更新 · {snapshot.Range} · {snapshot.TimeZone}";
        }
        catch (Exception ex)
        {
            StatusText = "用量读取失败：" + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void Apply(UsageStatsResult snapshot)
    {
        var summary = snapshot.Summary;
        TokensText = $"{FormatNumber(summary.TotalTokens)} tokens（输入 {FormatNumber(summary.InputTokens)} / 输出 {FormatNumber(summary.OutputTokens)} / 缓存读 {FormatNumber(summary.CacheReadTokens)}）";
        SessionsText =
            $"会话 {FormatNumber(summary.TotalSessions)} · 轮次 {FormatNumber(summary.TotalTurns)} · " +
            $"工具调用 {FormatNumber(summary.ToolCallCount)}（错误率 {summary.ToolErrorRate:P1}） · " +
            $"活跃 {FormatNumber(summary.ActiveDays)} 天 · 连续 {FormatNumber(summary.CurrentStreakDays)} 天";
        SummaryText =
            $"缓存命中 {summary.CacheHitRate:P1} · 模型错误率 {summary.ModelErrorRate:P1} · " +
            $"峰值日 {FormatNumber(summary.PeakDayTokens)} tokens · 最长会话 {FormatDuration(summary.LongestSessionMs)}";
        FavoriteModelText = summary.FavoriteModel is { } favorite
            ? $"{favorite.ModelId ?? "未知模型"} · {FormatNumber(favorite.TotalTokens)} tokens · {favorite.Share:P1}"
            : "—";
        var activeDays = snapshot.Heatmap.Weeks
            .SelectMany(week => week.Days)
            .Count(cell => cell is { TotalTokens: > 0 });
        HeatmapText =
            $"{snapshot.Heatmap.StartDate ?? "—"} → {snapshot.Heatmap.EndDate ?? "—"} · " +
            $"活跃 {activeDays} 天 · 峰值 {FormatNumber(snapshot.Heatmap.MaxTokens)}";

        ModelLines.Clear();
        foreach (var model in snapshot.Models.OrderByDescending(model => model.TotalTokens).Take(12))
        {
            ModelLines.Add(
                $"{model.ModelId ?? "未知模型"} · {FormatNumber(model.TotalTokens)} tokens · {model.Share:P1} · {FormatNumber(model.RequestCount)} 次");
        }

        ToolLines.Clear();
        foreach (var tool in snapshot.Tools.OrderByDescending(tool => tool.CallCount).Take(12))
        {
            ToolLines.Add(
                $"{tool.ToolName} · {FormatNumber(tool.CallCount)} 次 · 错误率 {tool.ErrorRate:P1}");
        }

        GeneratedText = snapshot.GeneratedAt > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)snapshot.GeneratedAt)
                .ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : string.Empty;
    }

    private static string FormatNumber(double value) => value switch
    {
        >= 1_000_000 => $"{value / 1_000_000:0.##}M",
        >= 1_000 => $"{value / 1_000:0.##}K",
        _ => value.ToString("0.##"),
    };

    private static string FormatDuration(double milliseconds) => milliseconds switch
    {
        <= 0 => "—",
        < 60_000 => $"{milliseconds / 1000:0.#} 秒",
        < 3_600_000 => $"{milliseconds / 60_000:0.#} 分钟",
        _ => $"{milliseconds / 3_600_000:0.##} 小时",
    };
}
