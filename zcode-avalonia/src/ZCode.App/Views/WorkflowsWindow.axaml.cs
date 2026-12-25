using Avalonia.Controls;
using Avalonia.Interactivity;
using ZCode.ViewModels.Settings;

namespace ZCode.App.Views;

/// <summary>Independent dynamic-workflow window (never a Flyout: CJK IME stays predictable).</summary>
public partial class WorkflowsWindow : Window
{
    public WorkflowsWindow()
    {
        InitializeComponent();
    }

    public WorkflowsWindow(WorkflowsViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
