using Avalonia.Controls;
using Avalonia.Interactivity;
using ZCode.ViewModels.Shell;

namespace ZCode.App.Views.Shell;

/// <summary>
/// Left column (M7.1): 4-mode segmented navigation, project rows with icon/open-folder actions,
/// compact task rows, a collapsible group manager and a three-entry footer.
/// </summary>
public partial class SidebarView : UserControl
{
    public SidebarView() => InitializeComponent();

    /// <summary>Raised with the right-clicked project when the remove-project dialog should be scheduled.</summary>
    public event Action<ProjectViewModel>? RemoveProjectRequested;

    /// <summary>Raised with the right-clicked project when the purge-data confirmation should be scheduled.</summary>
    public event Action<ProjectViewModel>? PurgeProjectRequested;

    /// <summary>Raised with the project whose folder should open in the file manager.</summary>
    public event Action<ProjectViewModel>? OpenProjectRequested;

    /// <summary>Raised when the user cycles a project icon.</summary>
    public event Action<ProjectViewModel>? SetProjectIconRequested;

    /// <summary>
    /// Resolve the row's project strictly from the clicked control's DataContext. There is no
    /// "fall back to the currently selected project" path: a mis-resolved context menu must never
    /// remove/purge a different project than the one the user right-clicked.
    /// </summary>
    private static ProjectViewModel? ProjectOf(object? sender) =>
        (sender as Control)?.DataContext as ProjectViewModel;

    private void OnRemoveProjectClick(object? sender, RoutedEventArgs e)
    {
        if (ProjectOf(sender) is { } project) RemoveProjectRequested?.Invoke(project);
    }

    private void OnPurgeProjectClick(object? sender, RoutedEventArgs e)
    {
        if (ProjectOf(sender) is { } project) PurgeProjectRequested?.Invoke(project);
    }

    private void OnOpenProjectClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ProjectViewModel project)
        {
            OpenProjectRequested?.Invoke(project);
        }
    }

    private void OnCycleIconClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ProjectViewModel project)
        {
            SetProjectIconRequested?.Invoke(project);
        }
    }
}
