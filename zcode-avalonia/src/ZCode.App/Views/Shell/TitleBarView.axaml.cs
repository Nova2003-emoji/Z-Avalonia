using Avalonia.Controls;
using ZCode.ViewModels.Shell;

namespace ZCode.App.Views.Shell;

/// <summary>
/// M8.1 sleek 40px single-row title bar with workspace breadcrumb, Ctrl+K command trigger,
/// live system telemetry pill bar, and layout/theme controls.
/// </summary>
public partial class TitleBarView : UserControl
{
    public TitleBarView()
    {
        InitializeComponent();
        SizeChanged += OnTitleBarSizeChanged;
    }

    private void OnTitleBarSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.SystemMonitor.IsNarrowCollapsed = e.NewSize.Width < 1180;
        }
    }
}
