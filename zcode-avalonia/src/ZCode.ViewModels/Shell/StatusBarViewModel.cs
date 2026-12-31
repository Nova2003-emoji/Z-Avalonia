using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Localization;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// M7.0b status bar aggregator: live <c>tok/s</c>, TTFT, turn/session/project tokens, estimated
/// cost (USD/CNY switch), tool calls with a red error badge, context occupancy, Git branch/changes
/// and host/app memory. It listens to <c>evt.session.turnMetrics</c> and lazily re-reads
/// <c>usage.detail</c> for the session/project totals at the end of a turn.
/// </summary>
public sealed partial class StatusBarViewModel : ObservableObject, IDisposable
{
    /// <summary>Default USD→CNY rate, mirrored from <c>zcode_core::usage_detail</c>.</summary>
    public const double UsdCnyRate = 7.25;

    private readonly ITelemetryService? _telemetry;
    private readonly Func<string?> _sessionId;
    private readonly Func<string?>? _projectId;
    private readonly IUiDispatcher _dispatcher;
    private readonly Action<TurnMetricsDto>? _onMetrics;
    private int _disposed;

    private TurnMetricsDto? _active;
    private long _sessionTokens;
    private long _projectTokens;
    private long _sessionToolCalls;
    private long _sessionToolErrors;
    private double _sessionAvgTokPerSec;
    private double _sessionAvgTtftMs;
    private double _sessionCostUsd;
    private double _sessionCostCny;
    private bool _hasSessionUsage;
    private int _usageRefreshRunning;
    private string? _usageSessionId;

    [ObservableProperty]
    public partial string TokenRateLabel { get; set; } = "— tok/s";

    [ObservableProperty]
    public partial string TtftLabel { get; set; } = "TTFT —";

    [ObservableProperty]
    public partial string TurnTokensLabel { get; set; } = "本轮 —";

    [ObservableProperty]
    public partial string SessionTokensLabel { get; set; } = "会话 —";

    [ObservableProperty]
    public partial string ProjectTokensLabel { get; set; } = "项目 —";

    [ObservableProperty]
    public partial string EstimatedCostLabel { get; set; } = "≈ $—";

    [ObservableProperty]
    public partial string ToolCallsLabel { get; set; } = "工具 —";

    [ObservableProperty]
    public partial long ToolErrors { get; set; }

    [ObservableProperty]
    public partial string ContextLabel { get; set; } = "上下文 —";

    [ObservableProperty]
    public partial string GitBranchLabel { get; set; } = "—";

    [ObservableProperty]
    public partial string GitCountLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string HostMemoryLabel { get; set; } = "host —";

    [ObservableProperty]
    public partial string AppMemoryLabel { get; set; } = "app —";

    [ObservableProperty]
    public partial bool IsCny { get; set; }

    public StatusBarViewModel(
        ITelemetryService? telemetry,
        Func<string?> sessionId,
        IUiDispatcher? dispatcher = null,
        Func<string?>? projectId = null)
    {
        _telemetry = telemetry;
        _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
        _projectId = projectId;
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        if (_telemetry is not null)
        {
            _onMetrics = metrics => _dispatcher.Post(() => Apply(metrics));
            _telemetry.TurnMetricsReceived += _onMetrics;
        }
    }

    /// <summary>True when the latest turn had at least one failed tool call (red badge).</summary>
    public bool HasToolErrors => ToolErrors > 0;

    public string CurrencySymbol => IsCny ? "¥" : "$";

    /// <summary>Last live/final snapshot (null before the first turn).</summary>
    public TurnMetricsDto? LastMetrics { get; private set; }

    partial void OnToolErrorsChanged(long value) => OnPropertyChanged(nameof(HasToolErrors));

    partial void OnIsCnyChanged(bool value)
    {
        OnPropertyChanged(nameof(CurrencySymbol));
        RenderCost();
    }

    /// <summary>Reset per-session counters when the shell switches sessions.</summary>
    public void Reset()
    {
        _active = null;
        LastMetrics = null;
        _sessionTokens = 0;
        _projectTokens = 0;
        _sessionToolCalls = 0;
        _sessionToolErrors = 0;
        _sessionAvgTokPerSec = 0;
        _sessionAvgTtftMs = 0;
        _sessionCostUsd = 0;
        _sessionCostCny = 0;
        _hasSessionUsage = false;
        _usageSessionId = null;
        TokenRateLabel = "— tok/s";
        TtftLabel = "TTFT —";
        TurnTokensLabel = $"{AppStrings.Pick("本轮", "Turn")} —";
        SessionTokensLabel = $"{AppStrings.Pick("会话", "Session")} —";
        ProjectTokensLabel = $"{AppStrings.Pick("项目", "Project")} —";
        EstimatedCostLabel = $"≈ {CurrencySymbol}—";
        ToolCallsLabel = $"{AppStrings.Pick("工具", "Tools")} —";
        ToolErrors = 0;
    }

    /// <summary>Refresh localized prefixes when UI language changes at runtime.</summary>
    public void RefreshLocalizedLabels()
    {
        if (LastMetrics is { } m)
        {
            TurnTokensLabel = $"{AppStrings.Pick("本轮", "Turn")} {FormatTokens(m.OutputTokens)}";
            ToolCallsLabel = $"{AppStrings.Pick("工具", "Tools")} {FormatTokens(m.ToolCalls)}";
        }
        else if (_hasSessionUsage)
        {
            TurnTokensLabel = $"{AppStrings.Pick("本轮", "Turn")} —";
            ToolCallsLabel = $"{AppStrings.Pick("工具", "Tools")} {FormatTokens(_sessionToolCalls)}";
        }
        else
        {
            TurnTokensLabel = $"{AppStrings.Pick("本轮", "Turn")} —";
            ToolCallsLabel = $"{AppStrings.Pick("工具", "Tools")} —";
        }

        SessionTokensLabel = _hasSessionUsage
            ? $"{AppStrings.Pick("会话", "Session")} {FormatTokens(_sessionTokens)}"
            : $"{AppStrings.Pick("会话", "Session")} —";
        ProjectTokensLabel = _projectTokens > 0
            ? $"{AppStrings.Pick("项目", "Project")} {FormatTokens(_projectTokens)}"
            : $"{AppStrings.Pick("项目", "Project")} —";
    }

    /// <summary>Fold one <c>evt.session.turnMetrics</c> or <c>session.turnMetrics</c> entry.</summary>
    public void Apply(TurnMetricsDto metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        var current = _sessionId();
        if (!string.IsNullOrEmpty(metrics.SessionId) && !string.IsNullOrEmpty(current) &&
            !string.Equals(metrics.SessionId, current, StringComparison.Ordinal))
        {
            return;
        }

        LastMetrics = metrics;
        TokenRateLabel = metrics.TokPerSec > 0 || metrics.OutputTokens > 0 || metrics.DurationMs > 0
            ? $"{metrics.TokPerSec:0.0} tok/s"
            : _sessionAvgTokPerSec > 0 ? $"{_sessionAvgTokPerSec:0.0} tok/s" : "— tok/s";
        TtftLabel = metrics.TtftMs is { } ttft
            ? $"TTFT {ttft / 1000.0:0.0}s"
            : _sessionAvgTtftMs > 0 ? $"TTFT {_sessionAvgTtftMs / 1000.0:0.0}s" : "TTFT —";
        TurnTokensLabel = $"{AppStrings.Pick("本轮", "Turn")} {FormatTokens(metrics.OutputTokens)}";
        ToolCallsLabel = $"{AppStrings.Pick("工具", "Tools")} {FormatTokens(metrics.ToolCalls)}";
        ToolErrors = metrics.ToolErrors;
        if (metrics.IsRunning) _active = metrics;
        else _active = null;
        RenderCost();

        if (!metrics.IsRunning)
        {
            // A finished turn: refresh the session/project totals from the local usage DB.
            _ = RefreshUsageAsync();
        }
    }

    private void RenderCost()
    {
        var fallback = LastMetrics;
        var usd = _active?.CostUsd ?? (_sessionCostUsd > 0 ? _sessionCostUsd : fallback?.CostUsd ?? 0);
        var cny = _active?.CostCny ?? (_sessionCostCny > 0 ? _sessionCostCny : fallback?.CostCny ?? 0);
        EstimatedCostLabel = usd <= 0 && cny <= 0
            ? $"≈ {CurrencySymbol}—"
            : $"≈ {Money(usd, cny)}";
    }

    /// <summary>Re-read session + project totals for the active session (coalesced).</summary>
    public async Task RefreshUsageAsync(CancellationToken ct = default)
    {
        if (_telemetry is null) return;
        var sessionId = _sessionId();
        if (string.IsNullOrEmpty(sessionId)) return;
        if (Interlocked.Exchange(ref _usageRefreshRunning, 1) != 0) return;
        try
        {
            if (!string.Equals(_usageSessionId, sessionId, StringComparison.Ordinal))
            {
                _usageSessionId = sessionId;
                _sessionTokens = 0;
                _projectTokens = 0;
                _sessionCostUsd = 0;
                _sessionCostCny = 0;
            }

            var session = await _telemetry.GetUsageDetailAsync(new UsageDetailParams
            {
                Scope = "session",
                Window = "all",
                SessionId = sessionId,
                Currency = IsCny ? "CNY" : "USD",
                TzOffsetMinutes = LocalOffsetMinutes(),
            }, ct).ConfigureAwait(true);
            _sessionTokens = session.Overview.TotalTokens;
            _sessionCostUsd = session.Overview.CostUsd;
            _sessionCostCny = session.Overview.CostCny;
            _sessionToolCalls = session.Overview.ToolCalls;
            _sessionToolErrors = session.Overview.ToolErrors;
            _sessionAvgTokPerSec = session.Overview.AvgTokPerSec;
            _sessionAvgTtftMs = session.Overview.AvgTtftMs;
            _hasSessionUsage = true;
            SessionTokensLabel = $"{AppStrings.Pick("会话", "Session")} {FormatTokens(_sessionTokens)}";

            // Historical sessions (no live/in-memory turn yet) or idle fallback: surface real DB stats
            // instead of leaving tok/s, TTFT, and tool count stuck at dashes/zeros.
            if (_active is null)
            {
                if ((LastMetrics is null || LastMetrics.TokPerSec <= 0) && _sessionAvgTokPerSec > 0)
                    TokenRateLabel = $"{_sessionAvgTokPerSec:0.0} tok/s";
                if (LastMetrics?.TtftMs is null && _sessionAvgTtftMs > 0)
                    TtftLabel = $"TTFT {_sessionAvgTtftMs / 1000.0:0.0}s";
                if (LastMetrics is null && (_sessionToolCalls > 0 || session.Overview.Turns > 0))
                {
                    ToolCallsLabel = $"{AppStrings.Pick("工具", "Tools")} {FormatTokens(_sessionToolCalls)}";
                    ToolErrors = _sessionToolErrors;
                }
            }

            var projectId = _projectId?.Invoke();
            if (!string.IsNullOrEmpty(projectId))
            {
                var project = await _telemetry.GetUsageDetailAsync(new UsageDetailParams
                {
                    Scope = "project",
                    Window = "all",
                    ProjectId = projectId,
                    Currency = IsCny ? "CNY" : "USD",
                    TzOffsetMinutes = LocalOffsetMinutes(),
                }, ct).ConfigureAwait(true);
                _projectTokens = project.Overview.TotalTokens;
                ProjectTokensLabel = $"{AppStrings.Pick("项目", "Project")} {FormatTokens(_projectTokens)}";
            }

            RenderCost();
        }
        catch (Exception)
        {
            // Status bar telemetry is best-effort; the next turn retries.
        }
        finally
        {
            Interlocked.Exchange(ref _usageRefreshRunning, 0);
        }
    }

    /// <summary>Seed the readout from <c>session.turnMetrics</c> without waiting for a frame.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_telemetry is null) return;
        try
        {
            var result = await _telemetry.GetTurnMetricsAsync(_sessionId(), ct: ct)
                .ConfigureAwait(true);
            if (result.Active is not null) Apply(result.Active);
            else if (result.Latest is not null) Apply(result.Latest);
        }
        catch (Exception)
        {
            Reset();
        }

        await RefreshUsageAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    private void ToggleCurrency()
    {
        IsCny = !IsCny;
        _ = RefreshUsageAsync();
    }

    /// <summary>Context occupancy readout (owned by <c>ContextPanelViewModel</c>).</summary>
    public void SetContext(string label) => ContextLabel = label;

    public void SetGit(string branch, string changes)
    {
        GitBranchLabel = string.IsNullOrWhiteSpace(branch) ? "—" : branch;
        GitCountLabel = changes;
    }

    public void SetMemory(string host, string app)
    {
        HostMemoryLabel = host;
        AppMemoryLabel = app;
    }

    private static int LocalOffsetMinutes() =>
        (int)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.Now).TotalMinutes;

    private string Money(double usd, double cny) => IsCny
        ? $"¥{cny:0.0000}"
        : $"${usd:0.0000}";

    public static string FormatTokens(long value) => value switch
    {
        >= 1_000_000 => (value / 1_000_000.0).ToString("0.##", CultureInfo.InvariantCulture) + "M",
        >= 10_000 => (value / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K",
        _ => value.ToString("N0", CultureInfo.InvariantCulture),
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_telemetry is not null && _onMetrics is not null)
        {
            _telemetry.TurnMetricsReceived -= _onMetrics;
        }
    }
}
