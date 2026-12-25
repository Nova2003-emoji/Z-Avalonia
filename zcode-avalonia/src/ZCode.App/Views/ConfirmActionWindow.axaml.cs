using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ZCode.App.Views;

/// <summary>
/// Destructive-action confirmation in its own <see cref="Window"/> (never a Flyout, so IME
/// composition and modal focus stay correct). Callers await <see cref="ShowDialog{TResult}"/>.
/// </summary>
public partial class ConfirmActionWindow : Window
{
    public ConfirmActionWindow()
    {
        InitializeComponent();
    }

    public ConfirmActionWindow(string title, string message, string confirmLabel = "确认") : this()
    {
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmLabel;
    }

    public bool Accepted { get; private set; }

    private void OnConfirm(object? sender, RoutedEventArgs e)
    {
        Accepted = true;
        Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    /// <summary>Await the dialog without depending on a specific result generic.</summary>
    public async Task<bool> ShowAsync(Window owner)
    {
        var result = await ShowDialog<bool?>(owner);
        return result == true || Accepted;
    }
}
