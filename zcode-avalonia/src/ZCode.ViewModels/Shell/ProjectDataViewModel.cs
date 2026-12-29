using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Services;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// Removed-project lifecycle for the sidebar: soft-remove a project, restore it, or permanently
/// purge only its ZCode data. The user's project folder is never deleted; purging while a
/// session is running is refused by hostd and can be retried later.
/// </summary>
public sealed partial class ProjectDataViewModel : ObservableObject
{
    private readonly IProjectService? _projects;
    private readonly IProjectDataService? _data;

    public ProjectDataViewModel(IProjectService? projects = null, IProjectDataService? data = null)
    {
        _projects = projects;
        _data = data;
        StatusText = data is null ? "未连接 hostd（项目数据管理不可用）" : "已移除项目未加载";
    }

    public ObservableCollection<RemovedProjectViewModel> RemovedProjects { get; } = [];

    public bool IsAvailable => _data is not null;

    [ObservableProperty]
    public partial RemovedProjectViewModel? SelectedRemoved { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>Header badge only: the full sentence is rendered once in the status line.</summary>
    public string CountLabel => $"{RemovedProjects.Count} 项";

    public bool ShowStatusText =>
        !string.IsNullOrWhiteSpace(StatusText) &&
        !string.Equals(StatusText, CountLabel, StringComparison.Ordinal);

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(ShowStatusText));

    [RelayCommand]
    public async Task LoadRemovedAsync(CancellationToken ct = default)
    {
        if (_data is null) return;
        IsBusy = true;
        try
        {
            var projects = await _data.ListDeletedAsync(ct);
            RemovedProjects.Clear();
            foreach (var project in projects) RemovedProjects.Add(new RemovedProjectViewModel(project));
            StatusText = CountLabel;
        }
        catch (Exception ex)
        {
            StatusText = "读取已移除项目失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Soft-remove ("移除项目"): never deletes the folder on disk.</summary>
    public async Task<bool> RemoveProjectAsync(string projectId, CancellationToken ct = default)
    {
        if (_projects is null || string.IsNullOrEmpty(projectId)) return false;
        IsBusy = true;
        try
        {
            await _projects.DeleteAsync(projectId, ct);
            await LoadRemovedAsync(ct);
            // The index write is synchronous, but a concurrent sidebar refresh may have reloaded
            // the list from a just-closed snapshot. Treat the row's presence as the success signal
            // instead of assuming the UI selection still points at this project (the Windows E2E
            // failure mode).
            var removed = RemovedProjects.Any(project =>
                string.Equals(project.Id, projectId, StringComparison.Ordinal));
            StatusText = removed
                ? "项目已移除（磁盘文件夹保留）"
                : "项目已移除；已移除列表刷新延迟，请稍后重试刷新";
            return removed;
        }
        catch (Exception ex)
        {
            StatusText = "移除项目失败：" + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RestoreAsync(RemovedProjectViewModel? project, CancellationToken ct = default)
    {
        if (_data is null) return;
        project ??= SelectedRemoved;
        if (project is null) return;
        IsBusy = true;
        try
        {
            await _data.RestoreAsync(project.Id, ct);
            RemovedProjects.Remove(project);
            if (ReferenceEquals(SelectedRemoved, project)) SelectedRemoved = null;
            StatusText = "已恢复 " + project.Name;
        }
        catch (Exception ex)
        {
            StatusText = "恢复项目失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Permanently remove only ZCode session/checkpoint/index data.</summary>
    [RelayCommand]
    public async Task PurgeAsync(RemovedProjectViewModel? project, CancellationToken ct = default)
    {
        if (_data is null) return;
        project ??= SelectedRemoved;
        if (project is null) return;
        IsBusy = true;
        try
        {
            var result = await _data.PurgeDataAsync(project.Id, ct);
            if (result.Skipped || result.RunningSessions > 0)
            {
                StatusText = $"仍有 {result.RunningSessions} 个会话运行中，已保留数据，可稍后重试";
                return;
            }
            if (result.Failed > 0)
            {
                StatusText = $"部分数据删除失败（{result.Failed}），可重试";
                return;
            }
            RemovedProjects.Remove(project);
            if (ReferenceEquals(SelectedRemoved, project)) SelectedRemoved = null;
            StatusText = $"已删除 {project.Name} 的 ZCode 数据（磁盘项目文件夹保留）";
        }
        catch (Exception ex)
        {
            StatusText = "删除项目数据失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed record RemovedProjectViewModel(Project Project)
{
    public string Id => Project.Id;

    public string Name => Project.Name;

    public string PrimaryRoot => Project.PrimaryRoot;

    public string RemovedLabel => Project.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm") + " 移除";

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? PrimaryRoot : Name;
}
