using Avalonia.Controls;
using Avalonia.Interactivity;
using ZCode.ViewModels.Settings;

namespace ZCode.App.Views;

/// <summary>
/// Independent workspace trust window (hooks bundle review + MCP declaration trust). Never a
/// Flyout: the review rows contain long commands and the window owns its own focus, which keeps
/// CJK IME composition (used to paste a digest) predictable.
/// </summary>
public partial class TrustWindow : Window
{
    public TrustWindow()
    {
        InitializeComponent();
    }

    public TrustWindow(TrustViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private async void OnGrantMcpClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TrustViewModel viewModel) return;
        if (sender is not Button { Tag: McpTrustRowViewModel row }) return;
        await viewModel.SetMcpTrustAsync(row, trusted: true);
    }

    private async void OnRevokeMcpClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TrustViewModel viewModel) return;
        if (sender is not Button { Tag: McpTrustRowViewModel row }) return;
        await viewModel.SetMcpTrustAsync(row, trusted: false);
    }
}
