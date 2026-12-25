using Avalonia;
using Avalonia.Controls;

namespace ZCode.App.Views.Shell;

/// <summary>
/// M8.1 sleek 40px single-row frameless title bar. On Windows, adds trailing safe space for
/// the native min/max/close window buttons when ExtendClientAreaToDecorationsHint is enabled.
/// </summary>
public partial class TitleBarView : UserControl
{
    public TitleBarView()
    {
        InitializeComponent();
        // Native window title bar is used on all platforms (M8.3): keep symmetric padding.
    }
}
