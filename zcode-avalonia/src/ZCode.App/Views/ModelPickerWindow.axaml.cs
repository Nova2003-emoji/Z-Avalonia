using Avalonia.Controls;
using Avalonia.Interactivity;
using ZCode.ViewModels.Session;

namespace ZCode.App.Views;

/// <summary>
/// Independent model picker window. A ComboBox/Flyout would sit inside the composer and break the
/// IME rule for shell surfaces; the selection itself is session-scoped and applied on change.
/// </summary>
public partial class ModelPickerWindow : Window
{
    public ModelPickerWindow()
    {
        InitializeComponent();
    }

    public ModelPickerWindow(ComposerViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
