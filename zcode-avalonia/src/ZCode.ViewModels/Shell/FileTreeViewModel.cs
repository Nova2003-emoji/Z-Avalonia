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
    private string? _watchId;
    private bool _loadingPreview;
    private int _disposed;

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

    public bool HasRecentFiles => RecentFiles.Count > 0;

    public bool HasWorkspace => !string.IsNullOrEmpty(_root());

    public bool HasSelection => SelectedFilePath is { Length: > 0 };

    /// <summary>Text save is only safe for a complete, non-binary preview that is not busy.</summary>
    public bool CanSave => !string.IsNullOrEmpty(SelectedFilePath) && !IsBinary && !IsTruncated && !IsBusy;

    /// <summary>Preview TextBox must stay read-only for binary or >256 KB truncated files.</summary>
    public bool IsPreviewReadOnly => IsBinary || IsTruncated;

    partial void OnSelectedFilePathChanged(string? value) => OnPropertyChanged(nameof(CanSave));

    partial void OnIsBinaryChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(IsPreviewReadOnly));
    }

    partial void OnIsTruncatedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(IsPreviewReadOnly));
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
        CurrentPath = string.Empty;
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
            var listed = await _fs.ListAsync(NormalizeRelative(CurrentPath), 1, _root(), ct);
            Entries.Clear();
            foreach (var entry in listed.Entries)
            {
                Entries.Add(new FileEntryViewModel(entry));
            }
            CurrentPath = NormalizeRelative(listed.RelativePath);
            StatusText = $"{Entries.Count} 项"
                         + (listed.Truncated ? "（已截断）" : string.Empty)
                         + $" · {PathLabel}";
            OnPropertyChanged(nameof(PathLabel));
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
            CurrentPath = entry.RelativePath;
            await RefreshAsync();
            return;
        }

        await OpenFileAsync(entry.RelativePath);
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
            CurrentPath = relative;
            await RefreshAsync(ct);
            return;
        }

        IsBusy = true;
        Error = null;
        try
        {
            var read = await _fs.ReadAsync(relative, workspacePath: _root(), ct: ct);
            SelectedEntry = Entries.FirstOrDefault(entry =>
                string.Equals(NormalizeRelative(entry.RelativePath),
                    NormalizeRelative(read.RelativePath), StringComparison.Ordinal));
            SelectedFilePath = NormalizeRelative(read.RelativePath);
            _loadingPreview = true;
            PreviewText = read.Content;
            _loadingPreview = false;
            IsBinary = read.IsBinary;
            IsTruncated = read.Truncated;
            IsDirty = false;
            StatusText = read.IsBinary
                ? $"{SelectedFilePath} · 二进制文件（{read.TotalBytes} 字节）"
                : $"{SelectedFilePath} · {read.TotalBytes} 字节"
                  + (read.Truncated ? "（预览已截断）" : string.Empty);
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(PreviewLabel));
            RecordRecentFile(SelectedFilePath);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "读取文件失败：" + ex.Message;
        }
        finally
        {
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
        OnPropertyChanged(nameof(PreviewLabel));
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
    public FileEntryViewModel(FsEntryDto entry)
    {
        Name = string.IsNullOrEmpty(entry.Name) ? entry.RelativePath : entry.Name;
        Path = entry.Path;
        RelativePath = entry.RelativePath;
        Kind = entry.Kind;
        Size = entry.Size;
        IsSymlink = entry.IsSymlink;
    }

    public string Name { get; }
    public string Path { get; }
    public string RelativePath { get; }
    public string Kind { get; }
    public long Size { get; }
    public bool IsSymlink { get; }

    public bool IsDirectory => string.Equals(Kind, "directory", StringComparison.Ordinal);

    public string Icon => IsDirectory ? "▸" : "·";

    public string SizeLabel => IsDirectory ? string.Empty : FormatSize(Size);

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
