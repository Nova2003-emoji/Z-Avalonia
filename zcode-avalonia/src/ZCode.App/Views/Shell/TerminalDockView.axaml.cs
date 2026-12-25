using Avalonia.Controls;

namespace ZCode.App.Views.Shell;

/// <summary>Bottom terminal dock (pty.open/write/resize through hostd).</summary>
public partial class TerminalDockView : UserControl
{
    public TerminalDockView() => InitializeComponent();
}
