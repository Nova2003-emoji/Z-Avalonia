using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ZCode.ViewModels.Shell;

namespace ZCode.App.Views.Shell;

/// <summary>Bottom terminal dock (pty.open/write/resize through the local service).</summary>
public partial class TerminalDockView : UserControl
{
    public TerminalDockView()
    {
        InitializeComponent();
        // Bubbling is enough here: the single-line command box does not consume Enter itself.
        CommandInput.AddHandler(KeyDownEvent, OnCommandInputKeyDown, RoutingStrategies.Bubble);
    }

    private void OnCommandInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        if (DataContext is not MainViewModel viewModel) return;
        if (!viewModel.Terminal.IsOpen || !viewModel.Terminal.SubmitCommand.CanExecute(null)) return;
        e.Handled = true;
        viewModel.Terminal.SubmitCommand.Execute(null);
    }
}
