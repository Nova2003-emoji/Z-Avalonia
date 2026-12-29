using CommunityToolkit.Mvvm.ComponentModel;

namespace ZCode.ViewModels.Shell;

/// <summary>Single open tab pill in the right workbench side panel.</summary>
public sealed partial class RightDrawerTabItem : ObservableObject
{
    [ObservableProperty]
    public partial bool IsActive { get; set; }

    public RightDrawerTabItem(string key, string title, bool isActive = false)
    {
        Key = key;
        Title = title;
        // Kept as a plain assignment (same as the former backing field): no extra notification path.
        IsActive = isActive;
    }

    public string Key { get; }
    public string Title { get; }

    public bool IsHome => Key == "home";
    public bool IsFiles => Key == "files";
    public bool IsGit => Key == "git";
    public bool IsPlans => Key == "plans";
    public bool IsWorkflows => Key == "workflows";
    public bool IsBackground => Key == "background";
    public bool IsTool => Key == "tool";

    public static string TitleFor(string key) => key switch
    {
        "files" => "文件",
        "git" => "审查",
        "plans" => "计划",
        "workflows" => "工作流",
        "background" => "后台",
        "tool" => "工具详情",
        _ => "新标签页",
    };
}
