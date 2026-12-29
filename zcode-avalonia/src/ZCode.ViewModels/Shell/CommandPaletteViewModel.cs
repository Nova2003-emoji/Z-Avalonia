using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// One executable row in the same-window command palette. Rows are plain data + a delegate, so the
/// palette never references Avalonia controls and stays NativeAOT/compiled-binding friendly.
/// </summary>
public sealed class CommandPaletteEntryViewModel
{
    public CommandPaletteEntryViewModel(string title, string subtitle, string group, string shortcut,
        string keywords, Func<Task>? invoke = null)
    {
        Title = title;
        Subtitle = subtitle;
        Group = group;
        Shortcut = shortcut;
        Keywords = keywords;
        Invoke = invoke;
    }

    public string Title { get; }

    public string Subtitle { get; }

    public string Group { get; }

    public string Shortcut { get; }

    public string Keywords { get; }

    /// <summary>Null entries are navigation hints and execute as a no-op.</summary>
    public Func<Task>? Invoke { get; }

    public string GroupLabel => string.IsNullOrEmpty(Group) ? "命令" : Group;

    public string ShortcutLabel => string.IsNullOrEmpty(Shortcut) ? string.Empty : Shortcut;

    public bool HasShortcut => !string.IsNullOrEmpty(Shortcut);

    public bool IsSessionGroup => GroupLabel.Contains("会话", StringComparison.Ordinal) ||
        GroupLabel.Contains("任务", StringComparison.Ordinal);

    public bool IsFileGroup => GroupLabel.Contains("文件", StringComparison.Ordinal) ||
        GroupLabel.Contains("工作区", StringComparison.Ordinal);

    public bool IsSettingsGroup => GroupLabel.Contains("设置", StringComparison.Ordinal) ||
        GroupLabel.Contains("主题", StringComparison.Ordinal);

    public bool IsCommandGroup => !IsSessionGroup && !IsFileGroup && !IsSettingsGroup;

    internal bool Matches(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var haystack = (Title + " " + Subtitle + " " + Group + " " + Keywords).ToLowerInvariant();
        var words = haystack.Split([' ', '/', '-', '_', '·', '、', '(', ')', '+'],
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // Exact contiguous substring match.
            if (haystack.Contains(token, StringComparison.Ordinal)) continue;
            // Strict word-level prefix match only for longer ASCII tokens.
            if (token.Length >= 4 && words.Any(w => w.StartsWith(token, StringComparison.Ordinal))) continue;
            return false;
        }

        return true;
    }

    public override string ToString() => string.IsNullOrWhiteSpace(Title) ? Subtitle : Title;
}

/// <summary>
/// Ctrl+K command center (M7.1). It lives in the main window as a normal overlay control — never a
/// Flyout or OS popup — so Chinese IME composition in the search box behaves exactly like any
/// other TextBox. Filtering is token/subsequence based; Up/Down/Enter are driven by the view.
/// </summary>
public sealed partial class CommandPaletteViewModel : ObservableObject
{
    private readonly List<CommandPaletteEntryViewModel> _staticEntries = [];
    private readonly List<CommandPaletteEntryViewModel> _allEntries = [];
    private bool _suppressFilter;

    public CommandPaletteViewModel()
    {
    }

    public CommandPaletteViewModel(IEnumerable<CommandPaletteEntryViewModel> entries) =>
        SetStaticEntries(entries);

    public ObservableCollection<CommandPaletteEntryViewModel> Items { get; } = [];

    /// <summary>Optional provider for context-sensitive rows (recent projects/sessions).</summary>
    public Func<IEnumerable<CommandPaletteEntryViewModel>>? DynamicEntries { get; set; }

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial CommandPaletteEntryViewModel? SelectedItem { get; set; }

    [ObservableProperty]
    public partial bool HasResults { get; set; }

    [ObservableProperty]
    public partial string EmptyText { get; set; } = "没有匹配的命令";

    [ObservableProperty]
    public partial string ResultSummary { get; set; } = string.Empty;

    /// <summary>Number of rows after the current filter (0 when closed).</summary>
    public int ResultCount => Items.Count;

    public void SetStaticEntries(IEnumerable<CommandPaletteEntryViewModel> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _staticEntries.Clear();
        _staticEntries.AddRange(entries);
        if (IsOpen) Rebuild();
    }

    [RelayCommand]
    public void Open()
    {
        IsOpen = true;
        Query = string.Empty;
        Rebuild();
    }

    [RelayCommand]
    public void Close()
    {
        IsOpen = false;
        Query = string.Empty;
        Items.Clear();
        SelectedItem = null;
        HasResults = false;
        ResultSummary = string.Empty;
    }

    [RelayCommand]
    public void Toggle()
    {
        if (IsOpen) Close();
        else Open();
    }

    /// <summary>Move the highlighted row; the view mirrors it through SelectedItem.</summary>
    public void Move(int delta)
    {
        if (Items.Count == 0) return;
        var index = SelectedItem is null ? (delta > 0 ? -1 : 0) : Items.IndexOf(SelectedItem);
        index = Math.Clamp(index + delta, 0, Items.Count - 1);
        SelectedItem = Items[index];
    }

    /// <summary>Run the highlighted row (or the first row when nothing is highlighted).</summary>
    public async Task ExecuteSelectedAsync()
    {
        var entry = SelectedItem ?? (Items.Count > 0 ? Items[0] : null);
        if (entry is null) return;
        Close();
        if (entry.Invoke is not null)
        {
            await entry.Invoke().ConfigureAwait(true);
        }
    }

    /// <summary>Rebuild static + dynamic rows and re-apply the current query.</summary>
    public void Rebuild()
    {
        _suppressFilter = true;
        try
        {
            _allEntries.Clear();
            _allEntries.AddRange(_staticEntries);
            if (DynamicEntries is not null)
            {
                _allEntries.AddRange(DynamicEntries());
            }
        }
        finally
        {
            _suppressFilter = false;
        }

        ApplyFilter();
    }

    partial void OnQueryChanged(string value)
    {
        if (_suppressFilter) return;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var previous = SelectedItem;
        var filtered = _allEntries.Where(entry => entry.Matches(Query)).ToList();

        _suppressFilter = true;
        try
        {
            Items.Clear();
            foreach (var entry in filtered) Items.Add(entry);
        }
        finally
        {
            _suppressFilter = false;
        }

        SelectedItem = previous is not null && filtered.Contains(previous)
            ? previous
            : filtered.FirstOrDefault();
        HasResults = filtered.Count > 0;
        OnPropertyChanged(nameof(ResultCount));
        ResultSummary = filtered.Count == 0
            ? (string.IsNullOrWhiteSpace(Query) ? "暂无可执行命令" : $"“{Query.Trim()}” 没有匹配项")
            : $"{filtered.Count} 个结果 · ↑↓ 选择 · Enter 执行";
    }
}
