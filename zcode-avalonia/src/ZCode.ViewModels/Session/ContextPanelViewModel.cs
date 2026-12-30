using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    public partial string StatusText { get; set; } = "上下文未加载";

    [ObservableProperty]
    public partial string CompactInstructions { get; set; } = string.Empty;

    /// <summary>Compact status line for the settings/status bar, e.g. <c>上下文 12.3k / 200k</c>.</summary>
    public string UsageLabel
    {
        get
        {
            if (!IsAvailable) return "上下文 —";
            var total = ContextWindow is > 0 ? FormatTokens(ContextWindow.Value) : "?";
            return $"上下文 {FormatTokens(UsedTokens)} / {total}";
        }
    }

    public double UsageRatio => ContextWindow is > 0
        ? Math.Clamp((double)UsedTokens / ContextWindow.Value, 0, 1)
        : 0;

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

    /// <summary>Tooltip with the occupancy plus the largest composition categories.</summary>
    public string ContextTooltip
    {
        get
        {
            if (!IsAvailable) return StatusText;
            var total = ContextWindow is > 0 ? FormatTokens(ContextWindow.Value) : "?";
            var builder = new System.Text.StringBuilder();
            builder.Append($"{Phase} · {FormatTokens(UsedTokens)} / {total} ({UsagePercentLabel})");
            foreach (var category in Categories.Take(6))
            {
                builder.Append('\n').Append(category.Label).Append(" · ")
                    .Append(FormatTokens(category.Tokens));
            }

            builder.Append('\n').Append("点击 → 压缩上下文（/compact）");
            return builder.ToString();
        }
    }

    public bool CanCompact => IsAvailable && _context is not null && !IsBusy;

    partial void OnUsedTokensChanged(long value) => RaiseUsage();

    partial void OnContextWindowChanged(long? value) => RaiseUsage();

    partial void OnIsAvailableChanged(bool value) => RaiseUsage();

    private void RaiseUsage()
    {
        OnPropertyChanged(nameof(UsageLabel));
        OnPropertyChanged(nameof(UsageRatio));
        OnPropertyChanged(nameof(UsagePercentLabel));
        OnPropertyChanged(nameof(RingLevel));
        OnPropertyChanged(nameof(IsRingSky));
        OnPropertyChanged(nameof(IsRingWarning));
        OnPropertyChanged(nameof(IsRingDanger));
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
            Reset("上下文读取失败：" + ex.Message);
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
        try
        {
            var result = await _context.CompactAsync(sessionId, CompactInstructions, ct)
                .ConfigureAwait(true);
            StatusText = result.AlreadyRunning
                ? "压缩已在进行中，等待完成"
                : "已请求压缩上下文（结果会写入时间线）";
            OnPropertyChanged(nameof(CanCompact));
        }
        catch (Exception ex)
        {
            StatusText = "压缩失败：" + ex.Message;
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
            Reset("上下文尚未测量（发一条消息后可用）");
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
            foreach (var category in rawCategories
                         .Where(category => category is not null)
                         .OrderByDescending(category => category.Tokens))
            {
                Categories.Add(new ContextCategoryViewModel(category));
            }
        }

        StatusText = $"{Phase} · {Categories.Count} 类 · 估算 {FormatTokens(composition.EstimatedTokens)}";
        RaiseUsage();
    }

    private void Reset(string status)
    {
        IsAvailable = false;
        UsedTokens = 0;
        FreeTokens = null;
        ContextWindow = null;
        Phase = "—";
        Categories.Clear();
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
    public ContextCategoryViewModel(ContextCompositionCategoryDto category)
    {
        Id = category.Id;
        Tokens = category.Tokens;
        Chars = category.Chars;
        ItemCount = category.Items?.Length ?? 0;
    }

    public string Id { get; }

    public long Tokens { get; }

    public long Chars { get; }

    public int ItemCount { get; }

    public string Label => Id switch
    {
        "system_prompt" => "系统提示",
        "meta_user_context" => "用户上下文",
        "skills" => "技能",
        "tool_prompt" => "工具说明",
        "system_tool_schemas" => "内置工具 schema",
        "mcp_tool_schemas" => "MCP 工具 schema",
        "app_tool_schemas" => "应用工具 schema",
        "deferred_tool_schemas" => "延迟加载 schema",
        "reminders" => "提醒",
        "compact_summary" => "压缩摘要",
        "messages" => "消息历史",
        _ => Id,
    };

    public string ValueLabel => $"{ContextPanelViewModel.FormatTokens(Tokens)} · {ItemCount} 项";
}
