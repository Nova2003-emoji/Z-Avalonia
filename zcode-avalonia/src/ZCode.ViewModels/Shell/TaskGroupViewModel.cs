using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// Task-group organization (create/rename/reorder/delete/ungroup/move/admit). The view model is
/// a thin projection of <c>task.group.list</c>: every mutation reloads the structure, and hostd
/// also emits <c>evt.task.index</c> so the sidebar refreshes through its normal event path.
/// </summary>
public sealed partial class TaskGroupViewModel : ObservableObject
{
    private readonly ITaskGroupService? _groups;

    public TaskGroupViewModel(ITaskGroupService? groups = null)
    {
        _groups = groups;
        StatusText = groups is null ? "未连接 hostd（任务分组不可用）" : "任务分组未加载";
    }

    public ObservableCollection<TaskGroupRowViewModel> Groups { get; } = [];

    /// <summary>Flat list for the minimal UI: root groups/tasks plus group members.</summary>
    public ObservableCollection<TaskGroupEntryViewModel> Entries { get; } = [];

    public bool IsAvailable => _groups is not null;

    [ObservableProperty]
    private TaskGroupRowViewModel? _selectedGroup;

    [ObservableProperty]
    private TaskGroupEntryViewModel? _selectedEntry;

    [ObservableProperty]
    private string _newGroupTitle = string.Empty;

    [ObservableProperty]
    private string _groupTitle = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    public string CountLabel => $"{Groups.Count} 组 · {Entries.Count} 项";

    [RelayCommand]
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_groups is null) return;
        IsBusy = true;
        try
        {
            var structure = await _groups.ListAsync(ct);
            Apply(structure);
            StatusText = CountLabel;
        }
        catch (Exception ex)
        {
            StatusText = "任务分组加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task CreateGroupAsync(CancellationToken ct = default)
    {
        if (_groups is null || string.IsNullOrWhiteSpace(NewGroupTitle)) return;
        IsBusy = true;
        try
        {
            var saved = await _groups.SaveAsync(new TaskGroupSaveParams { Title = NewGroupTitle.Trim() }, ct);
            NewGroupTitle = string.Empty;
            await LoadAsync(ct);
            SelectedGroup = Groups.FirstOrDefault(group =>
                string.Equals(group.Id, saved.Id, StringComparison.Ordinal));
            StatusText = "已创建分组 " + saved.Title;
        }
        catch (Exception ex)
        {
            StatusText = "创建分组失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RenameGroupAsync(CancellationToken ct = default)
    {
        if (_groups is null || SelectedGroup is null || string.IsNullOrWhiteSpace(GroupTitle)) return;
        IsBusy = true;
        try
        {
            await _groups.SaveAsync(new TaskGroupSaveParams
            {
                Id = SelectedGroup.Id,
                Title = GroupTitle.Trim(),
                Color = SelectedGroup.Color,
            }, ct);
            await LoadAsync(ct);
            StatusText = "分组已重命名";
        }
        catch (Exception ex)
        {
            StatusText = "重命名失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteSelectedGroupAsync(CancellationToken ct = default)
    {
        if (_groups is null || SelectedGroup is null) return;
        IsBusy = true;
        try
        {
            await _groups.DeleteAsync(SelectedGroup.Id, ct);
            SelectedGroup = null;
            await LoadAsync(ct);
            StatusText = "分组已删除（任务保留）";
        }
        catch (Exception ex)
        {
            StatusText = "删除分组失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task UngroupSelectedAsync(CancellationToken ct = default)
    {
        if (_groups is null || SelectedGroup is null) return;
        IsBusy = true;
        try
        {
            await _groups.UngroupAsync(SelectedGroup.Id, ct);
            SelectedGroup = null;
            await LoadAsync(ct);
            StatusText = "已取消分组";
        }
        catch (Exception ex)
        {
            StatusText = "取消分组失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task MoveSelectedTaskAsync(CancellationToken ct = default)
    {
        if (_groups is null || SelectedEntry?.Task is null || SelectedGroup is null) return;
        try
        {
            await _groups.MoveAsync(new TaskGroupMoveParams
            {
                Node = new TaskGroupNodeDto { Type = "task", Task = SelectedEntry.Task },
                SourceGroupId = SelectedEntry.GroupId,
                GroupId = SelectedGroup.Id,
            }, ct);
            await LoadAsync(ct);
            StatusText = "任务已移动到 " + SelectedGroup.Title;
        }
        catch (Exception ex)
        {
            StatusText = "移动任务失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task MoveSelectedTaskToRootAsync(CancellationToken ct = default)
    {
        if (_groups is null || SelectedEntry?.Task is null) return;
        try
        {
            await _groups.MoveAsync(new TaskGroupMoveParams
            {
                Node = new TaskGroupNodeDto { Type = "task", Task = SelectedEntry.Task },
                SourceGroupId = SelectedEntry.GroupId,
                GroupId = null,
            }, ct);
            await LoadAsync(ct);
            StatusText = "任务已移回列表";
        }
        catch (Exception ex)
        {
            StatusText = "移回列表失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public Task MoveSelectedGroupUpAsync(CancellationToken ct = default) => MoveGroupAsync(-1, ct);

    [RelayCommand]
    public Task MoveSelectedGroupDownAsync(CancellationToken ct = default) => MoveGroupAsync(1, ct);

    private async Task MoveGroupAsync(int delta, CancellationToken ct)
    {
        if (_groups is null || SelectedGroup is null) return;
        try
        {
            var keys = Entries.Where(entry => entry.IsRoot).Select(entry => entry.Key).ToList();
            var current = keys.FindIndex(key => string.Equals(key, SelectedGroup.Id, StringComparison.Ordinal));
            var target = current + delta;
            if (current < 0)
            {
                StatusText = "当前分组不在根列表中，无法调整顺序";
                return;
            }
            if (target < 0 || target >= keys.Count)
            {
                // Already at the edge: still report success so a caller is not left with a stale
                // status (Windows E2E exposed this when the created group was already first).
                StatusText = delta < 0 ? "分组顺序已是最前" : "分组顺序已是最后";
                return;
            }
            (keys[current], keys[target]) = (keys[target], keys[current]);
            await _groups.ReorderAsync(new TaskGroupReorderParams { Keys = keys.ToArray() }, ct);
            await LoadAsync(ct);
            StatusText = "分组顺序已更新";
        }
        catch (Exception ex)
        {
            StatusText = "调整顺序失败：" + ex.Message;
        }
    }

    /// <summary>Admit existing tasks into the default groups (system tasks are grouped by hostd).</summary>
    public async Task AdmitAsync(IEnumerable<TaskGroupTaskRefDto> tasks, CancellationToken ct = default)
    {
        if (_groups is null) return;
        var items = tasks.ToArray();
        if (items.Length == 0) return;
        try
        {
            await _groups.AdmitAsync(new TaskGroupAdmitParams { Tasks = items }, ct);
            await LoadAsync(ct);
            StatusText = $"已同步 {items.Length} 个任务";
        }
        catch (Exception ex)
        {
            StatusText = "同步任务失败：" + ex.Message;
        }
    }

    private void Apply(TaskGroupStructureDto structure)
    {
        Groups.Clear();
        Entries.Clear();
        foreach (var group in structure.Groups)
        {
            Groups.Add(new TaskGroupRowViewModel(group,
                structure.Members.Count(member => member.GroupId == group.Id)));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in structure.Order.OrderBy(node => node.SortOrder))
        {
            if (node.Type == "group")
            {
                var group = structure.Groups.FirstOrDefault(candidate => candidate.Id == node.Key);
                if (group is null) continue;
                Entries.Add(TaskGroupEntryViewModel.Group(group, isRoot: true));
                seen.Add("g:" + group.Id);
                foreach (var member in structure.Members.Where(member => member.GroupId == group.Id)
                             .OrderBy(member => member.SortOrder))
                {
                    var key = TaskKey(member.WorkspaceKey, member.TaskId);
                    seen.Add("t:" + key + ":" + member.GroupId);
                    Entries.Add(TaskGroupEntryViewModel.ForTask(member.WorkspaceKey, member.TaskId,
                        group.Id, key, isRoot: false));
                }
            }
            else
            {
                seen.Add("t:" + node.Key);
                var (workspace, taskId) = ParseTaskKey(node.Key);
                Entries.Add(TaskGroupEntryViewModel.ForTask(workspace, taskId, null, node.Key, isRoot: true));
            }
        }

        // Groups without a root-order row (legacy rows) are still visible and reorderable.
        foreach (var group in structure.Groups)
        {
            if (seen.Contains("g:" + group.Id)) continue;
            Entries.Add(TaskGroupEntryViewModel.Group(group, isRoot: true));
            foreach (var member in structure.Members.Where(member => member.GroupId == group.Id)
                         .OrderBy(member => member.SortOrder))
            {
                Entries.Add(TaskGroupEntryViewModel.ForTask(member.WorkspaceKey, member.TaskId, group.Id,
                    TaskKey(member.WorkspaceKey, member.TaskId), isRoot: false));
            }
        }
    }

    private static string TaskKey(string workspace, string taskId) =>
        ZCodeJson.Serialize(new[] { workspace, taskId });

    private static (string Workspace, string TaskId) ParseTaskKey(string key)
    {
        try
        {
            using var document = JsonDocument.Parse(key);
            if (document.RootElement.ValueKind == JsonValueKind.Array &&
                document.RootElement.GetArrayLength() >= 2)
            {
                return (document.RootElement[0].GetString() ?? string.Empty,
                    document.RootElement[1].GetString() ?? string.Empty);
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw key.
        }
        return (string.Empty, key);
    }

    partial void OnSelectedGroupChanged(TaskGroupRowViewModel? value)
    {
        if (value is not null) GroupTitle = value.Title;
    }

    partial void OnSelectedEntryChanged(TaskGroupEntryViewModel? value)
    {
        if (value?.GroupId is { Length: > 0 } groupId)
        {
            SelectedGroup = Groups.FirstOrDefault(group => group.Id == groupId);
        }
    }
}

public sealed record TaskGroupRowViewModel(TaskGroupDto Group, int MemberCount)
{
    public string Id => Group.Id;

    public string Title => Group.Title;

    public string Color => Group.Color;

    public string MemberLabel => $"{MemberCount} 项";
}

/// <summary>One flat row in the minimal group view (root node or group member).</summary>
public sealed record TaskGroupEntryViewModel
{
    private TaskGroupEntryViewModel(bool isGroup, string key, string title, string subtitle,
        string? groupId, TaskGroupTaskRefDto? task, bool isRoot)
    {
        IsGroup = isGroup;
        Key = key;
        Title = title;
        Subtitle = subtitle;
        GroupId = groupId;
        Task = task;
        IsRoot = isRoot;
    }

    public bool IsGroup { get; }

    public string Key { get; }

    public string Title { get; }

    public string Subtitle { get; }

    public string? GroupId { get; }

    public TaskGroupTaskRefDto? Task { get; }

    public bool IsRoot { get; }

    public string KindLabel => IsGroup ? "分组" : "任务";

    public bool CanMove => Task is not null;

    public static TaskGroupEntryViewModel Group(TaskGroupDto group, bool isRoot) =>
        new(true, group.Id, group.Title, group.Color, group.Id, null, isRoot);

    public static TaskGroupEntryViewModel ForTask(string workspace, string taskId, string? groupId,
        string key, bool isRoot) =>
        new(false, key, taskId, workspace, groupId,
            new TaskGroupTaskRefDto { WorkspacePath = workspace, TaskId = taskId }, isRoot);
}
