using Avalonia.Controls;
using Avalonia.Threading;

namespace ZCode.App.Views;

public partial class SearchWindow : Window
{
    public SearchWindow()
    {
        InitializeComponent();
    }

    public SearchWindow(string initialQuery) : this()
    {
        QueryBox.Text = initialQuery;
        Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            QueryBox.Focus();
            QueryBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    public string? Result { get; private set; }

    private void OnSearch(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var text = QueryBox.Text?.Trim();
        Result = string.IsNullOrEmpty(text) ? null : text;
        Close();
    }

    private void OnCancel(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close();
}
