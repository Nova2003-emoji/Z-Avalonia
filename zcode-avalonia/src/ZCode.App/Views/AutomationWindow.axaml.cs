using Avalonia.Controls;
using Avalonia.Interactivity;
using ZCode.ViewModels.Settings;

namespace ZCode.App.Views;

/// <summary>
/// Independent automation window (cron tasks + local off-peak tasks). Never a Flyout: it is a
/// real top-level window so CJK input/IME and the notification-driven focus rules stay simple.
/// </summary>
public partial class AutomationWindow : Window
{
    public AutomationWindow()
    {
        InitializeComponent();
    }

    public AutomationWindow(AutomationOffPeakViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
