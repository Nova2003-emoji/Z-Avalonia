using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;

namespace ZCode.ViewModels.Interaction;

/// <summary>
/// Permission dialog state. The view binds options and calls <see cref="ChooseCommand"/>;
/// closing returns the <see cref="Decision"/> to the coordinator.
/// </summary>
public sealed partial class PermissionDialogViewModel : ObservableObject
{
    public PermissionDialogViewModel(PermissionRequest request)
    {
        Request = request ?? throw new ArgumentNullException(nameof(request));
        Options = request.Options
            .Select(o => new PermissionOption(
                o.OptionId,
                PermissionDisplayFormatter.LocalizeOptionLabel(o),
                o.Kind,
                PermissionDisplayFormatter.LocalizeOptionDescription(o.Description)))
            .ToArray();
        SelectedOption = Options.FirstOrDefault(o => o.Kind == "allow_once") ?? Options.FirstOrDefault();

        var extracted = PermissionDisplayFormatter.ExtractDetail(request);
        DetailText = extracted.CommandOrArgs ?? string.Empty;
        Question = !string.IsNullOrWhiteSpace(request.Question)
            ? request.Question!
            : !string.IsNullOrWhiteSpace(extracted.Summary)
                ? extracted.Summary!
                : HasDetail
                    ? "即将执行以下操作，是否允许？"
                    : "工具请求执行，是否允许？";
    }

    public PermissionRequest Request { get; }

    public IReadOnlyList<PermissionOption> Options { get; }

    public string Title => Request.Kind switch
    {
        PermissionKind.UserInput => "需要你的输入",
        PermissionKind.Plan => "计划确认",
        _ => "权限确认",
    };

    public string ToolLabel => string.IsNullOrEmpty(Request.ToolName) ? "工具" : Request.ToolName;

    public string RiskLabel => PermissionDisplayFormatter.LocalizeRiskLevel(Request.RiskLevel);

    public string Question { get; }

    public string DetailText { get; }

    public bool HasDetail => DetailText.Length > 0;

    public string RequestId => Request.Id;

    [ObservableProperty]
    public partial PermissionOption? SelectedOption { get; set; }

    /// <summary>Set when a choice is made; null means the dialog was dismissed.</summary>
    public InteractionDecision? Decision { get; private set; }

    public event Action<PermissionDialogViewModel>? Completed;

    [RelayCommand]
    private void Choose(PermissionOption? option)
    {
        if (option is null) return;
        SelectedOption = option;
        Decision = new InteractionDecision(Request.Id, Request.Kind, option.OptionId);
        Completed?.Invoke(this);
    }

    [RelayCommand]
    private void Deny()
    {
        var deny = Options.FirstOrDefault(o => o.Kind == "deny")
                   ?? new PermissionOption("deny", "拒绝", "deny");
        Choose(deny);
    }

    /// <summary>Close-without-answer (Esc / window close): the coordinator cancels the interaction.</summary>
    public void Dismiss() => Decision = null;
}
