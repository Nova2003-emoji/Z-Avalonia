using CommunityToolkit.Mvvm.ComponentModel;

namespace ZCode.ViewModels.Settings;

/// <summary>Structured row representing one model under a managed provider in M93 Model Settings.</summary>
public sealed partial class ProviderModelRowViewModel : ObservableObject
{
    private readonly Action<ProviderModelRowViewModel, bool>? _onEnabledToggled;
    private readonly Action<ProviderModelRowViewModel, string>? _onEditModelIdChanged;
    private bool _suppressCallback;
    internal int EditResolveSeq;

    public ProviderModelRowViewModel(
        string modelId,
        long? contextWindow = null,
        bool supportsVision = false,
        bool isEnabled = true,
        Action<ProviderModelRowViewModel, bool>? onEnabledToggled = null,
        bool matchedSmartConfig = false,
        Action<ProviderModelRowViewModel, string>? onEditModelIdChanged = null,
        string? configSource = null,
        string? displayName = null,
        long? maxOutputTokens = null,
        string[]? reasoningLevels = null,
        bool supportsPdf = false,
        bool supportsAudio = false,
        bool supportsVideo = false,
        bool supportsToolCall = false,
        bool supportsJsonSchemaOutput = false,
        bool supportsNativeWebSearch = false,
        bool supportsMidConversationSystem = false)
    {
        ModelId = modelId;
        ContextWindow = contextWindow is > 0 ? contextWindow : null;
        SupportsVision = supportsVision;
        MatchedSmartConfig = matchedSmartConfig;
        ConfigSource = configSource;
        DisplayName = string.IsNullOrWhiteSpace(displayName) || string.Equals(displayName, modelId, StringComparison.Ordinal)
            ? string.Empty
            : displayName.Trim();
        MaxOutputTokens = maxOutputTokens is > 0 ? maxOutputTokens : null;
        ReasoningLevels = reasoningLevels is { Length: > 0 } ? reasoningLevels : null;
        SupportsPdf = supportsPdf;
        SupportsAudio = supportsAudio;
        SupportsVideo = supportsVideo;
        SupportsToolCall = supportsToolCall;
        SupportsJsonSchemaOutput = supportsJsonSchemaOutput;
        SupportsNativeWebSearch = supportsNativeWebSearch;
        SupportsMidConversationSystem = supportsMidConversationSystem;
        // Install the toggle callback AFTER the initial Enabled assignment: the row may be created
        // with isEnabled = false and must not notify its owner while still being constructed.
        IsEnabled = isEnabled;
        _onEnabledToggled = onEnabledToggled;
        EditModelId = modelId;
        EditContextWindowText = ContextWindow?.ToString() ?? string.Empty;
        EditSupportsVision = supportsVision;
        EditMatchedSmartConfig = matchedSmartConfig;
        EditConfigSource = configSource;
        EditDisplayName = DisplayName;
        EditMaxOutputTokensText = MaxOutputTokens?.ToString() ?? string.Empty;
        EditReasoningLevelsText = FormatReasoningLevelsText(ReasoningLevels);
        EditSupportsPdf = supportsPdf;
        EditSupportsAudio = supportsAudio;
        EditSupportsVideo = supportsVideo;
        EditSupportsToolCall = supportsToolCall;
        EditSupportsJsonSchemaOutput = supportsJsonSchemaOutput;
        EditSupportsNativeWebSearch = supportsNativeWebSearch;
        EditSupportsMidConversationSystem = supportsMidConversationSystem;
        _onEditModelIdChanged = onEditModelIdChanged;
    }

    [ObservableProperty]
    public partial string ModelId { get; set; }

    [ObservableProperty]
    public partial long? ContextWindow { get; set; }

    [ObservableProperty]
    public partial bool SupportsVision { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModelsDev))]
    [NotifyPropertyChangedFor(nameof(SmartConfigChipLabel))]
    [NotifyPropertyChangedFor(nameof(SmartConfigToolTip))]
    public partial bool MatchedSmartConfig { get; set; }

    /// <summary><c>"builtin"</c> | <c>"models.dev"</c> | <c>"upstream"</c> | <c>null</c>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModelsDev))]
    [NotifyPropertyChangedFor(nameof(SmartConfigChipLabel))]
    [NotifyPropertyChangedFor(nameof(SmartConfigToolTip))]
    public partial string? ConfigSource { get; set; }

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsTesting { get; set; }

    [ObservableProperty]
    public partial bool IsEditing { get; set; }

    /// <summary>Optional human display name saved as <c>config.displayName</c> (empty = use the model ID).</summary>
    [ObservableProperty]
    public partial string DisplayName { get; set; }

    [ObservableProperty]
    public partial long? MaxOutputTokens { get; set; }

    [ObservableProperty]
    public partial string[]? ReasoningLevels { get; set; }

    [ObservableProperty]
    public partial bool SupportsPdf { get; set; }

    [ObservableProperty]
    public partial bool SupportsAudio { get; set; }

    [ObservableProperty]
    public partial bool SupportsVideo { get; set; }

    [ObservableProperty]
    public partial bool SupportsToolCall { get; set; }

    [ObservableProperty]
    public partial bool SupportsJsonSchemaOutput { get; set; }

    [ObservableProperty]
    public partial bool SupportsNativeWebSearch { get; set; }

    [ObservableProperty]
    public partial bool SupportsMidConversationSystem { get; set; }

    /// <summary>Whether the advanced capability sub-panel is revealed (compact row by default).</summary>
    [ObservableProperty]
    public partial bool IsAdvancedExpanded { get; set; }

    [ObservableProperty]
    public partial string EditModelId { get; set; }

    [ObservableProperty]
    public partial string EditContextWindowText { get; set; }

    [ObservableProperty]
    public partial bool EditSupportsVision { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditIsModelsDev))]
    [NotifyPropertyChangedFor(nameof(EditSmartConfigLabel))]
    public partial bool EditMatchedSmartConfig { get; set; }

    /// <summary>Config source of the live edit-resolution lookup (kept apart from the saved row).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditIsModelsDev))]
    [NotifyPropertyChangedFor(nameof(EditSmartConfigLabel))]
    public partial string? EditConfigSource { get; set; }

    public bool IsModelsDev => MatchedSmartConfig
        && string.Equals(ConfigSource, "models.dev", StringComparison.Ordinal);

    public bool EditIsModelsDev => EditMatchedSmartConfig
        && string.Equals(EditConfigSource, "models.dev", StringComparison.Ordinal);

    public string SmartConfigChipLabel => IsModelsDev ? "models.dev" : "智能配置";

    public string SmartConfigToolTip => IsModelsDev
        ? "已匹配到 models.dev 智能配置"
        : "已匹配到内置智能配置";

    public string EditSmartConfigLabel => EditIsModelsDev
        ? "已匹配到智能配置 (models.dev)"
        : "已匹配到智能配置";

    [ObservableProperty]
    public partial string EditDisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EditMaxOutputTokensText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EditReasoningLevelsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool EditSupportsPdf { get; set; }

    [ObservableProperty]
    public partial bool EditSupportsAudio { get; set; }

    [ObservableProperty]
    public partial bool EditSupportsVideo { get; set; }

    [ObservableProperty]
    public partial bool EditSupportsToolCall { get; set; }

    [ObservableProperty]
    public partial bool EditSupportsJsonSchemaOutput { get; set; }

    [ObservableProperty]
    public partial bool EditSupportsNativeWebSearch { get; set; }

    [ObservableProperty]
    public partial bool EditSupportsMidConversationSystem { get; set; }

    partial void OnEditModelIdChanged(string value)
    {
        if (IsEditing)
        {
            _onEditModelIdChanged?.Invoke(this, value);
        }
    }

    public bool HasContextWindow => ContextWindow is > 0;

    public string ContextWindowLabel => FormatContextWindow(ContextWindow);

    public bool HasDisplayName => !string.IsNullOrWhiteSpace(DisplayName);

    public string DisplayNameOrId => HasDisplayName ? DisplayName : ModelId;

    public bool HasMaxOutputTokens => MaxOutputTokens is > 0;

    public string MaxOutputTokensLabel => MaxOutputTokens is > 0 ? $"输出 {FormatContextWindow(MaxOutputTokens)}" : string.Empty;

    public bool HasReasoningLevels => ReasoningLevels is { Length: > 0 };

    partial void OnContextWindowChanged(long? value)
    {
        OnPropertyChanged(nameof(HasContextWindow));
        OnPropertyChanged(nameof(ContextWindowLabel));
    }

    partial void OnDisplayNameChanged(string value)
    {
        OnPropertyChanged(nameof(HasDisplayName));
        OnPropertyChanged(nameof(DisplayNameOrId));
    }

    partial void OnMaxOutputTokensChanged(long? value)
    {
        OnPropertyChanged(nameof(HasMaxOutputTokens));
        OnPropertyChanged(nameof(MaxOutputTokensLabel));
    }

    partial void OnReasoningLevelsChanged(string[]? value) => OnPropertyChanged(nameof(HasReasoningLevels));

    partial void OnIsEnabledChanged(bool value)
    {
        if (!_suppressCallback)
        {
            _onEnabledToggled?.Invoke(this, value);
        }
    }

    public void SetEnabledSilently(bool isEnabled)
    {
        _suppressCallback = true;
        try
        {
            IsEnabled = isEnabled;
        }
        finally
        {
            _suppressCallback = false;
        }
    }

    /// <summary>Comma-separated reasoning levels (<c>disabled, low, high, max</c>) for the editor.</summary>
    public static string FormatReasoningLevelsText(string[]? levels) =>
        levels is { Length: > 0 } ? string.Join(", ", levels) : string.Empty;

    /// <summary>
    /// Parse <c>disabled; LOW, high  max</c> into distinct lowercase tokens. Returns null when empty
    /// so a save never clears a built-in reasoning list by accident.
    /// </summary>
    public static string[]? ParseReasoningLevelsText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in text.Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var token = part.Trim().ToLowerInvariant();
            if (token.Length > 0 && seen.Add(token)) list.Add(token);
        }
        return list.Count > 0 ? list.ToArray() : null;
    }

    public static string FormatContextWindow(long? contextWindow)
    {
        if (contextWindow is null or <= 0) return string.Empty;
        var value = contextWindow.Value;
        if (value >= 1_000_000)
        {
            var millions = value / 1_000_000.0;
            return millions == Math.Floor(millions) ? $"{(long)millions}M" : $"{millions:0.#}M";
        }
        if (value >= 1_000)
        {
            var thousands = value / 1_000.0;
            return thousands == Math.Floor(thousands) ? $"{(long)thousands}K" : $"{thousands:0.#}K";
        }
        return value.ToString();
    }
}
