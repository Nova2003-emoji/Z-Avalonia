using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ZCode.ViewModels.Settings;

namespace ZCode.App.Views;

/// <summary>Independent settings window wrapper hosting <see cref="Shell.SettingsView"/> for backwards compatibility.</summary>
public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
    }

    public SettingsWindow(SettingsViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private void OnViewCloseRequested(object? sender, EventArgs e) => Close();

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }
}
