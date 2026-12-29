using CommunityToolkit.Mvvm.ComponentModel;

namespace ZCode.ViewModels.Settings;

/// <summary>One fetched provider model row with multi-select checkbox state and smart-config metadata.</summary>
public sealed partial class SelectableProviderModelViewModel : ObservableObject
{
    private readonly Action<SelectableProviderModelViewModel, bool>? _onToggled;

    public SelectableProviderModelViewModel(
        string modelId,
        bool isSelected = false,
        Action<SelectableProviderModelViewModel, bool>? onToggled = null,
        long? contextWindow = null,
        bool supportsVision = false,
        bool matchedSmartConfig = false)
    {
        ModelId = modelId;
        ContextWindow = contextWindow is > 0 ? contextWindow : null;
        SupportsVision = supportsVision;
        MatchedSmartConfig = matchedSmartConfig;
        // Install the toggle callback AFTER the initial selection: constructing an already-selected
        // row must not fire onToggled for the constructing owner.
        IsSelected = isSelected;
        _onToggled = onToggled;
    }

    public string ModelId { get; }

    public long? ContextWindow { get; }

    public bool SupportsVision { get; }

    public bool MatchedSmartConfig { get; }

    public bool HasContextWindow => ContextWindow is > 0;

    public string ContextWindowLabel => ProviderModelRowViewModel.FormatContextWindow(ContextWindow);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => _onToggled?.Invoke(this, value);
}
