using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Localization;
using ZCode.Domain.Preview;
using ZCode.Domain.Rpc;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// One open file buffer hosted in its own dedicated right-drawer tab (<c>file:&lt;relativePath&gt;</c>).
/// Markdown and HTML files open in rendered preview mode by default and can switch cleanly between Preview and Source.
/// </summary>
public sealed partial class OpenFileTabViewModel : ObservableObject
{
    private readonly FileTreeViewModel _owner;
    private readonly FileTypeInfo _typeInfo;
    private bool _loadingContent;

    [ObservableProperty]
    public partial long TotalBytes { get; set; }

    [ObservableProperty]
    public partial string Content { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBinary { get; set; }

    [ObservableProperty]
    public partial bool IsTruncated { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsDirty { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial bool IsPreviewMode { get; set; }

    [ObservableProperty]
    public partial bool AllowHtmlScripts { get; set; } = true;

    [ObservableProperty]
    public partial long PreviewRevision { get; set; }

    [ObservableProperty]
    public partial int PreviewConsoleErrorCount { get; set; }

    public bool HasPreviewConsoleErrors => PreviewConsoleErrorCount > 0;

    public OpenFileTabViewModel(FileTreeViewModel owner, string relativePath)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        RelativePath = FileTreeViewModel.NormalizeRelative(relativePath);
        TabKey = RightDrawerTabItem.FileTabKeyFor(RelativePath);
        var slash = RelativePath.LastIndexOf('/');
        FileName = slash >= 0 ? RelativePath[(slash + 1)..] : RelativePath;
        DirectoryPath = slash > 0 ? RelativePath[..slash] : "/";
        _typeInfo = FileTypeCatalog.Resolve(FileName, isDirectory: false, isExpanded: false);
        PreviewKind = ResolvePreviewKind(FileName);
        IsPreviewMode = PreviewKind != FilePreviewKind.None;
    }

    public string RelativePath { get; }

    public string TabKey { get; }

    public string FileName { get; }

    public string DirectoryPath { get; }

    public string? WorkspaceRoot => _owner.CurrentWorkspaceRoot;

    public string IconKey => _typeInfo.IconKey;

    public string TypeBadge => _typeInfo.Badge;

    public bool HasTypeBadge => !string.IsNullOrEmpty(TypeBadge);

    public FilePreviewKind PreviewKind { get; }

    public bool IsMarkdownFile => PreviewKind == FilePreviewKind.Markdown;

    public bool IsHtmlFile => PreviewKind == FilePreviewKind.Html;

    public bool CanPreview => PreviewKind != FilePreviewKind.None && !IsBinary;

    public bool CanPreviewMarkdown => IsMarkdownFile && !IsBinary;

    public bool CanPreviewHtml => IsHtmlFile && !IsBinary;

    /// <summary>Backwards-compatible alias for Markdown preview mode.</summary>
    public bool IsMarkdownPreview
    {
        get => IsMarkdownFile && IsPreviewMode;
        set
        {
            if (IsMarkdownFile)
            {
                IsPreviewMode = value;
            }
        }
    }

    public bool ShowMarkdownPreview => CanPreviewMarkdown && IsPreviewMode;

    public bool ShowHtmlPreview => CanPreviewHtml && IsPreviewMode;

    public bool ShowCodeEditor => !IsBinary && !ShowMarkdownPreview && !ShowHtmlPreview;

    public bool IsSourceMode => !IsPreviewMode;

    public bool CanSave => !IsBinary && !IsTruncated && !IsBusy;

    public bool IsPreviewReadOnly => IsBinary || IsTruncated;

    public bool ShowSaveButton => !IsBinary && (ShowCodeEditor || IsDirty);

    public string HtmlScriptsLabel => AllowHtmlScripts ? "JS" : "No-JS";

    public string MetaLabel
    {
        get
        {
            var size = FileEntryViewModel.FormatSize(TotalBytes);
            if (IsBinary)
            {
                return AppStrings.Pick($"二进制 · {size}", $"Binary · {size}");
            }

            var lines = FileTreeViewModel.CountLines(Content);
            var linesPart = AppStrings.Pick($"{lines} 行", $"{lines} lines");
            var truncPart = IsTruncated
                ? AppStrings.Pick(" · 前 256 KB", " · first 256 KB")
                : string.Empty;
            return $"{size} · {linesPart}{truncPart}";
        }
    }

    public void ApplyRead(FsReadResult read)
    {
        TotalBytes = read.TotalBytes;
        _loadingContent = true;
        Content = read.Content;
        _loadingContent = false;
        IsBinary = read.IsBinary;
        IsTruncated = read.Truncated;
        IsDirty = false;
        Error = null;
        if (IsBinary)
        {
            IsPreviewMode = false;
        }
        PreviewRevision++;
        NotifyComputed();
    }

    internal void SetContentFromOwner(string text, bool markDirty)
    {
        _loadingContent = true;
        Content = text;
        _loadingContent = false;
        if (markDirty)
        {
            IsDirty = true;
        }
        PreviewRevision++;
        OnPropertyChanged(nameof(MetaLabel));
    }

    internal void MarkSaved(long bytesWritten)
    {
        TotalBytes = bytesWritten;
        IsDirty = false;
        Error = null;
        PreviewRevision++;
        NotifyComputed();
    }

    public void SetPreviewConsoleErrorCount(int count)
    {
        var clamped = Math.Max(0, count);
        if (PreviewConsoleErrorCount == clamped) return;
        PreviewConsoleErrorCount = clamped;
        OnPropertyChanged(nameof(HasPreviewConsoleErrors));
    }

    public void RefreshLocalizedLabels() => OnPropertyChanged(nameof(MetaLabel));

    [RelayCommand]
    public void SwitchToPreview()
    {
        if (!CanPreview) return;
        if (IsHtmlFile)
        {
            PreviewRevision++;
        }
        IsPreviewMode = true;
    }

    [RelayCommand]
    public void SwitchToSource() => IsPreviewMode = false;

    [RelayCommand]
    public void ToggleHtmlScripts()
    {
        if (!IsHtmlFile) return;
        AllowHtmlScripts = !AllowHtmlScripts;
        PreviewRevision++;
    }

    [RelayCommand]
    public Task SaveAsync(CancellationToken ct = default) => _owner.SaveFileTabAsync(this, ct);

    [RelayCommand]
    public Task ReloadAsync(CancellationToken ct = default) => _owner.ReloadFileTabAsync(this, ct);

    public static FilePreviewKind ResolvePreviewKind(string? fileName)
    {
        if (IsMarkdownFileName(fileName)) return FilePreviewKind.Markdown;
        if (IsHtmlFileName(fileName)) return FilePreviewKind.Html;
        return FilePreviewKind.None;
    }

    public static bool IsMarkdownFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var lower = fileName.Trim().ToLowerInvariant();
        return lower.EndsWith(".md", StringComparison.Ordinal)
            || lower.EndsWith(".markdown", StringComparison.Ordinal)
            || lower.EndsWith(".mdx", StringComparison.Ordinal)
            || lower.EndsWith(".mkd", StringComparison.Ordinal);
    }

    public static bool IsHtmlFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var lower = fileName.Trim().ToLowerInvariant();
        return lower.EndsWith(".html", StringComparison.Ordinal)
            || lower.EndsWith(".htm", StringComparison.Ordinal);
    }

    partial void OnContentChanged(string value)
    {
        if (_loadingContent) return;
        IsDirty = true;
        OnPropertyChanged(nameof(MetaLabel));
        OnPropertyChanged(nameof(ShowSaveButton));
        _owner.OnTabContentEdited(this, value);
    }

    partial void OnTotalBytesChanged(long value) => OnPropertyChanged(nameof(MetaLabel));

    partial void OnIsBinaryChanged(bool value) => NotifyComputed();

    partial void OnIsTruncatedChanged(bool value) => NotifyComputed();

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanSave));

    partial void OnIsDirtyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSaveButton));
        _owner.NotifyFileTabDirtyChanged(this);
    }

    partial void OnIsPreviewModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMarkdownPreview));
        OnPropertyChanged(nameof(IsSourceMode));
        OnPropertyChanged(nameof(ShowMarkdownPreview));
        OnPropertyChanged(nameof(ShowHtmlPreview));
        OnPropertyChanged(nameof(ShowCodeEditor));
        OnPropertyChanged(nameof(ShowSaveButton));
    }

    partial void OnAllowHtmlScriptsChanged(bool value)
    {
        OnPropertyChanged(nameof(HtmlScriptsLabel));
    }

    private void NotifyComputed()
    {
        OnPropertyChanged(nameof(WorkspaceRoot));
        OnPropertyChanged(nameof(CanPreview));
        OnPropertyChanged(nameof(CanPreviewMarkdown));
        OnPropertyChanged(nameof(CanPreviewHtml));
        OnPropertyChanged(nameof(IsMarkdownPreview));
        OnPropertyChanged(nameof(ShowMarkdownPreview));
        OnPropertyChanged(nameof(ShowHtmlPreview));
        OnPropertyChanged(nameof(ShowCodeEditor));
        OnPropertyChanged(nameof(IsSourceMode));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(IsPreviewReadOnly));
        OnPropertyChanged(nameof(ShowSaveButton));
        OnPropertyChanged(nameof(HtmlScriptsLabel));
        OnPropertyChanged(nameof(MetaLabel));
    }
}
