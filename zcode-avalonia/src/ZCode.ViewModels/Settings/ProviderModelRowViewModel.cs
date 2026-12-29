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
        string? configSource = null)
    {
        ModelId = modelId;
        ContextWindow = contextWindow is > 0 ? contextWindow : null;
        SupportsVision = supportsVision;
        MatchedSmartConfig = matchedSmartConfig;
        ConfigSource = configSource;
        // Install the toggle callback AFTER the initial Enabled assignment: the row may be created
        // with isEnabled = false and must not notify its owner while still being constructed.
        IsEnabled = isEnabled;
        _onEnabledToggled = onEnabledToggled;
        EditModelId = modelId;
        EditContextWindowText = ContextWindow?.ToString() ?? string.Empty;
        EditSupportsVision = supportsVision;
        EditMatchedSmartConfig = matchedSmartConfig;
        EditConfigSource = configSource;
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

    partial void OnEditModelIdChanged(string value)
    {
        if (IsEditing)
        {
            _onEditModelIdChanged?.Invoke(this, value);
        }
    }

    public bool HasContextWindow => ContextWindow is > 0;

    public string ContextWindowLabel => FormatContextWindow(ContextWindow);

    partial void OnContextWindowChanged(long? value)
    {
        OnPropertyChanged(nameof(HasContextWindow));
        OnPropertyChanged(nameof(ContextWindowLabel));
    }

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
