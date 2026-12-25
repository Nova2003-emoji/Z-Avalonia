using Avalonia.Controls;
using Avalonia.Interactivity;
using ZCode.ViewModels.Settings;

namespace ZCode.App.Views.Shell;

/// <summary>Full two-level settings surface embedded inside <see cref="MainWindow"/> or hosted by <see cref="SettingsWindow"/>.</summary>
public partial class SettingsView : UserControl
{
    /// <summary>Raised when the user clicks the top-left Back to Chat button.</summary>
    public event EventHandler? CloseRequested;

    public SettingsView()
    {
        InitializeComponent();
    }

    private void OnBackToChatClick(object? sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);

    private async void OnSaveNotificationClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel)
        {
            await viewModel.SaveNotificationSettingAsync();
        }
    }

    private async void OnPurgeProjectClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel { ProjectData: { } projectData }) return;
        var removed = projectData.SelectedRemoved;
        if (removed is null) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;
        var dialog = new ConfirmActionWindow(
            "删除项目数据",
            $"永久删除「{removed.Name}」的 ZCode 会话、checkpoint 与索引数据？\n" +
            "磁盘上的用户项目文件夹绝对不会被删除；有会话运行时会保留数据供稍后重试。",
            "删除数据");
        if (!await dialog.ShowAsync(owner)) return;
        await projectData.PurgeAsync(removed);
    }
}
