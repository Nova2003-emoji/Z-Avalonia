using CommunityToolkit.Mvvm.ComponentModel;
using ZCode.Domain.Localization;

namespace ZCode.ViewModels.Shell;

/// <summary>Single open tab pill in the right workbench side panel.</summary>
public sealed partial class RightDrawerTabItem : ObservableObject
{
    public const string FileTabPrefix = "file:";

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial bool IsDirty { get; set; }

    public RightDrawerTabItem(string key, string title, bool isActive = false)
    {
        Key = key;
        Title = title;
        // Kept as a plain assignment (same as the former backing field): no extra notification path.
        IsActive = isActive;
    }

    public string Key { get; }

    public void RefreshLocalizedTitle()
    {
        if (IsFileTab) return;
        Title = TitleFor(Key);
    }

    public bool IsHome => Key == "home";
    public bool IsFiles => Key == "files";
    public bool IsGit => Key == "git";
    public bool IsPlans => Key == "plans";
    public bool IsWorkflows => Key == "workflows";
    public bool IsBackground => Key == "background";
    public bool IsTool => Key == "tool";
    public bool IsWebPreview => Key == "webpreview";
    public bool IsFileTab => IsFileTabKey(Key);

    public string? FileRelativePath => ExtractFilePath(Key);

    public string FileIconKey => IsFileTab
        ? FileTypeCatalog.Resolve(Title, isDirectory: false, isExpanded: false).IconKey
        : "IconFile";

    public string TabToolTip => IsFileTab ? (FileRelativePath ?? Title) : Title;

    public static bool IsFileTabKey(string? key) =>
        key is not null && key.StartsWith(FileTabPrefix, StringComparison.Ordinal) && key.Length > FileTabPrefix.Length;

    public static string FileTabKeyFor(string relativePath) =>
        FileTabPrefix + FileTreeViewModel.NormalizeRelative(relativePath);

    public static string? ExtractFilePath(string? key) =>
        IsFileTabKey(key) ? key![FileTabPrefix.Length..] : null;

    public static string TitleFor(string key)
    {
        if (ExtractFilePath(key) is { Length: > 0 } rel)
        {
            var slash = rel.LastIndexOf('/');
            return slash >= 0 ? rel[(slash + 1)..] : rel;
        }

        return key switch
        {
            "files" => AppStrings.Pick("文件", "Files"),
            "git" => AppStrings.Pick("审查", "Review"),
            "plans" => AppStrings.Pick("计划", "Plans"),
            "workflows" => AppStrings.Pick("工作流", "Workflows"),
            "background" => AppStrings.Pick("后台", "Background"),
            "tool" => AppStrings.Pick("工具详情", "Tool details"),
            "webpreview" => AppStrings.Pick("Web 预览", "Web Preview"),
            _ => AppStrings.Pick("新标签页", "New Tab"),
        };
    }
}
