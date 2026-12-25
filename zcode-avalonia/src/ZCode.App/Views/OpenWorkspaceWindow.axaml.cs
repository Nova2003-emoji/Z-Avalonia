using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ZCode.App.Views;

/// <summary>
/// Independent confirmation window for <c>zcode://workspace/open</c> deep links (never a Flyout:
/// the IME rule applies to every shell window). The path has already been validated by
/// <see cref="ZCode.Services.DeepLinks.DeepLinkParser"/>.
/// </summary>
public partial class OpenWorkspaceWindow : Window
{
    public OpenWorkspaceWindow()
    {
        InitializeComponent();
    }

    public OpenWorkspaceWindow(string path) : this()
    {
        PathText.Text = path;
    }

    public bool Accepted { get; private set; }

    private void OnAccept(object? sender, RoutedEventArgs e)
    {
        Accepted = true;
        Close();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
