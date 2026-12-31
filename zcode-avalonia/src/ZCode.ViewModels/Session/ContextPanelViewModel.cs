using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Localization;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Session;

/// <summary>
/// Context occupancy + manual compaction (M6.3).
/// <para>
/// <c>session.contextComposition</c> carries the agent's own token breakdown per category. The
/// panel shows the ring-equivalent numbers (used/free/window) and one-click compaction; the
/// transcript itself is the source of truth for the compaction result.
/// </para>
/// </summary>
public sealed partial class ContextPanelViewModel : ObservableObject, IDisposable
{
    private readonly ISessionContextService? _context;
    private readonly Func<string?> _sessionId;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<IReadOnlyList<ModelDescriptor>>? _modelCatalog;
    private readonly Action<SessionContextCompositionEvent>? _onCompositionChanged;
    private int _disposed;

    public ContextPanelViewModel(ISessionContextService? context, Func<string?> sessionId,
        IUiDispatcher? dispatcher = null, Func<IReadOnlyList<ModelDescriptor>>? modelCatalog = null)
    {
        _context = context;
        _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        _modelCatalog = modelCatalog;
        if (_context is not null)
        {
            _onCompositionChanged = evt => _dispatcher.Post(() =>
            {
                if (string.Equals(evt.SessionId, _sessionId(), StringComparison.Ordinal))
                {
                    _ = RefreshAsync();
                }
            });
            _context.ContextCompositionChanged += _onCompositionChanged;
        }
    }

    public ObservableCollection<ContextCategoryViewModel> Categories { get; } = [];

    [ObservableProperty]
    public partial long UsedTokens { get; set; }

    [ObservableProperty]
    public partial long? FreeTokens { get; set; }

    [ObservableProperty]
    public partial long? ContextWindow { get; set; }

    [ObservableProperty]
    public partial string Phase { get; set; } = "—";

    [ObservableProperty]
    public partial string ModelLabel { get; set; } = "—";

    [ObservableProperty]
    public partial bool IsAvailable { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsPopoverOpen { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "上下文未加载";

    [ObservableProperty]
    public partial string ActionFeedback { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CompactInstructions { get; set; } = string.Empty;

    /// <summary>Compact status line for the settings/status bar, e.g. <c>上下文 12.3k / 200k</c>.</summary>
    public string UsageLabel
    {
        get
        {
            var prefix = AppStrings.Pick("上下文", "Context");
            if (!IsAvailable) return $"{prefix} —";
            var total = ContextWindow is > 0 ? FormatTokens(ContextWindow.Value) : "?";
            return $"{prefix} {FormatTokens(UsedTokens)} / {total}";
        }
    }

    public string UsedVsTotalLabel
    {
        get
        {
            if (!IsAvailable) return "—";
            var total = ContextWindow is > 0 ? FormatTokens(ContextWindow.Value) : "?";
            return $"{FormatTokens(UsedTokens)} / {total}";
        }
    }

    public string RemainingLabel
    {
        get
        {
            if (!IsAvailable) return string.Empty;
            var free = FreeTokens ?? (ContextWindow is > 0 ? Math.Max(0L, ContextWindow.Value - UsedTokens) : (long?)null);
            if (free is null) return string.Empty;
            var formatted = FormatTokens(Math.Max(0L, free.Value));
            return AppStrings.Pick($"剩余 {formatted}", $"{formatted} free");
        }
    }

    public bool HasRemainingLabel => !string.IsNullOrEmpty(RemainingLabel);

    public bool HasModelLabel => IsAvailable && !string.IsNullOrWhiteSpace(ModelLabel) && ModelLabel != "—";

    public bool HasCategories => Categories.Count > 0;

    public bool HasActionFeedback => !string.IsNullOrWhiteSpace(ActionFeedback);

    /// <summary>Human-readable localized badge replacing raw protocol tokens like <c>draft-preview</c>.</summary>
    public string PhaseBadge
    {
        get
        {
            if (!IsAvailable) return AppStrings.Pick("未加载", "Idle");
            return Phase switch
            {
                "draft-preview" => AppStrings.Pick("预估", "Estimated"),
                "request" => AppStrings.Pick("实测", "Measured"),
                "" or "—" => AppStrings.Pick("未加载", "Idle"),
                _ => Phase,
            };
        }
    }

    public string CompactButtonText => IsBusy
        ? AppStrings.Get("Str_Context_Compacting")
        : AppStrings.Get("Str_Context_CompactAction");

    public double UsageRatio => ContextWindow is > 0
        ? Math.Clamp((double)UsedTokens / ContextWindow.Value, 0, 1)
        : 0;

    public double UsagePercentValue => Math.Clamp(UsageRatio * 100.0, 0.0, 100.0);

    /// <summary>ZCodeBox-style percent capsule next to the ring (`42%`).</summary>
    public string UsagePercentLabel => IsAvailable && ContextWindow is > 0
        ? $"{Math.Round(UsageRatio * 100, MidpointRounding.AwayFromZero):0}%"
        : "—";

    /// <summary>Occupancy band: Sky below 70%, Warning 70–85%, Danger at/above 85%.</summary>
    public string RingLevel => !IsAvailable || ContextWindow is not > 0
        ? "idle"
        : UsageRatio >= 0.85
            ? "danger"
            : UsageRatio >= 0.70
                ? "warning"
                : "sky";

    public bool IsRingSky => RingLevel == "sky";

    public bool IsRingWarning => RingLevel == "warning";

    public bool IsRingDanger => RingLevel == "danger";

    /// <summary>Concise hover summary on the ring button (full breakdown lives in the popover).</summary>
    public string ContextTooltip
    {
        get
        {
            if (!IsAvailable)
                return AppStrings.Pick("上下文窗口 · 点击查看详情", "Context window · Click to inspect");
            var total = ContextWindow is > 0 ? FormatTokens(ContextWindow.Value) : "?";
            var used = FormatTokens(UsedTokens);
            return AppStrings.Pick(
                $"上下文 {used} / {total} ({UsagePercentLabel}) · 点击查看详情",
                $"Context {used} / {total} ({UsagePercentLabel}) · Click to inspect");
        }
    }

    public bool CanCompact => IsAvailable && _context is not null && !IsBusy;

    partial void OnUsedTokensChanged(long value) => RaiseUsage();

    partial void OnFreeTokensChanged(long? value) => RaiseUsage();

    partial void OnContextWindowChanged(long? value) => RaiseUsage();

    partial void OnPhaseChanged(string value) => OnPropertyChanged(nameof(PhaseBadge));

    partial void OnModelLabelChanged(string value) => OnPropertyChanged(nameof(HasModelLabel));

    partial void OnIsAvailableChanged(bool value) => RaiseUsage();

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCompact));
        OnPropertyChanged(nameof(CompactButtonText));
    }

    partial void OnActionFeedbackChanged(string value) => OnPropertyChanged(nameof(HasActionFeedback));

    [RelayCommand]
    private void TogglePopover()
    {
        IsPopoverOpen = !IsPopoverOpen;
        if (IsPopoverOpen && _context is not null && !IsBusy)
        {
            _ = RefreshAsync();
        }
    }

    public void RefreshLocalizedLabels()
    {
        foreach (var category in Categories) category.RefreshLocalizedLabels();
        RaiseUsage();
        OnPropertyChanged(nameof(PhaseBadge));
        OnPropertyChanged(nameof(CompactButtonText));
    }

    private void RaiseUsage()
    {
        OnPropertyChanged(nameof(UsageLabel));
        OnPropertyChanged(nameof(UsedVsTotalLabel));
        OnPropertyChanged(nameof(RemainingLabel));
        OnPropertyChanged(nameof(HasRemainingLabel));
        OnPropertyChanged(nameof(HasModelLabel));
        OnPropertyChanged(nameof(HasCategories));
        OnPropertyChanged(nameof(UsageRatio));
        OnPropertyChanged(nameof(UsagePercentValue));
        OnPropertyChanged(nameof(UsagePercentLabel));
        OnPropertyChanged(nameof(RingLevel));
        OnPropertyChanged(nameof(IsRingSky));
        OnPropertyChanged(nameof(IsRingWarning));
        OnPropertyChanged(nameof(IsRingDanger));
        OnPropertyChanged(nameof(PhaseBadge));
        OnPropertyChanged(nameof(ContextTooltip));
        OnPropertyChanged(nameof(CanCompact));
    }

    [RelayCommand]
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_context is null) return;
        if (_sessionId() is not { Length: > 0 } sessionId)
        {
            Reset("上下文未加载（无会话）");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _context.GetContextCompositionAsync(sessionId, ct)
                .ConfigureAwait(true);
            // A switch happened while the RPC was in flight: this payload belongs to the old session.
            if (!string.Equals(_sessionId(), sessionId, StringComparison.Ordinal)) return;
            Apply(result);
        }
        catch (Exception ex)
        {
            if (!string.Equals(_sessionId(), sessionId, StringComparison.Ordinal)) return;
            var err = AppStrings.Pick("上下文读取失败：", "Failed to read context: ") + ex.Message;
            Reset(err);
            ActionFeedback = err;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>One-click compaction. The agent ACKs asynchronously; the timeline shows the result.</summary>
    [RelayCommand]
    public async Task CompactAsync(CancellationToken ct = default)
    {
        if (_context is null || IsBusy) return;
        if (_sessionId() is not { Length: > 0 } sessionId) return;
        IsBusy = true;
        ActionFeedback = string.Empty;
        try
        {
            var result = await _context.CompactAsync(sessionId, CompactInstructions, ct)
                .ConfigureAwait(true);
            StatusText = result.AlreadyRunning
                ? AppStrings.Pick("压缩已在进行中，等待完成", "Compaction is already running")
                : AppStrings.Pick("已请求压缩上下文（结果会写入时间线）", "Context compaction requested (result will appear in chat)");
            ActionFeedback = StatusText;
            IsPopoverOpen = false;
            OnPropertyChanged(nameof(CanCompact));
        }
        catch (Exception ex)
        {
            StatusText = AppStrings.Pick("压缩失败：", "Compaction failed: ") + ex.Message;
            ActionFeedback = StatusText;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Apply(SessionContextCompositionResult result)
    {
        var composition = result.Composition;
        if (composition is null)
        {
            Reset(AppStrings.Pick("上下文尚未测量（发一条消息后可用）", "Context not measured yet (send a message first)"));
            return;
        }

        IsAvailable = true;
        UsedTokens = composition.ProviderContextTokens
                     ?? composition.ProviderInputTokens
                     ?? composition.EstimatedTokens;
        FreeTokens = composition.FreeTokens;
        ContextWindow = composition.Model?.ContextWindow
                        ?? (composition.FreeTokens is { } free ? UsedTokens + free : null);
        Phase = composition.Phase;
        ModelLabel = composition.Model is { } model
            ? ModelDisplayFormatter.Format($"{model.ProviderId}/{model.ModelId}", _modelCatalog?.Invoke())
            : "—";
        Categories.Clear();
        if (composition.Categories is { Length: > 0 } rawCategories)
        {
            var ordered = rawCategories
                .Where(category => category is not null && category.Tokens > 0)
                .OrderByDescending(category => category.Tokens)
                .ToArray();
            var shareDenominator = Math.Max(1L, Math.Max(UsedTokens, ordered.Sum(c => c.Tokens)));
            foreach (var category in ordered)
            {
                Categories.Add(new ContextCategoryViewModel(category, shareDenominator));
            }
        }

        ActionFeedback = string.Empty;
        StatusText = AppStrings.Pick(
            $"{PhaseBadge} · {Categories.Count} 类 · 估算 {FormatTokens(composition.EstimatedTokens)}",
            $"{PhaseBadge} · {Categories.Count} groups · est. {FormatTokens(composition.EstimatedTokens)}");
        RaiseUsage();
    }

    private void Reset(string status)
    {
        IsAvailable = false;
        UsedTokens = 0;
        FreeTokens = null;
        ContextWindow = null;
        Phase = "—";
        ModelLabel = "—";
        Categories.Clear();
        ActionFeedback = string.Empty;
        StatusText = status;
        RaiseUsage();
    }

    /// <summary>Shared compact number formatting (also used by the status bar label).</summary>
    public static string FormatTokens(long tokens) => tokens switch
    {
        >= 1_000_000 => (tokens / 1_000_000d).ToString("0.#") + "M",
        >= 1_000 => (tokens / 1_000d).ToString("0.#") + "k",
        _ => tokens.ToString(),
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_context is not null && _onCompositionChanged is not null)
        {
            _context.ContextCompositionChanged -= _onCompositionChanged;
        }
    }
}

/// <summary>One context category row (tokens + share).</summary>
public sealed partial class ContextCategoryViewModel : ObservableObject
{
    private readonly long _totalTokens;

    public ContextCategoryViewModel(ContextCompositionCategoryDto category, long totalTokens = 0)
    {
        Id = category.Id;
        Tokens = category.Tokens;
        Chars = category.Chars;
        ItemCount = category.Items?.Length ?? 0;
        _totalTokens = totalTokens > 0 ? totalTokens : Math.Max(1L, category.Tokens);
    }

    public string Id { get; }

    public long Tokens { get; }

    public long Chars { get; }

    public int ItemCount { get; }

    public bool HasItemCount => ItemCount > 0;

    public string ItemCountLabel => ItemCount > 0
        ? AppStrings.Pick($"{ItemCount} 项", $"{ItemCount}")
        : string.Empty;

    public string TokensLabel => ContextPanelViewModel.FormatTokens(Tokens);

    public double ShareRatio => Math.Clamp((double)Tokens / _totalTokens, 0.0, 1.0);

    public double SharePercentValue => Math.Clamp(ShareRatio * 100.0, 0.0, 100.0);

    public string SharePercentLabel
    {
        get
        {
            if (Tokens <= 0) return "0%";
            var pct = SharePercentValue;
            if (pct < 1.0) return "<1%";
            return $"{Math.Round(pct, MidpointRounding.AwayFromZero):0}%";
        }
    }

    public string Tone => Id switch
    {
        "messages" or "compact_summary" => "accent",
        "system_tool_schemas" or "mcp_tool_schemas" or "app_tool_schemas" or "deferred_tool_schemas" or "tool_prompt" => "warning",
        "skills" => "success",
        _ => "muted",
    };

    public bool IsToneAccent => Tone == "accent";
    public bool IsToneWarning => Tone == "warning";
    public bool IsToneSuccess => Tone == "success";
    public bool IsToneMuted => Tone == "muted";

    public string Label => Id switch
    {
        "system_prompt" => AppStrings.Pick("系统提示", "System prompt"),
        "meta_user_context" => AppStrings.Pick("环境上下文", "User context"),
        "skills" => AppStrings.Pick("技能", "Skills"),
        "tool_prompt" => AppStrings.Pick("工具说明", "Tool instructions"),
        "system_tool_schemas" => AppStrings.Pick("内置工具", "Built-in tools"),
        "mcp_tool_schemas" => AppStrings.Pick("MCP 工具", "MCP tools"),
        "app_tool_schemas" => AppStrings.Pick("应用工具", "App tools"),
        "deferred_tool_schemas" => AppStrings.Pick("按需工具", "Deferred tools"),
        "reminders" => AppStrings.Pick("系统提醒", "Reminders"),
        "compact_summary" => AppStrings.Pick("压缩摘要", "Compact summary"),
        "messages" => AppStrings.Pick("对话历史", "Conversation"),
        _ => Id,
    };

    public string ValueLabel => $"{TokensLabel} · {ItemCount} {AppStrings.Pick("项", "items")}";

    public void RefreshLocalizedLabels()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(ItemCountLabel));
        OnPropertyChanged(nameof(ValueLabel));
    }
}
