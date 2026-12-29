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
        // Install the toggle callback AFTER the initial selection: constructing an already-selected
        // row must not fire onToggled for the constructing owner.
        IsSelected = isSelected;
        _onToggled = onToggled;
    }

    public string ModelId { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => _onToggled?.Invoke(this, value);
}
