using Avalonia.Controls;
using Avalonia.Interactivity;
using ZCode.ViewModels.Shell;

namespace ZCode.App.Views.Shell;

/// <summary>Right drawer: Git (Changes/Worktrees) / files / plans / background / workflows.</summary>
public partial class RightDrawerView : UserControl
{
    public RightDrawerView() => InitializeComponent();

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void OnGitChangesTabClick(object? sender, RoutedEventArgs e) => SetGitSubTab(changes: true);

    private void OnGitWorktreesTabClick(object? sender, RoutedEventArgs e) => SetGitSubTab(changes: false);

    private void SetGitSubTab(bool changes)
    {
        GitChangesTabBtn.IsChecked = changes;
        GitWorktreesTabBtn.IsChecked = !changes;
        GitChangesPanel.IsVisible = changes;
        GitWorktreesPanel.IsVisible = !changes;
    }

    private async void OnFileEntrySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is not { } viewModel || sender is not ListBox list) return;
        if (list.SelectedItem is not FileEntryViewModel entry) return;
        list.SelectedItem = null;
        await viewModel.Files.OpenAsync(entry);
        viewModel.StatusText = viewModel.Files.StatusText;
    }

    private async void OnSearchResultSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is not { } viewModel || sender is not ListBox list) return;
        if (list.SelectedItem is not FileSearchResultViewModel result) return;
        list.SelectedItem = null;
        await viewModel.Files.OpenFileAsync(result.RelativePath);
        viewModel.StatusText = viewModel.Files.StatusText;
    }
}
