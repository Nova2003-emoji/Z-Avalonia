using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ZCode.Controls.Preview;
using ZCode.Domain.Preview;
using ZCode.ViewModels.Shell;

namespace ZCode.App.Views.Shell;

/// <summary>Right workbench panel: browser-style tab strip, New Tab launcher, and Git/Files/Plans/Workflows/Background/Tool views.</summary>
public partial class RightDrawerView : UserControl
{
    private MainViewModel? _subscribedVm;

    public RightDrawerView()
    {
        InitializeComponent();
        SizeChanged += OnDrawerSizeChanged;
        DataContextChanged += OnDrawerDataContextChanged;
        AttachedToVisualTree += (_, _) => SubscribeViewModel(DataContext as MainViewModel);
        DetachedFromVisualTree += (_, _) => UnsubscribeViewModel();
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void OnDrawerDataContextChanged(object? sender, EventArgs e) =>
        SubscribeViewModel(DataContext as MainViewModel);

    private void SubscribeViewModel(MainViewModel? vm)
    {
        if (ReferenceEquals(_subscribedVm, vm)) return;
        UnsubscribeViewModel();
        if (vm is null) return;
        _subscribedVm = vm;
        vm.OpenRightDrawerTabs.CollectionChanged += OnOpenTabsCollectionChanged;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        ScrollActiveTabIntoView();
    }

    private void UnsubscribeViewModel()
    {
        if (_subscribedVm is null) return;
        _subscribedVm.OpenRightDrawerTabs.CollectionChanged -= OnOpenTabsCollectionChanged;
        _subscribedVm.PropertyChanged -= OnViewModelPropertyChanged;
        _subscribedVm = null;
    }

    private void OnOpenTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        ScrollActiveTabIntoView();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.ActiveFileTab)
            or nameof(MainViewModel.IsFileViewerPanelVisible)
            or nameof(MainViewModel.IsFilesPanelVisible)
            or nameof(MainViewModel.IsGitPanelVisible)
            or nameof(MainViewModel.IsHomePanelVisible)
            or nameof(MainViewModel.IsPlansPanelVisible)
            or nameof(MainViewModel.IsBackgroundPanelVisible)
            or nameof(MainViewModel.IsWorkflowsPanelVisible)
            or nameof(MainViewModel.IsToolPanelVisible)
            or nameof(MainViewModel.IsWebPreviewPanelVisible))
        {
            if (ViewModel is { } vm
                && (!vm.IsFileViewerPanelVisible || vm.ActiveFileTab is not { ShowHtmlPreview: true })
                && !vm.IsWebPreviewPanelVisible)
            {
                HtmlPreviewRuntime.Manager?.Deactivate(null);
            }
            ScrollActiveTabIntoView();
        }
    }

    private void ScrollActiveTabIntoView()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (TabStripItems is null || TabStripScrollViewer is null) return;
            foreach (var border in TabStripItems.GetVisualDescendants().OfType<Border>())
            {
                if (border.Classes.Contains("tabPill") && border.Classes.Contains("active"))
                {
                    border.BringIntoView();
                    break;
                }
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnTabStripPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (TabStripScrollViewer is null) return;
        var delta = e.Delta.X != 0 ? -e.Delta.X : -e.Delta.Y;
        if (Math.Abs(delta) < 0.001) return;
        var maxX = Math.Max(0, TabStripScrollViewer.Extent.Width - TabStripScrollViewer.Viewport.Width);
        if (maxX <= 0) return;
        var nextX = Math.Clamp(TabStripScrollViewer.Offset.X + delta * 48, 0, maxX);
        TabStripScrollViewer.Offset = new Vector(nextX, TabStripScrollViewer.Offset.Y);
        e.Handled = true;
    }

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

    private void OnWebPreviewUrlKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (ViewModel is not { } vm) return;
        e.Handled = true;
        vm.WebPreview.NavigateCommand.Execute(null);
    }

    private void OnOpenHtmlExternalClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.ActiveFileTab is not { CanPreviewHtml: true } tab) return;
        var manager = HtmlPreviewRuntime.Manager;
        if (manager is null) return;

        var doc = new HtmlPreviewDocument(
            tab.WorkspaceRoot,
            tab.RelativePath,
            tab.Content,
            tab.AllowHtmlScripts,
            ViewModel.Layout.IsActualDarkTheme,
            tab.PreviewRevision,
            PreferInMemory: tab.IsDirty);
        _ = manager.OpenInExternalBrowserAsync(doc);
    }

    private void OnFilePreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.S) return;
        if (!(e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
        if (ViewModel is not { } vm) return;
        if (vm.ActiveFileTab is { CanSave: true } tab)
        {
            e.Handled = true;
            tab.SaveCommand.Execute(null);
            return;
        }
        if (!vm.Files.CanSave) return;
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
