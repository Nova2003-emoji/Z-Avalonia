using CommunityToolkit.Mvvm.ComponentModel;
using ZCode.Domain.Localization;

namespace ZCode.ViewModels.Shell;

/// <summary>Single open tab pill in the right workbench side panel.</summary>
public sealed partial class RightDrawerTabItem : ObservableObject
{
    [ObservableProperty]
    public partial bool IsActive { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; }

    public RightDrawerTabItem(string key, string title, bool isActive = false)
    {
        Key = key;
        Title = title;
        // Kept as a plain assignment (same as the former backing field): no extra notification path.
        IsActive = isActive;
    }

    public string Key { get; }

    public void RefreshLocalizedTitle() => Title = TitleFor(Key);

    public bool IsHome => Key == "home";
    public bool IsFiles => Key == "files";
    public bool IsGit => Key == "git";
    public bool IsPlans => Key == "plans";
    public bool IsWorkflows => Key == "workflows";
    public bool IsBackground => Key == "background";
    public bool IsTool => Key == "tool";

    public static string TitleFor(string key) => key switch
    {
        "files" => AppStrings.Pick("文件", "Files"),
        "git" => AppStrings.Pick("审查", "Review"),
        "plans" => AppStrings.Pick("计划", "Plans"),
        "workflows" => AppStrings.Pick("工作流", "Workflows"),
        "background" => AppStrings.Pick("后台", "Background"),
        "tool" => AppStrings.Pick("工具详情", "Tool details"),
        _ => AppStrings.Pick("新标签页", "New Tab"),
    };
}
