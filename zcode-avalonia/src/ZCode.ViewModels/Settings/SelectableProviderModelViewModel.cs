using CommunityToolkit.Mvvm.ComponentModel;

namespace ZCode.ViewModels.Settings;

/// <summary>One fetched provider model row with multi-select checkbox state.</summary>
public sealed partial class SelectableProviderModelViewModel : ObservableObject
{
    private readonly Action<SelectableProviderModelViewModel, bool>? _onToggled;

    public SelectableProviderModelViewModel(
        string modelId,
        bool isSelected = false,
        Action<SelectableProviderModelViewModel, bool>? onToggled = null)
    {
        ModelId = modelId;
        _isSelected = isSelected;
        _onToggled = onToggled;
    }

    public string ModelId { get; }

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => _onToggled?.Invoke(this, value);
}
