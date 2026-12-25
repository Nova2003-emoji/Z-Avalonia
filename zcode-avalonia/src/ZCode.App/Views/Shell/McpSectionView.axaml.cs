using Avalonia;
using Avalonia.Controls;
namespace ZCode.App.Views.Shell;
public partial class McpSectionView : UserControl
{
    public static readonly StyledProperty<bool> ShowTopToolbarProperty =
        AvaloniaProperty.Register<McpSectionView, bool>(nameof(ShowTopToolbar), defaultValue: true);

    public bool ShowTopToolbar
    {
        get => GetValue(ShowTopToolbarProperty);
        set => SetValue(ShowTopToolbarProperty, value);
    }

    public McpSectionView() { InitializeComponent(); }
}
