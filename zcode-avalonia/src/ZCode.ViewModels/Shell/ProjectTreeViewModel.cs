using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Shell;

public sealed partial class ProjectTreeViewModel : ObservableObject
{
    private readonly IProjectService? _projects;
    private readonly IRpcLogger _log;
    private bool _suppressSelectionEvent;
    private int _loadSeq;
    private IReadOnlyList<TaskItemViewModel>? _lastTasks;
    private string? _lastSearchQuery;

    [ObservableProperty]
    public partial ProjectViewModel? SelectedProject { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    public ProjectTreeViewModel() => _log = NullRpcLogger.Instance;

    public ProjectTreeViewModel(IProjectService projects, IRpcLogger? logger = null)
    {
        _projects = projects;
        _log = logger ?? NullRpcLogger.Instance;
    }

    public ObservableCollection<ProjectViewModel> Projects { get; } = [];

    public event Action<ProjectViewModel>? ProjectSelected;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_projects is null) return;

        var seq = Interlocked.Increment(ref _loadSeq);
        IsLoading = true;
        Error = null;
        try
        {
            var selectedId = SelectedProject?.Id;
            var uiState = new Dictionary<string, (bool IsExpanded, bool ShowAllTasks)>(StringComparer.Ordinal);
            foreach (var existing in Projects)
            {
                uiState[existing.Id] = (existing.IsExpanded, existing.ShowAllTasks);
            }

            var projects = await _projects.ListAsync(ct);
            if (seq != _loadSeq) return;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var rebuilt = new List<ProjectViewModel>(projects.Count);
            foreach (var project in projects)
            {
                if (!seen.Add(project.Id)) continue;
                var vm = new ProjectViewModel(project, _projects);
                if (uiState.TryGetValue(project.Id, out var state))
                {
                    vm.IsExpanded = state.IsExpanded;
                    vm.ShowAllTasks = state.ShowAllTasks;
                }
                rebuilt.Add(vm);
            }

            Projects.Clear();
            foreach (var vm in rebuilt)
            {
                Projects.Add(vm);
            }

            // `evt.session.index` / `evt.task.index` refresh the tree: keep the user's selection.
            // The shell already refreshes the task list for this refresh, so restoring the same
            // project must not raise ProjectSelected again (it would race the caller's status).
            if (selectedId is not null)
            {
                var previous = Projects.FirstOrDefault(project =>
                    string.Equals(project.Id, selectedId, StringComparison.Ordinal));
                if (previous is not null)
                {
                    _suppressSelectionEvent = true;
                    try
                    {
                        SelectedProject = previous;
                    }
                    finally
                    {
                        _suppressSelectionEvent = false;
                    }
                }
            }

            if (_lastTasks is not null)
            {
                SyncTasks(_lastTasks, _lastSearchQuery);
            }

            foreach (var project in rebuilt)
            {
                if (seq != _loadSeq) return;
                await project.LoadTreeAsync(ct);
            }
        }
        catch (Exception ex)
        {
            // A malformed `project.list` payload used to leave the sidebar silently empty. Keep the
            // error visible to the shell (and in the log) instead of pretending there are no projects.
            if (seq == _loadSeq)
            {
                Error = ex.Message;
            }
            _log.Log(RpcLogLevel.Error, "project.list failed: " + ex.Message, ex);
        }
        finally
        {
            if (seq == _loadSeq)
            {
                IsLoading = false;
            }
        }
    }

    /// <summary>Event-driven refresh: reload projects/trees without dropping the selection.</summary>
    public Task RefreshAsync(CancellationToken ct = default) => LoadAsync(ct);

    partial void OnSelectedProjectChanged(ProjectViewModel? value)
    {
        if (_suppressSelectionEvent) return;
        if (value is not null) ProjectSelected?.Invoke(value);
    }

    /// <summary>Select a project (bindable from the ListBox or callable from the shell).</summary>
    public void Select(ProjectViewModel? project)
    {
        if (project is null) return;
        SelectedProject = project;
    }

    /// <summary>
    /// Groups <paramref name="allTasks"/> into their owning project's <see cref="ProjectViewModel.VisibleTasks"/>.
    /// Any task whose <c>ProjectId</c> is empty or does not match a known project falls back to the
    /// primary/selected project so no session is ever orphaned or hidden.
    /// </summary>
    public void SyncTasks(IEnumerable<TaskItemViewModel> allTasks, string? searchQuery)
    {
        var snapshot = allTasks as IReadOnlyList<TaskItemViewModel> ?? allTasks.ToList();
        _lastTasks = snapshot;
        _lastSearchQuery = searchQuery;
        if (Projects.Count == 0) return;

        var byProject = new Dictionary<string, List<TaskItemViewModel>>(StringComparer.Ordinal);
        foreach (var project in Projects)
        {
            byProject[project.Id] = [];
        }

        var primaryId = (SelectedProject ?? Projects[0]).Id;
        foreach (var task in snapshot)
        {
            var targetId = !string.IsNullOrWhiteSpace(task.ProjectId) && byProject.ContainsKey(task.ProjectId)
                ? task.ProjectId
                : primaryId;
            byProject[targetId].Add(task);
        }

        foreach (var project in Projects)
        {
            project.ApplyTasks(byProject[project.Id], searchQuery);
        }
    }

    [RelayCommand]
    private void CollapseAllProjects()
    {
        var anyExpanded = Projects.Any(p => p.IsExpanded);
        foreach (var project in Projects)
        {
            project.IsExpanded = !anyExpanded;
        }
    }
}

public sealed partial class ProjectViewModel : ObservableObject
{
    private readonly IProjectService? _projects;

    public ProjectViewModel(Project model, IProjectService? projects = null)
    {
        _model = model;
        _projects = projects;
    }

    private Project _model;

    public Project Model
    {
        get => _model;
        private set
        {
            if (!SetProperty(ref _model, value)) return;
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(PrimaryRoot));
            OnPropertyChanged(nameof(UpdatedLabel));
            OnPropertyChanged(nameof(IconLabel));
            OnPropertyChanged(nameof(HasCustomIcon));
        }
    }

    public string Id => Model.Id;

    public string Name => Model.Name;

    public string PrimaryRoot => Model.PrimaryRoot;

    public string UpdatedLabel => Model.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm");

    /// <summary>Custom emoji/built-in icon, or a neutral folder glyph when unset.</summary>
    public string IconLabel => string.IsNullOrWhiteSpace(Model.Icon) ? "▣" : Model.Icon!;

    public bool HasCustomIcon => !string.IsNullOrWhiteSpace(Model.Icon);

    /// <summary>Badge count: number of configured roots for this workspace.</summary>
    public string RootCountLabel => $"{Model.Roots.Count} 根";

    public void ApplyIcon(string? icon)
    {
        if (string.Equals(Model.Icon, icon, StringComparison.Ordinal)) return;
        Model = Model with { Icon = string.IsNullOrWhiteSpace(icon) ? null : icon };
    }

    public const int DefaultVisibleTasks = 5;

    private IReadOnlyList<TaskItemViewModel> _assignedTasks = [];
    private string? _lastSearchQuery;
    private int _totalMatchingTasks;

    public ObservableCollection<ProjectNodeViewModel> Nodes { get; } = [];

    public ObservableCollection<TaskItemViewModel> VisibleTasks { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowAllTasks { get; set; }

    [ObservableProperty]
    public partial bool IsTreeLoaded { get; set; }

    public bool HasMoreTasks => !ShowAllTasks && string.IsNullOrWhiteSpace(_lastSearchQuery) && _totalMatchingTasks > DefaultVisibleTasks;

    public bool HasVisibleTasks => VisibleTasks.Count > 0;

    public string RemainingTasksLabel => $"显示更多 ({Math.Max(0, _totalMatchingTasks - VisibleTasks.Count)})";

    public void SyncTasks(IEnumerable<TaskItemViewModel> allTasks, string? searchQuery)
    {
        var own = allTasks.Where(t => string.Equals(t.ProjectId, Id, StringComparison.Ordinal)).ToList();
        ApplyTasks(own, searchQuery);
    }

    internal void ApplyTasks(IReadOnlyList<TaskItemViewModel> assignedTasks, string? searchQuery)
    {
        _assignedTasks = assignedTasks;
        _lastSearchQuery = searchQuery;

        var q = searchQuery?.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? assignedTasks
            : assignedTasks.Where(t =>
                    t.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || t.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || t.TaskId.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();

        var ordered = filtered
            .OrderByDescending(t => t.IsPinned)
            .ThenByDescending(t => t.Model.UpdatedAt)
            .ToList();

        _totalMatchingTasks = ordered.Count;
        var limit = (ShowAllTasks || !string.IsNullOrEmpty(q)) ? ordered.Count : DefaultVisibleTasks;

        VisibleTasks.Clear();
        for (var i = 0; i < Math.Min(limit, ordered.Count); i++)
        {
            VisibleTasks.Add(ordered[i]);
        }

        OnPropertyChanged(nameof(HasMoreTasks));
        OnPropertyChanged(nameof(HasVisibleTasks));
        OnPropertyChanged(nameof(RemainingTasksLabel));
    }

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void ExpandAllTasks()
    {
        ShowAllTasks = true;
        ApplyTasks(_assignedTasks, _lastSearchQuery);
    }

    public async Task LoadTreeAsync(CancellationToken ct = default)
    {
        if (_projects is null || IsTreeLoaded) return;
        try
        {
            var tree = await _projects.GetTreeAsync(Id, ct);
            Nodes.Clear();
            foreach (var root in tree.Roots) Nodes.Add(ProjectNodeViewModel.From(root));
            IsTreeLoaded = true;
        }
        catch
        {
            // Tree is decorative in M3; the failure is visible through the project list error state.
        }
    }
    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? PrimaryRoot : Name;
}

public sealed class ProjectNodeViewModel
{
    private ProjectNodeViewModel(ProjectNode node)
    {
        Name = node.Name;
        Path = node.Path;
        Kind = node.Kind;
        Children = node.Children.Select(From).ToArray();
    }

    public string Name { get; }

    public string Path { get; }

    public string Kind { get; }

    public IReadOnlyList<ProjectNodeViewModel> Children { get; }

    public bool IsFolder => string.Equals(Kind, "folder", StringComparison.OrdinalIgnoreCase);

    public static ProjectNodeViewModel From(ProjectNode node) => new(node);

    public override string ToString() => Name;
}
