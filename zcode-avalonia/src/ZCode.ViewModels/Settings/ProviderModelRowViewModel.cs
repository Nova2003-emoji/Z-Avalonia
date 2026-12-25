using CommunityToolkit.Mvvm.ComponentModel;

namespace ZCode.ViewModels.Settings;

/// <summary>Structured row representing one model under a managed provider in M93 Model Settings.</summary>
public sealed partial class ProviderModelRowViewModel : ObservableObject
{
    private readonly Action<ProviderModelRowViewModel, bool>? _onEnabledToggled;
    private bool _suppressCallback;

    public ProviderModelRowViewModel(
        string modelId,
        long? contextWindow = null,
        bool supportsVision = false,
        bool isEnabled = true,
        Action<ProviderModelRowViewModel, bool>? onEnabledToggled = null)
    {
        _modelId = modelId;
        _contextWindow = contextWindow is > 0 ? contextWindow : null;
        _supportsVision = supportsVision;
        _isEnabled = isEnabled;
        _editModelId = modelId;
        _editContextWindowText = _contextWindow?.ToString() ?? string.Empty;
        _editSupportsVision = supportsVision;
        _onEnabledToggled = onEnabledToggled;
    }

    [ObservableProperty]
    private string _modelId;

    [ObservableProperty]
    private long? _contextWindow;

    [ObservableProperty]
    private bool _supportsVision;

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private bool _isTesting;

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private string _editModelId;

    [ObservableProperty]
    private string _editContextWindowText;

    [ObservableProperty]
    private bool _editSupportsVision;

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
