using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Settings → Data &amp; Stats foundation (M7.0b, ready for M7.1): read-only local SQLite statistics
/// with scope/window/currency switches, sortable model/session/project lists and CSV/JSON export.
/// No conversation text ever crosses this boundary.
/// </summary>
public sealed partial class UsageDetailViewModel : ObservableObject
{
    private readonly ITelemetryService? _telemetry;
    private readonly Func<string?> _sessionId;
    private readonly Func<string?> _projectId;
    private readonly Func<IReadOnlyList<ModelDescriptor>>? _modelCatalog;

    [ObservableProperty]
    public partial string SelectedScope { get; set; } = "all";

    [ObservableProperty]
    public partial string SelectedWindow { get; set; } = "7d";

    [ObservableProperty]
    public partial string SortMode { get; set; } = "tokens";

    [ObservableProperty]
    public partial bool IsCny { get; set; }

    public string CurrencyLabel => IsCny ? "币种：¥" : "币种：$";

    partial void OnIsCnyChanged(bool value) => OnPropertyChanged(nameof(CurrencyLabel));

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "统计未加载";

    [ObservableProperty]
    public partial string OverviewText { get; set; } = "—";

    [ObservableProperty]
    public partial string RateText { get; set; } = "—";

    [ObservableProperty]
    public partial string TokensText { get; set; } = "—";

    [ObservableProperty]
    public partial string CacheText { get; set; } = "—";

    [ObservableProperty]
    public partial string CostText { get; set; } = "—";

    [ObservableProperty]
    public partial string ToolText { get; set; } = "—";

    [ObservableProperty]
    public partial string DailyText { get; set; } = "—";

    [ObservableProperty]
    public partial string KpiTokensValue { get; set; } = "—";

    [ObservableProperty]
    public partial string KpiRequestsValue { get; set; } = "—";

    [ObservableProperty]
    public partial string KpiSpeedValue { get; set; } = "—";

    [ObservableProperty]
    public partial string KpiCostValue { get; set; } = "—";

    [ObservableProperty]
    public partial string KpiTokensCaption { get; set; } = "总 Tokens";

    [ObservableProperty]
    public partial string KpiRequestsCaption { get; set; } = "请求 · 轮次";

    [ObservableProperty]
    public partial string KpiSpeedCaption { get; set; } = "平均速度";

    [ObservableProperty]
    public partial string KpiCostCaption { get; set; } = "预估费用";

    [ObservableProperty]
    public partial string? LastExportPath { get; set; }

    [ObservableProperty]
    public partial string? TurnId { get; set; }

    [ObservableProperty]
    public partial string ExportStatusText { get; set; } = "尚未导出";

    public UsageDetailViewModel(ITelemetryService? telemetry = null,
        Func<string?>? sessionId = null, Func<string?>? projectId = null,
        Func<IReadOnlyList<ModelDescriptor>>? modelCatalog = null)
    {
        _telemetry = telemetry;
        _sessionId = sessionId ?? (() => null);
        _projectId = projectId ?? (() => null);
        _modelCatalog = modelCatalog;
        StatusText = telemetry is null ? "本地服务未就绪（统计不可用）" : "统计未加载";
    }

    public string[] Scopes { get; } = ["turn", "session", "project", "all"];

    public string[] Windows { get; } = ["today", "7d", "30d", "90d", "365d", "all"];

    public string[] SortModes { get; } = ["tokens", "cost", "rate"];

    public LocalizedOption[] ScopeOptions { get; } =
    [
        new("turn", "当前轮"),
        new("session", "当前会话"),
        new("project", "当前项目"),
        new("all", "全部"),
    ];

    public LocalizedOption[] WindowOptions { get; } =
    [
        new("today", "今日"),
        new("7d", "近 7 天"),
        new("30d", "近 30 天"),
        new("90d", "近 90 天"),
        new("365d", "近一年"),
        new("all", "全部"),
    ];

    public LocalizedOption[] SortModeOptions { get; } =
    [
        new("tokens", "Token"),
        new("cost", "费用"),
        new("rate", "速率"),
    ];

    public bool IsAvailable => _telemetry is not null;

    public UsageDetailResult? LastResult { get; private set; }

    public ObservableCollection<string> ModelLines { get; } = [];

    public ObservableCollection<string> SessionLines { get; } = [];

    public ObservableCollection<string> ProjectLines { get; } = [];

    public ObservableCollection<string> ToolLines { get; } = [];

    partial void OnSortModeChanged(string value) => Render(LastResult);

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_telemetry is null || IsLoading) return;
        IsLoading = true;
        StatusText = "正在读取本地统计…";
        try
        {
            var parameters = BuildParams();
            if (parameters.Scope == "turn" && string.IsNullOrEmpty(parameters.TurnId))
            {
                // The settings page has no turn picker: default to the newest completed turn.
                var metrics = await _telemetry.GetTurnMetricsAsync(parameters.SessionId)
                    .ConfigureAwait(true);
                var latest = metrics.Latest ?? metrics.Active;
                if (latest is null)
                {
                    StatusText = "当前会话还没有可统计的轮次";
                    return;
                }

                TurnId = latest.TurnId;
                parameters = BuildParams();
            }

            var result = await _telemetry.GetUsageDetailAsync(parameters).ConfigureAwait(true);
            LastResult = result;
            Render(result);
            StatusText = $"统计已更新 · {result.Scope} · {result.Window}";
        }
        catch (Exception ex)
        {
            StatusText = "统计读取失败：" + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    public async Task ToggleCurrencyAsync()
    {
        IsCny = !IsCny;
        if (LastResult is null)
        {
            await RefreshAsync().ConfigureAwait(true);
            return;
        }

        Render(LastResult);
        // Costs are returned in both currencies, so the switch is instant; a refresh keeps the
        // header currency field consistent with the host query.
        await RefreshAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task ExportAsync(string? format)
    {
        if (_telemetry is null) return;
        var normalized = string.Equals(format, "json", StringComparison.OrdinalIgnoreCase)
            ? "json"
            : "csv";
        ExportStatusText = $"正在导出 {normalized.ToUpperInvariant()}…";
        try
        {
            var parameters = BuildParams();
            var result = await _telemetry.ExportUsageAsync(new UsageExportParams
            {
                Scope = parameters.Scope,
                Window = parameters.Window,
                SessionId = parameters.SessionId,
                TurnId = parameters.TurnId,
                ProjectId = parameters.ProjectId,
                Currency = parameters.Currency,
                TzOffsetMinutes = parameters.TzOffsetMinutes,
                Format = normalized,
            }).ConfigureAwait(true);
            LastExportPath = result.Path;
            ExportStatusText = $"已导出 {result.Rows} 行 · {result.Bytes / 1024.0:0.#} KiB · {result.Path}";
        }
        catch (Exception ex)
        {
            ExportStatusText = "导出失败：" + ex.Message;
        }
    }

    public UsageDetailParams BuildParams()
    {
        var scope = SelectedScope;
        return new UsageDetailParams
        {
            Scope = scope,
            Window = SelectedWindow,
            SessionId = scope is "turn" or "session" ? _sessionId() : null,
            TurnId = scope == "turn" ? TurnId : null,
            ProjectId = scope == "project" ? _projectId() : null,
            Currency = IsCny ? "CNY" : "USD",
            TzOffsetMinutes = (int)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.Now).TotalMinutes,
        };
    }

    private void Render(UsageDetailResult? result)
    {
        ModelLines.Clear();
        SessionLines.Clear();
        ProjectLines.Clear();
        ToolLines.Clear();
        if (result is null)
        {
            OverviewText = "—";
            RateText = "—";
            TokensText = "—";
            CacheText = "—";
            CostText = "—";
            ToolText = "—";
            DailyText = "—";
            KpiTokensValue = "—";
            KpiRequestsValue = "—";
            KpiSpeedValue = "—";
            KpiCostValue = "—";
            return;
        }

        var overview = result.Overview;
        KpiTokensValue = FormatTokens(overview.TotalTokens);
        KpiRequestsValue = $"{FormatTokens(overview.Requests)} · {FormatTokens(overview.Turns)} 轮";
        KpiSpeedValue = $"{overview.AvgTokPerSec:0.0} tok/s";
        KpiCostValue = Money(overview.CostUsd, overview.CostCny);
        TokensText =
            $"总 {FormatTokens(overview.TotalTokens)}（输入 {FormatTokens(overview.InputTokens)} / " +
            $"输出 {FormatTokens(overview.OutputTokens)}）· {FormatTokens(overview.Requests)} 次请求 · " +
            $"{FormatTokens(overview.Turns)} 轮";
        CacheText =
            $"缓存命中 {overview.CacheHitRate:P1} · 缓存读 {FormatTokens(overview.CacheReadTokens)} · " +
            $"缓存写 {FormatTokens(overview.CacheWriteTokens)}";
        RateText =
            $"均速 {overview.AvgTokPerSec:0.0} tok/s · P50 {overview.P50TokPerSec:0.0} · " +
            $"P95 {overview.P95TokPerSec:0.0} · TTFT {overview.AvgTtftMs / 1000.0:0.0}s";
        CostText = Money(overview.CostUsd, overview.CostCny);
        ToolText = $"工具 {FormatTokens(overview.ToolCalls)} 次 · 错误 {FormatTokens(overview.ToolErrors)}";
        OverviewText =
            $"均耗时 {overview.AvgDurationMs / 1000.0:0.0}s · P50 {overview.P50DurationMs / 1000.0:0.0}s · " +
            $"P95 {overview.P95DurationMs / 1000.0:0.0}s · 汇率 1 USD = {result.ExchangeRate:0.##} CNY";

        var models = Sort(result.Models,
            model => model.Tokens, model => model.AvgTokPerSec, model => model.CostUsd);
        var catalog = _modelCatalog?.Invoke();
        foreach (var model in models.Take(20))
        {
            ModelLines.Add(
                $"{ModelDisplayFormatter.Format(model.Model, catalog)}\n  {FormatTokens(model.Tokens)} tok · {model.AvgTokPerSec:0.0} tok/s · " +
                $"命中 {model.CacheHitRate:P0} · {Money(model.CostUsd, model.CostCny)}");
        }

        var sessions = Sort(result.Sessions,
            session => session.Tokens, session => session.AvgTokPerSec, session => session.CostUsd);
        foreach (var session in sessions.Take(20))
        {
            SessionLines.Add(
                $"{ShortTitle(session.Title, session.SessionId)}\n  {FormatTokens(session.Tokens)} tok · " +
                $"{session.AvgTokPerSec:0.0} tok/s · {Money(session.CostUsd, session.CostCny)}");
        }

        var projects = Sort(result.Projects,
            project => project.Tokens, project => project.Requests, project => project.CostUsd);
        foreach (var project in projects.Take(20))
        {
            ProjectLines.Add(
                $"{project.ProjectId}\n  {FormatTokens(project.Tokens)} tok · " +
                $"{FormatTokens(project.Sessions)} 会话 · {Money(project.CostUsd, project.CostCny)}");
        }

        foreach (var tool in result.Tools.OrderByDescending(tool => tool.Calls).Take(20))
        {
            ToolLines.Add(
                $"{ToolDisplayName(tool.ToolName, tool.Category)}\n  {FormatTokens(tool.Calls)} 次 · " +
                $"错误率 {tool.ErrorRate:P1} · {tool.AvgDurationMs:0}ms");
        }

        DailyText = result.Daily.Length == 0
            ? "—"
            : string.Join(" · ", result.Daily
                .OrderByDescending(point => point.Date)
                .Take(7)
                .Select(point =>
                    $"{point.Date} {FormatTokens(point.Tokens)} tok / {Money(point.CostUsd, point.CostUsd * result.ExchangeRate)}"));
    }

    private IEnumerable<T> Sort<T>(T[] items, Func<T, long> tokens, Func<T, double> rate,
        Func<T, double> costValue)
    {
        return SortMode switch
        {
            "cost" => items.OrderByDescending(costValue),
            "rate" => items.OrderByDescending(rate),
            _ => items.OrderByDescending(tokens),
        };
    }

    /// <summary>
    /// The agent reports both a display name and an internal category. When they are the same
    /// (`Bash`/`Bash`) the list shows the name once instead of the old `Bash (Bash)`.
    /// </summary>
    public static string ToolDisplayName(string toolName, string category)
    {
        var name = string.IsNullOrWhiteSpace(toolName) ? category : toolName;
        if (string.IsNullOrWhiteSpace(category) ||
            string.Equals(name, category, StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(name) ? "Other" : name;
        }

        return $"{name}（{category}）";
    }

    private string Money(double usd, double cny) => IsCny ? $"¥{cny:0.0000}" : $"${usd:0.0000}";

    private static string ShortTitle(string title, string fallback) =>
        string.IsNullOrWhiteSpace(title) ? fallback : title;

    public static string FormatTokens(long value) => value switch
    {
        >= 1_000_000 => (value / 1_000_000.0).ToString("0.##", CultureInfo.InvariantCulture) + "M",
        >= 10_000 => (value / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K",
        _ => value.ToString("N0", CultureInfo.InvariantCulture),
    };
}
