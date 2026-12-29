using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ZCode.ViewModels.Shell;

namespace ZCode.App.Views.Shell;

/// <summary>Right workbench panel: browser-style tab strip, New Tab launcher, and Git/Files/Plans/Workflows/Background/Tool views.</summary>
public partial class RightDrawerView : UserControl
{
    public RightDrawerView()
    {
        InitializeComponent();
        SizeChanged += OnDrawerSizeChanged;
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void OnDrawerSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (HomeLauncherGrid is not null)
        {
            HomeLauncherGrid.Columns = e.NewSize.Width >= 460 ? 2 : 1;
        }
    }

    private void OnTabPillClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        if (sender is Button { Tag: string key })
        {
            vm.SelectRightDrawerTabCommand.Execute(key);
        }
    }

    private void OnTabCloseClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (ViewModel is not { } vm) return;
        if (sender is Button { Tag: string key })
        {
            vm.CloseRightDrawerTabCommand.Execute(key);
        }
    }

    private void OnHomeSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (ViewModel is not { } vm) return;
        e.Handled = true;
        vm.SearchFilesFromDrawerHomeCommand.Execute(null);
    }

    private void OnFilesSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (ViewModel is not { } vm) return;
        e.Handled = true;
        vm.Files.SearchCommand.Execute(null);
    }

    private void OnFilePreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.S) return;
        if (!(e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
        if (ViewModel is not { } vm || !vm.Files.CanSave) return;
        e.Handled = true;
        vm.Files.SaveCommand.Execute(null);
    }

    private void OnRecentFileOpenClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        if (sender is Button { Tag: RecentFileItem item })
        {
            vm.OpenRecentFileFromHomeCommand.Execute(item);
        }
    }

    private void OnRecentFileRemoveClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (ViewModel is not { } vm) return;
        if (sender is Button { Tag: RecentFileItem item })
        {
            vm.Files.RemoveRecentFileCommand.Execute(item);
        }
    }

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
