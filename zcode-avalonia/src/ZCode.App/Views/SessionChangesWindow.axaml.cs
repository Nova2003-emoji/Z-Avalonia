using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ZCode.App.Views;

/// <summary>
/// Independent preview window for file changes and rewind checkpoints. Never a Flyout, so IME
/// composition and modal focus stay correct. With no confirm label it is read-only.
/// </summary>
public partial class SessionChangesWindow : Window
{
    public SessionChangesWindow()
    {
        InitializeComponent();
    }

    public SessionChangesWindow(string title, string message, IEnumerable<string> lines,
        string? confirmLabel = null) : this()
    {
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        LinesList.ItemsSource = lines.ToList();
        if (!string.IsNullOrEmpty(confirmLabel))
        {
            ConfirmButton.Content = confirmLabel;
            ConfirmButton.IsVisible = true;
        }
    }

    public bool Accepted { get; private set; }

    private void OnConfirm(object? sender, RoutedEventArgs e)
    {
        Accepted = true;
        Close(true);
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close(false);

    /// <summary>Await the dialog; read-only windows always return false.</summary>
    public async Task<bool> ShowAsync(Window owner)
    {
        var result = await ShowDialog<bool?>(owner);
        return result == true || Accepted;
    }
}
