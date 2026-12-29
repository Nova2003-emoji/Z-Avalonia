using Avalonia.Controls;
using Avalonia.Interactivity;
using ZCode.ViewModels.Settings;

namespace ZCode.App.Views.Shell;

/// <summary>Full two-level settings surface embedded inline inside <see cref="MainWindow"/>.</summary>
public partial class SettingsView : UserControl
{
    private bool _closing;
    private int _purgeInFlight;

    /// <summary>Raised when the user clicks the top-left Back to Chat button.</summary>
    public event EventHandler? CloseRequested;

    public SettingsView()
    {
        InitializeComponent();
        DetachedFromVisualTree += (_, _) => _closing = true;
        AttachedToVisualTree += (_, _) => _closing = false;
    }

    private void OnBackToChatClick(object? sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);

    private async void OnSaveNotificationClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is SettingsViewModel viewModel)
            {
                await viewModel.SaveNotificationSettingAsync();
            }
        }
        catch (Exception ex)
        {
            if (DataContext is SettingsViewModel vm) vm.NotificationStatusText = "保存通知设置失败：" + ex.Message;
        }
    }

    private async void OnPurgeProjectClick(object? sender, RoutedEventArgs e)
    {
        // Re-entrancy / visibility guards: a detached settings page or an in-flight confirm modal
        // must never open a second "delete data" dialog (double click would purge twice).
        if (_closing || !IsVisible) return;
        if (Interlocked.CompareExchange(ref _purgeInFlight, 1, 0) != 0) return;

        try
        {
            if (DataContext is not SettingsViewModel { ProjectData: { } projectData } settings) return;
            var removed = projectData.SelectedRemoved;
            if (removed is null) return;
            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner is null) return;

            var dialog = new ConfirmActionWindow(
                "删除项目数据",
                $"永久删除「{removed.Name}」的 ZCode 会话、checkpoint 与索引数据？\n" +
                "磁盘上的用户项目文件夹绝对不会被删除；有会话运行时会保留数据供稍后重试。",
                "删除数据");
            bool confirmed;
            try
            {
                confirmed = await dialog.ShowAsync(owner);
            }
            catch (InvalidOperationException)
            {
                confirmed = false;
            }

            if (!confirmed || _closing) return;
            await projectData.PurgeAsync(removed);
        }
        catch (Exception ex)
        {
            if (DataContext is SettingsViewModel { ProjectData: { } data })
                data.StatusText = "删除项目数据失败：" + ex.Message;
        }
        finally
        {
            Interlocked.Exchange(ref _purgeInFlight, 0);
        }
    }
}
