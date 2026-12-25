using Avalonia.Controls;
using Avalonia.Threading;

namespace ZCode.App.Views;

public partial class RenameSessionWindow : Window
{
    public RenameSessionWindow()
    {
        InitializeComponent();
    }

    public RenameSessionWindow(string currentTitle) : this()
    {
        TitleBox.Text = currentTitle;
        Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            TitleBox.Focus();
            TitleBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    /// <summary>New title, or null when cancelled.</summary>
    public string? Result { get; private set; }

    private void OnOk(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var text = TitleBox.Text?.Trim();
        Result = string.IsNullOrEmpty(text) ? null : text;
        Close();
    }

    private void OnCancel(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close();
}
