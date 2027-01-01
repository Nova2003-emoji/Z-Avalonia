using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// Minimal workspace file browser + UTF-8 text preview/save.
/// <para>
/// Directory contents and file bytes always come from hostd (<c>fs.*</c>), which resolves paths
/// inside the workspace and enforces ignore/size/binary rules. A live <c>fs.watch</c> refreshes
/// the current directory when <c>evt.fs.changed</c> arrives (external editors, agent writes).
/// </para>
/// </summary>
public sealed partial class FileTreeViewModel : ObservableObject, IDisposable
{
    private readonly IFsService? _fs;
    private readonly Func<string?> _root;
    private readonly IUiDispatcher _dispatcher;
    private readonly Action<FsChange> _onChanged;
    private readonly Dictionary<string, List<FsEntryDto>> _childrenByDir = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedDirs = new(StringComparer.Ordinal);
    private string? _watchId;
    private string? _loadedRoot;
    private bool _loadingPreview;
    private int _disposed;

    [ObservableProperty]
    public partial OpenFileTabViewModel? ActiveFileTab { get; set; }

    public event Action<OpenFileTabViewModel>? FileTabOpened;

    public event Action<OpenFileTabViewModel>? FileTabDirtyChanged;

    public event Action? WorkspaceFileTabsCleared;

    [ObservableProperty]
    public partial string CurrentPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "文件面板未连接";

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial FileEntryViewModel? SelectedEntry { get; set; }

    [ObservableProperty]
    public partial string? SelectedFilePath { get; set; }

    [ObservableProperty]
    public partial long SelectedFileBytes { get; set; }

    [ObservableProperty]
    public partial bool IsViewingFile { get; set; }

    [ObservableProperty]
    public partial string PreviewText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBinary { get; set; }

    /// <summary>
    /// True when the preview only holds the first 256 KB of a larger file. Saving such a buffer
    /// would truncate the rest of the file on disk, so the save path is disabled.
    /// </summary>
    [ObservableProperty]
    public partial bool IsTruncated { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsDirty { get; set; }

    public FileTreeViewModel(IFsService? fs, Func<string?> root, IUiDispatcher? dispatcher = null)
    {
        _fs = fs;
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        _onChanged = change => _dispatcher.Post(() => OnFsChanged(change));
        if (_fs is not null)
        {
            _fs.Changed += _onChanged;
            StatusText = "文件面板就绪";
        }
    }

    public ObservableCollection<FileEntryViewModel> Entries { get; } = [];

    public ObservableCollection<FileSearchResultViewModel> SearchResults { get; } = [];

    public ObservableCollection<RecentFileItem> RecentFiles { get; } = [];

    public ObservableCollection<OpenFileTabViewModel> OpenFileTabs { get; } = [];

    public bool HasRecentFiles => RecentFiles.Count > 0;

    public bool HasWorkspace => !string.IsNullOrEmpty(_root());

    public string WorkspaceName
    {
        get
        {
            var root = _root();
            if (string.IsNullOrWhiteSpace(root)) return "工作区";
            var trimmed = root.TrimEnd('/', '\\');
            var slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
            return slash >= 0 && slash + 1 < trimmed.Length ? trimmed[(slash + 1)..] : trimmed;
        }
    }

    public bool HasSelection => SelectedFilePath is { Length: > 0 };

    public bool IsShowingDirectory => !IsViewingFile;

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    public bool HasExpandedDirectories => _expandedDirs.Count > 0;

    public string SelectedFileName
    {
        get
        {
            if (SelectedFilePath is not { Length: > 0 } path) return string.Empty;
            var slash = path.LastIndexOf('/');
            return slash >= 0 ? path[(slash + 1)..] : path;
        }
    }

    public string SelectedFileDirectory
    {
        get
        {
            if (SelectedFilePath is not { Length: > 0 } path) return string.Empty;
            var slash = path.LastIndexOf('/');
            return slash > 0 ? path[..slash] : "/";
        }
    }

    public string SelectedFileIconKey => SelectedFilePath is { Length: > 0 } path
        ? FileTypeCatalog.Resolve(SelectedFileName, isDirectory: false, isExpanded: false).IconKey
        : "IconFile";

    public string SelectedFileTypeBadge => SelectedFilePath is { Length: > 0 }
        ? FileTypeCatalog.Resolve(SelectedFileName, isDirectory: false, isExpanded: false).Badge
        : string.Empty;

    public bool HasSelectedFileTypeBadge => !string.IsNullOrEmpty(SelectedFileTypeBadge);

    public string SelectedFileMetaLabel
    {
        get
        {
            if (SelectedFilePath is not { Length: > 0 }) return string.Empty;
            var size = FileEntryViewModel.FormatSize(SelectedFileBytes);
            if (IsBinary) return $"二进制 · {size}";
            var lines = CountLines(PreviewText);
            return $"{size} · {lines} 行" + (IsTruncated ? " · 前 256 KB" : string.Empty);
        }
    }

    /// <summary>Text save is only safe for a complete, non-binary preview that is not busy.</summary>
    public bool CanSave => !string.IsNullOrEmpty(SelectedFilePath) && !IsBinary && !IsTruncated && !IsBusy;

    /// <summary>Preview TextBox must stay read-only for binary or >256 KB truncated files.</summary>
    public bool IsPreviewReadOnly => IsBinary || IsTruncated;

    partial void OnSelectedFilePathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(PreviewLabel));
        OnPropertyChanged(nameof(SelectedFileName));
        OnPropertyChanged(nameof(SelectedFileDirectory));
        OnPropertyChanged(nameof(SelectedFileIconKey));
        OnPropertyChanged(nameof(SelectedFileTypeBadge));
        OnPropertyChanged(nameof(HasSelectedFileTypeBadge));
        OnPropertyChanged(nameof(SelectedFileMetaLabel));
    }

    partial void OnSelectedFileBytesChanged(long value) =>
        OnPropertyChanged(nameof(SelectedFileMetaLabel));

    partial void OnIsViewingFileChanged(bool value) =>
        OnPropertyChanged(nameof(IsShowingDirectory));

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchQuery));
        if (string.IsNullOrWhiteSpace(value) && SearchResults.Count > 0)
        {
            SearchResults.Clear();
            OnPropertyChanged(nameof(SearchLabel));
            OnPropertyChanged(nameof(HasSearchResults));
        }
        RebuildVisibleEntries();
    }

    partial void OnIsBinaryChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(IsPreviewReadOnly));
        OnPropertyChanged(nameof(SelectedFileMetaLabel));
    }

    partial void OnIsTruncatedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(IsPreviewReadOnly));
        OnPropertyChanged(nameof(SelectedFileMetaLabel));
    }

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanSave));

    public string PathLabel => string.IsNullOrEmpty(CurrentPath) ? "/" : "/" + CurrentPath;

    public string PreviewLabel => SelectedFilePath is { Length: > 0 } path
        ? (IsDirty ? $"{path} · 已修改（未保存）" : path)
        : "未选择文件";

    public string SearchLabel => SearchResults.Count == 0
        ? string.Empty
        : $"{SearchResults.Count} 个搜索结果";

    public bool HasSearchResults => SearchResults.Count > 0;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_fs is null)
        {
            StatusText = "本地服务未就绪（无法浏览文件）";
            return;
        }

        var root = _root();
        if (string.IsNullOrWhiteSpace(root))
        {
            StatusText = "请先选择项目";
            return;
        }

        // Switching projects must not keep a poller on the previous root.
        if (_watchId is { Length: > 0 } previous)
        {
            _watchId = null;
            try
            {
                await _fs.UnwatchAsync(previous, ct);
            }
            catch (Exception ex)
            {
                Error = ex.Message;
            }
        }
        var rootChanged = !string.Equals(_loadedRoot, root, StringComparison.OrdinalIgnoreCase);
        _loadedRoot = root;
        if (rootChanged)
        {
            CurrentPath = string.Empty;
            _childrenByDir.Clear();
            _expandedDirs.Clear();
            if (OpenFileTabs.Count > 0)
            {
                OpenFileTabs.Clear();
                ActiveFileTab = null;
                SelectedEntry = null;
                SelectedFilePath = null;
                SelectedFileBytes = 0;
                _loadingPreview = true;
                PreviewText = string.Empty;
                _loadingPreview = false;
                IsBinary = false;
                IsTruncated = false;
                IsDirty = false;
                IsViewingFile = false;
                WorkspaceFileTabsCleared?.Invoke();
            }
        }
        OnPropertyChanged(nameof(HasWorkspace));
        OnPropertyChanged(nameof(WorkspaceName));
        OnPropertyChanged(nameof(HasExpandedDirectories));
        await RefreshAsync(ct);
        await StartWatchAsync(ct);
    }

    [RelayCommand]
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_fs is null) return;
        IsBusy = true;
        Error = null;
        try
        {
            var baseDir = NormalizeRelative(CurrentPath);
            var listed = await _fs.ListAsync(baseDir, 1, _root(), ct);
            CurrentPath = NormalizeRelative(listed.RelativePath);
            _childrenByDir[CurrentPath] = SortEntries(listed.Entries);

            // Keep previously expanded subdirectories fresh when refreshing the tree.
            var staleExpanded = new List<string>();
            foreach (var expandedDir in _expandedDirs.ToArray())
            {
                if (string.Equals(expandedDir, CurrentPath, StringComparison.Ordinal)) continue;
                try
                {
                    var childList = await _fs.ListAsync(expandedDir, 1, _root(), ct);
                    _childrenByDir[expandedDir] = SortEntries(childList.Entries);
                }
                catch
                {
                    staleExpanded.Add(expandedDir);
                }
            }
            foreach (var stale in staleExpanded)
            {
                _expandedDirs.Remove(stale);
                _childrenByDir.Remove(stale);
            }

            RebuildVisibleEntries();
            StatusText = $"{Entries.Count} 项"
                         + (listed.Truncated ? "（已截断）" : string.Empty)
                         + $" · {PathLabel}";
            OnPropertyChanged(nameof(PathLabel));
            OnPropertyChanged(nameof(WorkspaceName));
            OnPropertyChanged(nameof(HasExpandedDirectories));
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "读取目录失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task OpenAsync(FileEntryViewModel? entry)
    {
        if (entry is null) return;
        if (entry.IsDirectory)
        {
            await ToggleDirectoryAsync(entry);
            return;
        }

        await OpenFileAsync(entry.RelativePath);
    }

    [RelayCommand]
    public async Task ToggleDirectoryAsync(FileEntryViewModel? entry, CancellationToken ct = default)
    {
        if (entry is null || !entry.IsDirectory || _fs is null) return;
        var key = NormalizeRelative(entry.RelativePath);
        if (_expandedDirs.Remove(key))
        {
            RebuildVisibleEntries();
            OnPropertyChanged(nameof(HasExpandedDirectories));
            return;
        }

        _expandedDirs.Add(key);
        if (!_childrenByDir.ContainsKey(key))
        {
            IsBusy = true;
            Error = null;
            try
            {
                var listed = await _fs.ListAsync(key, 1, _root(), ct);
                _childrenByDir[key] = SortEntries(listed.Entries);
            }
            catch (Exception ex)
            {
                _expandedDirs.Remove(key);
                Error = ex.Message;
                StatusText = "展开目录失败：" + ex.Message;
            }
            finally
            {
                IsBusy = false;
            }
        }

        RebuildVisibleEntries();
        OnPropertyChanged(nameof(HasExpandedDirectories));
    }

    [RelayCommand]
    public void CollapseAllDirectories()
    {
        if (_expandedDirs.Count == 0) return;
        _expandedDirs.Clear();
        RebuildVisibleEntries();
        OnPropertyChanged(nameof(HasExpandedDirectories));
    }

    [RelayCommand]
    public void CloseFileViewer() => IsViewingFile = false;

    [RelayCommand]
    public void ReopenCurrentFile()
    {
        if (HasSelection) IsViewingFile = true;
    }

    [RelayCommand]
    public void ClearSearch()
    {
        SearchQuery = string.Empty;
        SearchResults.Clear();
        OnPropertyChanged(nameof(SearchLabel));
        OnPropertyChanged(nameof(HasSearchResults));
        RebuildVisibleEntries();
    }

    public async Task OpenFileAsync(string path, CancellationToken ct = default)
    {
        if (_fs is null) return;
        var relative = NormalizeRelative(path);
        if (relative.Length == 0)
        {
            // Empty / "/" / "\" is the workspace root, not a file. The default preview target
            // must clear the preview instead of asking hostd to read a directory.
            SelectedEntry = null;
            SelectedFilePath = null;
            SelectedFileBytes = 0;
            IsViewingFile = false;
            _loadingPreview = true;
            PreviewText = string.Empty;
            _loadingPreview = false;
            IsBinary = false;
            IsTruncated = false;
            IsDirty = false;
            StatusText = "未选择文件";
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(PreviewLabel));
            return;
        }

        var existing = Entries.FirstOrDefault(entry =>
            string.Equals(NormalizeRelative(entry.RelativePath), relative, StringComparison.Ordinal));
        if (existing is { IsDirectory: true })
        {
            await ToggleDirectoryAsync(existing, ct);
            return;
        }

        var openTab = FindOpenFileTab(relative);
        if (openTab is { IsDirty: true })
        {
            ActivateFileTab(openTab);
            RecordRecentFile(openTab.RelativePath);
            StatusText = $"{openTab.RelativePath} · 已修改（未保存）";
            FileTabOpened?.Invoke(openTab);
            return;
        }

        IsBusy = true;
        if (openTab is not null) openTab.IsBusy = true;
        Error = null;
        try
        {
            var read = await _fs.ReadAsync(relative, workspacePath: _root(), ct: ct);
            var normalized = NormalizeRelative(read.RelativePath);
            openTab ??= FindOpenFileTab(normalized);
            if (openTab is null)
            {
                openTab = new OpenFileTabViewModel(this, normalized);
                OpenFileTabs.Add(openTab);
            }

            openTab.ApplyRead(read);
            ActivateFileTab(openTab);
            StatusText = read.IsBinary
                ? $"{SelectedFilePath} · 二进制文件（{read.TotalBytes} 字节）"
                : $"{SelectedFilePath} · {read.TotalBytes} 字节"
                  + (read.Truncated ? "（预览已截断）" : string.Empty);
            RecordRecentFile(SelectedFilePath);
            FileTabOpened?.Invoke(openTab);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            if (openTab is not null) openTab.Error = ex.Message;
            StatusText = "读取文件失败：" + ex.Message;
        }
        finally
        {
            if (openTab is not null) openTab.IsBusy = false;
            IsBusy = false;
        }
    }

    public OpenFileTabViewModel? FindOpenFileTab(string? relativePath)
    {
        var normalized = NormalizeRelative(relativePath);
        if (normalized.Length == 0) return null;
        foreach (var tab in OpenFileTabs)
        {
            if (string.Equals(tab.RelativePath, normalized, StringComparison.Ordinal))
            {
                return tab;
            }
        }
        return null;
    }

    public OpenFileTabViewModel? SelectFileTab(string? relativePath)
    {
        var tab = FindOpenFileTab(relativePath);
        if (tab is null) return null;
        ActivateFileTab(tab);
        return tab;
    }

    public void CloseFileTab(string? relativePath)
    {
        var tab = FindOpenFileTab(relativePath);
        if (tab is null) return;
        OpenFileTabs.Remove(tab);
        if (ReferenceEquals(ActiveFileTab, tab))
        {
            if (OpenFileTabs.Count > 0)
            {
                ActivateFileTab(OpenFileTabs[^1]);
            }
            else
            {
                ActiveFileTab = null;
                SelectedEntry = null;
                SelectedFilePath = null;
                SelectedFileBytes = 0;
                _loadingPreview = true;
                PreviewText = string.Empty;
                _loadingPreview = false;
                IsBinary = false;
                IsTruncated = false;
                IsDirty = false;
                IsViewingFile = false;
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(PreviewLabel));
            }
        }
    }

    public void RefreshLocalizedLabels()
    {
        foreach (var tab in OpenFileTabs)
        {
            tab.RefreshLocalizedLabels();
        }
        OnPropertyChanged(nameof(SelectedFileMetaLabel));
    }

    private void ActivateFileTab(OpenFileTabViewModel tab)
    {
        ActiveFileTab = tab;
        SelectedEntry = Entries.FirstOrDefault(entry =>
            string.Equals(NormalizeRelative(entry.RelativePath), tab.RelativePath, StringComparison.Ordinal));
        SelectedFileBytes = tab.TotalBytes;
        _loadingPreview = true;
        PreviewText = tab.Content;
        _loadingPreview = false;
        IsBinary = tab.IsBinary;
        IsTruncated = tab.IsTruncated;
        IsDirty = tab.IsDirty;
        SelectedFilePath = tab.RelativePath;
        IsViewingFile = true;
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(PreviewLabel));
        OnPropertyChanged(nameof(SelectedFileMetaLabel));
    }

    internal void OnTabContentEdited(OpenFileTabViewModel tab, string text)
    {
        if (!ReferenceEquals(ActiveFileTab, tab)) return;
        _loadingPreview = true;
        PreviewText = text;
        _loadingPreview = false;
        IsDirty = true;
        OnPropertyChanged(nameof(PreviewLabel));
        OnPropertyChanged(nameof(SelectedFileMetaLabel));
    }

    internal string? CurrentWorkspaceRoot => _root();

    internal void NotifyFileTabDirtyChanged(OpenFileTabViewModel tab) => FileTabDirtyChanged?.Invoke(tab);

    public async Task ReloadFileTabAsync(OpenFileTabViewModel tab, CancellationToken ct = default)
    {
        if (_fs is null || tab is null) return;
        IsBusy = true;
        tab.IsBusy = true;
        Error = null;
        try
        {
            var read = await _fs.ReadAsync(tab.RelativePath, workspacePath: _root(), ct: ct);
            tab.ApplyRead(read);
            if (ReferenceEquals(ActiveFileTab, tab))
            {
                ActivateFileTab(tab);
            }
            StatusText = $"已重新加载 {tab.RelativePath} · {read.TotalBytes} 字节";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            tab.Error = ex.Message;
            StatusText = "读取文件失败：" + ex.Message;
        }
        finally
        {
            tab.IsBusy = false;
            IsBusy = false;
        }
    }

    public async Task SaveFileTabAsync(OpenFileTabViewModel tab, CancellationToken ct = default)
    {
        if (_fs is null || tab is null) return;

        // Never let a lossy preview overwrite the real file on disk.
        if (tab.IsBinary)
        {
            StatusText = "二进制文件不支持直接文本保存";
            return;
        }

        if (tab.IsTruncated)
        {
            StatusText = "文件超过 256 KB 仅加载了前部预览，为防截断丢失已禁止直接保存";
            return;
        }

        IsBusy = true;
        tab.IsBusy = true;
        Error = null;
        try
        {
            var written = await _fs.WriteAsync(tab.RelativePath, tab.Content, _root(), ct);
            tab.MarkSaved(written.BytesWritten);
            if (ReferenceEquals(ActiveFileTab, tab))
            {
                SelectedFileBytes = written.BytesWritten;
                IsDirty = false;
                OnPropertyChanged(nameof(PreviewLabel));
                OnPropertyChanged(nameof(SelectedFileMetaLabel));
            }
            await RefreshAsync(ct);
            if (Error is null)
            {
                StatusText = $"已保存 {written.RelativePath} · {written.BytesWritten} 字节";
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            tab.Error = ex.Message;
            StatusText = "保存失败：" + ex.Message;
        }
        finally
        {
            tab.IsBusy = false;
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void RemoveRecentFile(RecentFileItem? item)
    {
        if (item is null) return;
        if (RecentFiles.Remove(item))
        {
            OnPropertyChanged(nameof(HasRecentFiles));
        }
    }

    private void RecordRecentFile(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return;
        var normalized = NormalizeRelative(relativePath);
        if (normalized.Length == 0) return;

        for (var i = RecentFiles.Count - 1; i >= 0; i--)
        {
            if (string.Equals(RecentFiles[i].RelativePath, normalized, StringComparison.OrdinalIgnoreCase))
            {
                RecentFiles.RemoveAt(i);
            }
        }

        var slash = normalized.LastIndexOf('/');
        var fileName = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        var dirHint = slash > 0 ? normalized[..slash] : "/";
        RecentFiles.Insert(0, new RecentFileItem(normalized, fileName, dirHint));
        while (RecentFiles.Count > 8)
        {
            RecentFiles.RemoveAt(RecentFiles.Count - 1);
        }

        OnPropertyChanged(nameof(HasRecentFiles));
    }

    /// <summary>
    /// Workspace-relative spelling used for lookups and RPC: forward slashes, no leading
    /// separator, and the bare root collapsed to <c>""</c>. Keeps a Windows client that sends
    /// <c>docs\file.txt</c> or <c>/README.md</c> aligned with hostd's canonical relative paths.
    /// </summary>
    public static string NormalizeRelative(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var text = path.Trim().Replace('\\', '/');
        text = text.TrimStart('/');
        return text == "." ? string.Empty : text;
    }

    [RelayCommand]
    public async Task SaveAsync(CancellationToken ct = default)
    {
        if (ActiveFileTab is { } active &&
            string.Equals(active.RelativePath, NormalizeRelative(SelectedFilePath), StringComparison.Ordinal))
        {
            if (!string.Equals(active.Content, PreviewText, StringComparison.Ordinal))
            {
                active.SetContentFromOwner(PreviewText, markDirty: false);
            }
            await SaveFileTabAsync(active, ct);
            return;
        }

        if (_fs is null || SelectedFilePath is not { Length: > 0 } path) return;

        // Never let a lossy preview overwrite the real file on disk.
        if (IsBinary)
        {
            StatusText = "二进制文件不支持直接文本保存";
            return;
        }

        if (IsTruncated)
        {
            StatusText = "文件超过 256 KB 仅加载了前部预览，为防截断丢失已禁止直接保存";
            return;
        }

        IsBusy = true;
        Error = null;
        try
        {
            var written = await _fs.WriteAsync(path, PreviewText, _root(), ct);
            IsDirty = false;
            OnPropertyChanged(nameof(PreviewLabel));
            await RefreshAsync(ct);
            if (Error is null)
            {
                StatusText = $"已保存 {written.RelativePath} · {written.BytesWritten} 字节";
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "保存失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task UpAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(CurrentPath))
        {
            await RefreshAsync(ct);
            return;
        }
        var index = CurrentPath.LastIndexOf('/');
        CurrentPath = index > 0 ? CurrentPath[..index] : string.Empty;
        await RefreshAsync(ct);
    }

    [RelayCommand]
    public async Task SearchAsync(CancellationToken ct = default)
    {
        if (_fs is null) return;
        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            SearchResults.Clear();
            OnPropertyChanged(nameof(SearchLabel));
            OnPropertyChanged(nameof(HasSearchResults));
            return;
        }
        IsBusy = true;
        Error = null;
        try
        {
            var result = await _fs.SearchAsync(SearchQuery, "content",
                NormalizeRelative(CurrentPath), 200, workspacePath: _root(), ct: ct);
            SearchResults.Clear();
            foreach (var item in result.Items)
            {
                SearchResults.Add(new FileSearchResultViewModel(item));
            }
            StatusText = result.Truncated
                ? $"搜索“{result.Query}” · {SearchResults.Count} 条（已截断）"
                : $"搜索“{result.Query}” · {SearchResults.Count} 条";
            OnPropertyChanged(nameof(SearchLabel));
            OnPropertyChanged(nameof(HasSearchResults));
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "搜索失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task OpenSearchResultAsync(FileSearchResultViewModel? result)
    {
        if (result is null) return;
        await OpenFileAsync(result.RelativePath);
    }

    partial void OnPreviewTextChanged(string value)
    {
        if (_loadingPreview) return;
        IsDirty = true;
        if (ActiveFileTab is { } active && !string.Equals(active.Content, value, StringComparison.Ordinal))
        {
            active.SetContentFromOwner(value, markDirty: true);
        }
        OnPropertyChanged(nameof(PreviewLabel));
        OnPropertyChanged(nameof(SelectedFileMetaLabel));
    }

    private void RebuildVisibleEntries()
    {
        var filter = SearchQuery.Trim();
        Entries.Clear();
        if (!_childrenByDir.TryGetValue(CurrentPath, out var rootChildren)) return;

        if (filter.Length == 0)
        {
            AppendTreeEntries(rootChildren, depth: 0);
            return;
        }

        AppendFilteredTreeEntries(rootChildren, depth: 0, filter);
    }

    private void AppendTreeEntries(IReadOnlyList<FsEntryDto> items, int depth)
    {
        foreach (var dto in items)
        {
            var rel = NormalizeRelative(dto.RelativePath);
            var isDir = string.Equals(dto.Kind, "directory", StringComparison.Ordinal);
            var expanded = isDir && _expandedDirs.Contains(rel);
            Entries.Add(new FileEntryViewModel(dto, depth, expanded));
            if (expanded && _childrenByDir.TryGetValue(rel, out var children))
            {
                AppendTreeEntries(children, depth + 1);
            }
        }
    }

    private bool AppendFilteredTreeEntries(IReadOnlyList<FsEntryDto> items, int depth, string filter)
    {
        var anyAdded = false;
        foreach (var dto in items)
        {
            var name = string.IsNullOrEmpty(dto.Name) ? dto.RelativePath : dto.Name;
            var rel = NormalizeRelative(dto.RelativePath);
            var isDir = string.Equals(dto.Kind, "directory", StringComparison.Ordinal);
            var selfMatches = name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                              rel.Contains(filter, StringComparison.OrdinalIgnoreCase);

            if (!isDir)
            {
                if (selfMatches)
                {
                    Entries.Add(new FileEntryViewModel(dto, depth, isExpanded: false));
                    anyAdded = true;
                }
                continue;
            }

            var hasLoadedChildren = _childrenByDir.TryGetValue(rel, out var children);
            var insertIndex = Entries.Count;
            var vm = new FileEntryViewModel(dto, depth, isExpanded: hasLoadedChildren);
            Entries.Add(vm);
            var childMatched = hasLoadedChildren && AppendFilteredTreeEntries(children!, depth + 1, filter);
            if (!selfMatches && !childMatched)
            {
                Entries.RemoveAt(insertIndex);
            }
            else
            {
                anyAdded = true;
            }
        }
        return anyAdded;
    }

    private static List<FsEntryDto> SortEntries(IReadOnlyList<FsEntryDto> raw)
    {
        var list = new List<FsEntryDto>(raw);
        list.Sort(static (a, b) =>
        {
            var aDir = string.Equals(a.Kind, "directory", StringComparison.Ordinal);
            var bDir = string.Equals(b.Kind, "directory", StringComparison.Ordinal);
            if (aDir != bDir) return aDir ? -1 : 1;
            return StringComparer.OrdinalIgnoreCase.Compare(
                string.IsNullOrEmpty(a.Name) ? a.RelativePath : a.Name,
                string.IsNullOrEmpty(b.Name) ? b.RelativePath : b.Name);
        });
        return list;
    }

    internal static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var count = 1;
        foreach (var ch in text)
        {
            if (ch == '\n') count++;
        }
        return count;
    }

    private async Task StartWatchAsync(CancellationToken ct)
    {
        if (_fs is null || !string.IsNullOrWhiteSpace(_watchId)) return;
        try
        {
            var watch = await _fs.WatchAsync(recursive: true, workspacePath: _root(), ct: ct);
            _watchId = watch.WatchId;
        }
        catch (Exception ex)
        {
            // Watching is a convenience; browsing still works without it.
            Error = ex.Message;
        }
    }

    private void OnFsChanged(FsChange change)
    {
        var changed = change.ChangedPath ?? change.DirPath;
        if (string.IsNullOrEmpty(changed)) return;
        var prefix = string.IsNullOrEmpty(CurrentPath) ? string.Empty : CurrentPath + "/";
        var relative = changed.Replace('\\', '/');
        if (prefix.Length > 0)
        {
            var index = relative.IndexOf("/" + prefix, StringComparison.Ordinal);
            relative = index >= 0 ? relative[(index + 1)..] : relative;
        }
        var inCurrent = prefix.Length == 0 || relative.StartsWith(prefix, StringComparison.Ordinal);
        if (!inCurrent) return;

        _ = RefreshIfLoadedAsync();
    }

    private async Task RefreshIfLoadedAsync()
    {
        if (IsBusy) return;
        try
        {
            await RefreshAsync();
        }
        catch
        {
            // Refresh already reports into StatusText/Error.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_fs is not null) _fs.Changed -= _onChanged;
        var watchId = _watchId;
        _watchId = null;
        if (_fs is not null && watchId is { Length: > 0 })
        {
            _ = _fs.UnwatchAsync(watchId).ContinueWith(
                _ => { },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }
    }
}

public sealed class FileEntryViewModel
{
    private readonly FileTypeInfo _typeInfo;

    public FileEntryViewModel(FsEntryDto entry, int depth = 0, bool isExpanded = false)
    {
        Name = string.IsNullOrEmpty(entry.Name) ? entry.RelativePath : entry.Name;
        Path = entry.Path;
        RelativePath = entry.RelativePath;
        Kind = entry.Kind;
        Size = entry.Size;
        IsSymlink = entry.IsSymlink;
        Depth = depth;
        IsExpanded = isExpanded;
        _typeInfo = FileTypeCatalog.Resolve(Name, IsDirectory, isExpanded);
    }

    public string Name { get; }
    public string Path { get; }
    public string RelativePath { get; }
    public string Kind { get; }
    public long Size { get; }
    public bool IsSymlink { get; }
    public int Depth { get; }
    public bool IsExpanded { get; }

    public double IndentWidth => Depth * 16.0;

    public bool IsDirectory => string.Equals(Kind, "directory", StringComparison.Ordinal);

    public bool ShowExpandedChevron => IsDirectory && IsExpanded;

    public bool ShowCollapsedChevron => IsDirectory && !IsExpanded;

    public string IconKey => _typeInfo.IconKey;

    public string TypeBadge => _typeInfo.Badge;

    public bool HasTypeBadge => !string.IsNullOrEmpty(TypeBadge);

    public bool IsCodeAccent => _typeInfo.Tone == FileIconTone.Code;

    public bool IsGitAccent => _typeInfo.Tone == FileIconTone.Git;

    public bool IsConfigAccent => _typeInfo.Tone == FileIconTone.Config;

    public bool IsBinaryMuted => _typeInfo.Tone == FileIconTone.Binary;

    public bool IsDefaultIcon => _typeInfo.Tone == FileIconTone.Default;

    public string Icon => IsDirectory ? (IsExpanded ? "▾" : "▸") : "·";

    public string SizeLabel => IsDirectory ? string.Empty : FormatSize(Size);

    public bool HasSizeLabel => !IsDirectory && Size >= 0;

    public string DetailLabel => IsDirectory
        ? (IsSymlink ? "目录 · 链接" : "目录")
        : SizeLabel + (IsSymlink ? " · 链接" : string.Empty);

    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => bytes + " B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.0") + " KB",
        _ => (bytes / (1024.0 * 1024.0)).ToString("0.0") + " MB",
    };
}

internal enum FileIconTone { Default, Code, Git, Config, Binary }

internal readonly record struct FileTypeInfo(string IconKey, string Badge, FileIconTone Tone);

internal static class FileTypeCatalog
{
    public static FileTypeInfo Resolve(string fileName, bool isDirectory, bool isExpanded)
    {
        if (isDirectory)
        {
            var dirLower = fileName.Trim().ToLowerInvariant();
            if (dirLower is ".git" or ".github")
                return new FileTypeInfo(isExpanded ? "IconFolderOpen" : "IconFolder", string.Empty, FileIconTone.Git);
            if (dirLower is "scripts" or "src" or "source" or "packages" or "crates")
                return new FileTypeInfo(isExpanded ? "IconFolderOpen" : "IconFolder", string.Empty, FileIconTone.Code);
            return new FileTypeInfo(isExpanded ? "IconFolderOpen" : "IconFolder", string.Empty, FileIconTone.Default);
        }

        var lower = fileName.Trim().ToLowerInvariant();
        if (lower is ".gitignore" or ".gitattributes" or ".gitmodules" or ".gitconfig")
            return new FileTypeInfo("IconGitBranch", "GIT", FileIconTone.Git);
        if (lower is "license" or "license.txt" or "license.md" or "copying")
            return new FileTypeInfo("IconCopyright", "LIC", FileIconTone.Default);
        if (lower is "notice" or "notice.txt" or "readme" or "changelog")
            return new FileTypeInfo("IconFileText", "TXT", FileIconTone.Default);
        if (lower is "dockerfile" or "makefile" or "justfile")
            return new FileTypeInfo("IconTerminal", "BUILD", FileIconTone.Config);

        var dot = lower.LastIndexOf('.');
        var ext = dot >= 0 && dot + 1 < lower.Length ? lower[(dot + 1)..] : string.Empty;
        return ext switch
        {
            "md" or "markdown" or "mdx" => new FileTypeInfo("IconFileText", "MD", FileIconTone.Code),
            "cs" => new FileTypeInfo("IconFileCode", "C#", FileIconTone.Code),
            "axaml" or "xaml" => new FileTypeInfo("IconFileCode", "XAML", FileIconTone.Code),
            "ts" or "mts" or "cts" => new FileTypeInfo("IconFileCode", "TS", FileIconTone.Code),
            "tsx" => new FileTypeInfo("IconFileCode", "TSX", FileIconTone.Code),
            "js" or "mjs" or "cjs" => new FileTypeInfo("IconFileCode", "JS", FileIconTone.Code),
            "jsx" => new FileTypeInfo("IconFileCode", "JSX", FileIconTone.Code),
            "rs" => new FileTypeInfo("IconFileCode", "RS", FileIconTone.Code),
            "py" => new FileTypeInfo("IconFileCode", "PY", FileIconTone.Code),
            "go" => new FileTypeInfo("IconFileCode", "GO", FileIconTone.Code),
            "java" or "kt" or "swift" or "cpp" or "cc" or "c" or "h" or "hpp" or "sql" or "html" or "css" or "scss" or "vue" or "svelte"
                => new FileTypeInfo("IconFileCode", ext.ToUpperInvariant(), FileIconTone.Code),
            "json" or "jsonc" => new FileTypeInfo("IconFileJson", "JSON", FileIconTone.Config),
            "yml" or "yaml" => new FileTypeInfo("IconFileJson", "YAML", FileIconTone.Config),
            "toml" => new FileTypeInfo("IconFileJson", "TOML", FileIconTone.Config),
            "xml" or "csproj" or "props" or "targets" or "sln" or "slnx" or "config" or "ini" or "env" or "flag"
                => new FileTypeInfo("IconFileJson", ext.ToUpperInvariant(), FileIconTone.Config),
            "sh" or "bash" or "zsh" or "ps1" or "bat" or "cmd"
                => new FileTypeInfo("IconTerminal", ext.ToUpperInvariant(), FileIconTone.Config),
            "png" or "jpg" or "jpeg" or "webp" or "svg" or "ico" or "gif" or "bmp"
                => new FileTypeInfo("IconImage", ext.ToUpperInvariant(), FileIconTone.Code),
            "csv" or "tsv" or "xlsx" or "xls"
                => new FileTypeInfo("IconTable", ext.ToUpperInvariant(), FileIconTone.Config),
            "dll" or "exe" or "so" or "dylib" or "pdb" or "wasm" or "bin" or "lib" or "a" or "o"
                => new FileTypeInfo("IconBox", ext.ToUpperInvariant(), FileIconTone.Binary),
            "zip" or "tar" or "gz" or "tgz" or "7z" or "rar" or "nupkg"
                => new FileTypeInfo("IconFileArchive", ext.ToUpperInvariant(), FileIconTone.Binary),
            "txt" or "log" => new FileTypeInfo("IconFileText", ext.ToUpperInvariant(), FileIconTone.Default),
            "" => new FileTypeInfo("IconFile", string.Empty, FileIconTone.Default),
            _ => new FileTypeInfo("IconFile", ext.Length <= 5 ? ext.ToUpperInvariant() : string.Empty, FileIconTone.Default),
        };
    }
}

public sealed class FileSearchResultViewModel
{
    public FileSearchResultViewModel(FsSearchItemDto item)
    {
        Path = item.Path;
        RelativePath = item.RelativePath;
        Line = item.Line;
        Preview = item.Preview;
    }

    public string Path { get; }
    public string RelativePath { get; }
    public long? Line { get; }
    public string Preview { get; }

    public string LocationLabel => Line is { } line ? $"{RelativePath}:{line}" : RelativePath;
}

public sealed record RecentFileItem(string RelativePath, string FileName, string DirectoryHint);
