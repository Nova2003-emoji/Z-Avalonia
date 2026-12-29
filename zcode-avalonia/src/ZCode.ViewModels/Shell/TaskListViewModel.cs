using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Services;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// Cursor-paged task list (contract: <c>task.list</c> never returns everything at once).
/// <para>
/// <c>evt.task.index</c> / <c>evt.session.index</c> drive <see cref="RefreshAsync"/>: the resident
/// pages are re-read and reconciled in place, so creating/renaming/archiving/deleting a session
/// or moving a task group needs no manual reload.
/// </para>
/// </summary>
public sealed partial class TaskListViewModel : ObservableObject
{
    private const int MaxRefreshPages = 20;

    private readonly ITaskService? _tasks;
    private string? _cursor;
    private string? _projectId;
    private long _revision;
    private int _pagesLoaded;
    private int _loadSeq;
    private HashSet<string> _pinnedIds = new(StringComparer.Ordinal);
    private HashSet<string> _unreadIds = new(StringComparer.Ordinal);

    public event Action<TaskItemViewModel>? PinToggleRequested;

    public event Action? ItemsChanged;

    public TaskListViewModel()
    {
    }

    public TaskListViewModel(ITaskService tasks) => _tasks = tasks;

    public ObservableCollection<TaskItemViewModel> Items { get; } = [];

    public ObservableCollection<TaskItemViewModel> FilteredItems { get; } = [];

    public ObservableCollection<TaskItemViewModel> PinnedItems { get; } = [];

    public ObservableCollection<TaskItemViewModel> TimelineItems { get; } = [];

    public ObservableCollection<TaskItemViewModel> UnreadItems { get; } = [];

    private string? _activeTaskId;

    [ObservableProperty]
    public partial TaskItemViewModel? SelectedTask { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    public int PageSize { get; init; } = 50;

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    public string CountLabel => HasSearchQuery
        ? $"{FilteredItems.Count}/{Items.Count} 项"
        : $"{Items.Count} 项";

    public bool HasFilteredItems => FilteredItems.Count > 0;
    public bool IsFilteredEmpty => FilteredItems.Count == 0;
    public string EmptyStateText => HasSearchQuery ? "没有匹配的会话。" : "暂无会话，点击上方「新建会话」开始。";
    public bool HasPinnedItems => PinnedItems.Count > 0;
    public bool IsPinnedEmpty => PinnedItems.Count == 0;
    public bool HasTimelineItems => TimelineItems.Count > 0;
    public bool IsTimelineEmpty => TimelineItems.Count == 0;
    public bool HasUnreadItems => UnreadItems.Count > 0;
    public bool IsUnreadEmpty => UnreadItems.Count == 0;

    public string? ActiveTaskId => _activeTaskId;

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchQuery));
        OnPropertyChanged(nameof(EmptyStateText));
        RebuildFilteredViews();
    }

    [RelayCommand]
    private void ClearSearch() => SearchQuery = string.Empty;

    public void SetActiveTask(string? taskId)
    {
        _activeTaskId = taskId;
        foreach (var item in Items)
        {
            item.SetActive(!string.IsNullOrEmpty(taskId) &&
                           string.Equals(item.TaskId, taskId, StringComparison.Ordinal));
        }
    }

    public void RemoveLocal(string taskId)
    {
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (string.Equals(Items[i].TaskId, taskId, StringComparison.Ordinal))
            {
                Items.RemoveAt(i);
            }
        }
        _pinnedIds.Remove(taskId);
        _unreadIds.Remove(taskId);
        if (string.Equals(SelectedTask?.TaskId, taskId, StringComparison.Ordinal))
        {
            SelectedTask = null;
        }
        OnPropertyChanged(nameof(CountLabel));
        RebuildFilteredViews();
    }

    public string? ProjectId => _projectId;

    [RelayCommand]
    private void TogglePin(TaskItemViewModel? task)
    {
        if (task is null) return;
        var next = !task.IsPinned;
        if (next) _pinnedIds.Add(task.TaskId);
        else _pinnedIds.Remove(task.TaskId);
        task.SetLocalPinned(next);
        RebuildFilteredViews();
        PinToggleRequested?.Invoke(task);
    }

    public void ApplyPinnedIds(IReadOnlyCollection<string> pinnedIds)
    {
        _pinnedIds = new HashSet<string>(pinnedIds, StringComparer.Ordinal);
        foreach (var item in Items)
        {
            item.SetLocalPinned(_pinnedIds.Contains(item.TaskId));
        }
        RebuildFilteredViews();
    }

    public void SetUnread(string taskId, bool unread)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        var changed = unread ? _unreadIds.Add(taskId) : _unreadIds.Remove(taskId);
        foreach (var item in Items)
        {
            if (string.Equals(item.TaskId, taskId, StringComparison.Ordinal))
            {
                item.SetLocalUnread(unread);
            }
        }
        if (changed) RebuildFilteredViews();
    }

    private bool MatchesSearch(TaskItemViewModel task)
    {
        if (string.IsNullOrWhiteSpace(SearchQuery)) return true;
        var q = SearchQuery.Trim();
        return task.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
               || task.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase)
               || task.TaskId.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    public void RebuildFilteredViews()
    {
        var matching = Items.Where(MatchesSearch).ToList();
        SyncFiltered(FilteredItems, matching);
        SyncFiltered(PinnedItems, matching.Where(t => t.IsPinned)
            .OrderByDescending(t => t.Model.UpdatedAt).ToList());
        SyncFiltered(TimelineItems, matching
            .OrderByDescending(t => t.Model.UpdatedAt).ToList());
        SyncFiltered(UnreadItems, matching.Where(t => t.IsUnread)
            .OrderByDescending(t => t.Model.UpdatedAt).ToList());
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(HasFilteredItems));
        OnPropertyChanged(nameof(IsFilteredEmpty));
        OnPropertyChanged(nameof(HasPinnedItems));
        OnPropertyChanged(nameof(IsPinnedEmpty));
        OnPropertyChanged(nameof(HasTimelineItems));
        OnPropertyChanged(nameof(IsTimelineEmpty));
        OnPropertyChanged(nameof(HasUnreadItems));
        OnPropertyChanged(nameof(IsUnreadEmpty));
        ItemsChanged?.Invoke();
    }

    private static void SyncFiltered(ObservableCollection<TaskItemViewModel> target,
        IReadOnlyList<TaskItemViewModel> desired)
    {
        if (target.Count == desired.Count)
        {
            var same = true;
            for (var i = 0; i < desired.Count; i++)
            {
                if (!ReferenceEquals(target[i], desired[i])) { same = false; break; }
            }
            if (same) return;
        }
        target.Clear();
        foreach (var item in desired) target.Add(item);
    }

    public async Task LoadAsync(string? projectId, CancellationToken ct = default)
    {
        if (_tasks is null) return;

        var seq = Interlocked.Increment(ref _loadSeq);
        _projectId = projectId;
        _cursor = null;
        _pagesLoaded = 0;
        Items.Clear();
        RebuildFilteredViews();
        HasMore = true;
        await LoadPageAsync(ct, seq);
    }

    public async Task LoadMoreAsync(CancellationToken ct = default)
    {
        if (!HasMore || IsLoading) return;
        var seq = _loadSeq;
        await LoadPageAsync(ct, seq);
    }

    /// <summary>Sidebar "load more" button glue (no view code-behind).</summary>
    [RelayCommand]
    private async Task LoadMore() => await LoadMoreAsync();

    private async Task LoadPageAsync(CancellationToken ct, int? expectedSeq = null)
    {
        if (_tasks is null) return;

        var seq = expectedSeq ?? Interlocked.Increment(ref _loadSeq);
        IsLoading = true;
        Error = null;
        try
        {
            var page = await _tasks.ListAsync(_projectId, _cursor, PageSize, ct);
            if (seq != _loadSeq) return;
            foreach (var task in page.Items)
            {
                if (Items.Any(existing => string.Equals(existing.TaskId, task.TaskId, StringComparison.Ordinal)))
                    continue;
                var vm = new TaskItemViewModel(task);
                vm.SetLocalPinned(task.Pinned || _pinnedIds.Contains(task.TaskId));
                vm.SetLocalUnread(_unreadIds.Contains(task.TaskId));
                Items.Add(vm);
            }
            _cursor = page.NextCursor;
            _revision = page.Revision;
            _pagesLoaded++;
            HasMore = !string.IsNullOrEmpty(_cursor);
            RebuildFilteredViews();
            OnPropertyChanged(nameof(CountLabel));
        }
        catch (Exception ex)
        {
            if (seq == _loadSeq)
            {
                Error = ex.Message;
                HasMore = false;
            }
        }
        finally
        {
            if (seq == _loadSeq)
            {
                IsLoading = false;
            }
        }
    }

    /// <summary>
    /// Re-read the pages already on screen and reconcile by task id. Falls back to a full reload
    /// when the first page is empty (the sidebar was never opened).
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_tasks is null || _projectId is null) return;
        if (IsLoading) return;

        var seq = Interlocked.Increment(ref _loadSeq);
        IsLoading = true;
        Error = null;
        try
        {
            var models = new List<TaskItem>();
            string? cursor = null;
            int pages = 0;
            int target = Math.Max(1, _pagesLoaded);
            do
            {
                var page = await _tasks.ListAsync(_projectId, cursor, PageSize, ct);
                if (seq != _loadSeq) return;
                models.AddRange(page.Items);
                cursor = page.NextCursor;
                _revision = page.Revision;
                pages++;
            } while (!string.IsNullOrEmpty(cursor) && pages < target && pages < MaxRefreshPages);

            Reconcile(models);
            _cursor = cursor;
            _pagesLoaded = pages;
            HasMore = !string.IsNullOrEmpty(cursor);
            RebuildFilteredViews();
            OnPropertyChanged(nameof(CountLabel));
        }
        catch (Exception ex)
        {
            if (seq == _loadSeq)
            {
                Error = ex.Message;
            }
        }
        finally
        {
            if (seq == _loadSeq)
            {
                IsLoading = false;
            }
        }
    }

    /// <summary>Apply <c>evt.session.title</c> to the matching task row (session id == task id).</summary>
    public void ApplyTitle(string taskId, string title)
    {
        var item = Items.FirstOrDefault(candidate =>
            string.Equals(candidate.TaskId, taskId, StringComparison.Ordinal));
        item?.UpdateTitle(title);
    }

    private void Reconcile(IReadOnlyList<TaskItem> models)
    {
        var existing = Items.ToDictionary(item => item.TaskId, StringComparer.Ordinal);
        var ordered = new List<TaskItemViewModel>(models.Count);
        foreach (var model in models)
        {
            if (existing.Remove(model.TaskId, out var viewModel))
            {
                viewModel.Update(model);
                ordered.Add(viewModel);
            }
            else
            {
                ordered.Add(new TaskItemViewModel(model));
            }
        }

        Items.Clear();
        foreach (var item in ordered)
        {
            item.SetLocalPinned(_pinnedIds.Contains(item.TaskId) || item.Model.Pinned);
            item.SetLocalUnread(_unreadIds.Contains(item.TaskId));
            item.SetActive(!string.IsNullOrEmpty(_activeTaskId) &&
                           string.Equals(item.TaskId, _activeTaskId, StringComparison.Ordinal));
            Items.Add(item);
        }
        RebuildFilteredViews();
    }
}

public sealed partial class TaskItemViewModel : ObservableObject
{
    public TaskItemViewModel(TaskItem model) => Model = model;

    [ObservableProperty]
    public partial TaskItem Model { get; set; }

    public string TaskId => Model.TaskId;

    public string Title => Model.Title;

    public string DisplayTitle => IsPlaceholderTitle(Model.Title, Model.TaskId) ? "新会话" : Model.Title;

    public static bool IsPlaceholderTitle(string? title, string? taskId) =>
        string.IsNullOrWhiteSpace(title)
        || string.Equals(title, taskId, StringComparison.Ordinal)
        || title.StartsWith("sess_", StringComparison.Ordinal);

    public string ProjectId => Model.ProjectId;

    public string Phase => Model.Phase;

    public string PhaseLabel => Model.Phase switch
    {
        "running" => "进行中",
        "done" => "已完成",
        "blocked" => "受阻",
        _ => "待开始",
    };

    public string OutcomeLabel => Model.LastOutcome ?? "—";

    private bool _localPinned;
    private bool _localUnread;
    private bool _isActive;

    public bool IsPinned => Model.Pinned || _localPinned;

    public bool IsUnread => _localUnread;

    public bool IsActive => _isActive;

    public void SetActive(bool active)
    {
        if (_isActive == active) return;
        _isActive = active;
        OnPropertyChanged(nameof(IsActive));
    }

    public string PinGlyph => IsPinned ? "📌" : "☆";

    public string PinTooltip => IsPinned ? "取消固定" : "固定到顶部";

    public void SetLocalPinned(bool pinned)
    {
        if (_localPinned == pinned && Model.Pinned == pinned) return;
        _localPinned = pinned;
        if (Model.Pinned != pinned) Model = Model with { Pinned = pinned };
        OnPropertyChanged(nameof(IsPinned));
        OnPropertyChanged(nameof(PinGlyph));
        OnPropertyChanged(nameof(PinTooltip));
    }

    public void SetLocalUnread(bool unread)
    {
        if (_localUnread == unread) return;
        _localUnread = unread;
        OnPropertyChanged(nameof(IsUnread));
    }

    public bool IsRunning => string.Equals(Model.Phase, "running", StringComparison.Ordinal);

    public bool IsDone => string.Equals(Model.Phase, "done", StringComparison.Ordinal);

    public bool IsBlocked => string.Equals(Model.Phase, "blocked", StringComparison.Ordinal);

    public bool IsIdle => !IsRunning && !IsDone && !IsBlocked;

    public string UpdatedLabel => Model.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm");

    public string RelativeTimeLabel => FormatRelativeTime(Model.UpdatedAt, DateTimeOffset.UtcNow);

    public static string FormatRelativeTime(DateTimeOffset updatedAt, DateTimeOffset now)
    {
        var diff = now - updatedAt;
        if (diff.TotalSeconds < 60) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}分钟";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}小时";
        if (diff.TotalDays < 30) return $"{(int)diff.TotalDays}天";
        return updatedAt.ToLocalTime().ToString("MM-dd");
    }

    public void Update(TaskItem model)
    {
        if (Equals(Model, model)) return;
        Model = model;
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(ProjectId));
        OnPropertyChanged(nameof(Phase));
        OnPropertyChanged(nameof(PhaseLabel));
        OnPropertyChanged(nameof(OutcomeLabel));
        OnPropertyChanged(nameof(IsPinned));
        OnPropertyChanged(nameof(IsUnread));
        OnPropertyChanged(nameof(PinGlyph));
        OnPropertyChanged(nameof(PinTooltip));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(IsBlocked));
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(UpdatedLabel));
        OnPropertyChanged(nameof(RelativeTimeLabel));
    }

    public void UpdateTitle(string title)
    {
        if (string.Equals(Model.Title, title, StringComparison.Ordinal)) return;
        Model = Model with { Title = title };
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(DisplayTitle));
    }

    public override string ToString() => DisplayTitle;
}
