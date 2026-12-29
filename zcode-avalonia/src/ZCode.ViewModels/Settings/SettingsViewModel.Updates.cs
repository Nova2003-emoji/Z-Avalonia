using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ZCode.ViewModels.Settings;

public sealed partial class SettingsViewModel
{
    public string AppVersionLabel => "v" + AppUpdateChecker.GetCurrentVersion().TrimStart('v', 'V');

    [ObservableProperty]
    public partial string UpdateCheckStatus { get; set; } = "点击右侧按钮手动检查 GitHub Releases 最新版本（不自动联网）";

    [ObservableProperty]
    public partial bool IsCheckingUpdates { get; set; }

    [ObservableProperty]
    public partial bool HasAvailableUpdate { get; set; }

    [ObservableProperty]
    public partial string? LatestReleaseUrl { get; set; }

    [RelayCommand]
    public async Task CheckForUpdatesAsync(CancellationToken ct = default)
    {
        if (IsCheckingUpdates) return;
        IsCheckingUpdates = true;
        UpdateCheckStatus = "正在检查最新版本…";
        try
        {
            var result = await AppUpdateChecker.CheckLatestReleaseAsync(ct: ct);
            UpdateCheckStatus = result.Message;
            HasAvailableUpdate = result.HasUpdate;
            LatestReleaseUrl = result.ReleaseUrl;
        }
        catch (OperationCanceledException)
        {
            UpdateCheckStatus = "已取消检查更新";
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    [RelayCommand]
    public async Task OpenLatestReleaseAsync()
    {
        var url = LatestReleaseUrl;
        if (!AppUpdateChecker.IsTrustedReleaseUrl(url))
            return;

        if (OpenBrowser is not null)
        {
            try
            {
                await OpenBrowser(url!);
            }
            catch (Exception ex)
            {
                UpdateCheckStatus = "打开下载页失败：" + ex.Message;
            }
        }
    }
}
