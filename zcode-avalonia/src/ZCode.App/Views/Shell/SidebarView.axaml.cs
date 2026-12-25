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

    /// <summary>Raised when the (destructive) remove-project dialog should be scheduled.</summary>
    public event EventHandler? RemoveProjectRequested;

    /// <summary>Raised when the purge-data confirmation dialog should be scheduled.</summary>
    public event EventHandler? PurgeProjectRequested;

    /// <summary>Raised with the project whose folder should open in the file manager.</summary>
    public event Action<ProjectViewModel>? OpenProjectRequested;

    /// <summary>Raised when the user cycles a project icon.</summary>
    public event Action<ProjectViewModel>? SetProjectIconRequested;

    private void OnRemoveProjectClick(object? sender, RoutedEventArgs e) =>
        RemoveProjectRequested?.Invoke(this, EventArgs.Empty);

    private void OnPurgeProjectClick(object? sender, RoutedEventArgs e) =>
        PurgeProjectRequested?.Invoke(this, EventArgs.Empty);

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
