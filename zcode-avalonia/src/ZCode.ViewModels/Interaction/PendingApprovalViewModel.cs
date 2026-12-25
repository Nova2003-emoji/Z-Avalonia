using CommunityToolkit.Mvvm.ComponentModel;
using ZCode.Domain.Models;

namespace ZCode.ViewModels.Interaction;

/// <summary>
/// Inline, non-blocking approval card shown at the bottom of the conversation (M7.2). The modal
/// permission/AskUser window is still presented by the app layer; this card lets the user answer
/// without leaving the timeline.
/// </summary>
public sealed partial class PendingApprovalViewModel : ObservableObject
{
    private PendingApprovalViewModel(PermissionRequest request, IReadOnlyList<PendingApprovalOption> options)
    {
        Request = request;
        Options = options;
        IsAskUser = request.Kind == PermissionKind.UserInput;
        ToolLabel = string.IsNullOrWhiteSpace(request.ToolName)
            ? (IsAskUser ? "提问" : "权限请求")
            : request.ToolName;
        Question = request.Question ??
                   (IsAskUser ? "Agent 需要你的补充信息。" : "工具请求执行，是否允许？");
        Title = IsAskUser ? "需要你的输入" : "等待确认";
        RiskLabel = request.RiskLevel switch
        {
            "high" => "高风险",
            "medium" => "中等风险",
            "low" => "低风险",
            _ => string.Empty,
        };
        IsHighRisk = string.Equals(request.RiskLevel, "high", StringComparison.OrdinalIgnoreCase);
        HasOptions = options.Count > 0;
    }

    public PermissionRequest Request { get; }

    public string RequestId => Request.Id;

    public string Title { get; }

    public string ToolLabel { get; }

    public string Question { get; }

    public string RiskLabel { get; }

    public bool IsHighRisk { get; }

    public bool IsAskUser { get; }

    public bool HasOptions { get; }

    public bool HasRiskLabel => RiskLabel.Length > 0;

    public IReadOnlyList<PendingApprovalOption> Options { get; }

    public static PendingApprovalViewModel From(PermissionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var options = request.Options
            .Take(4)
            .Select(option => new PendingApprovalOption(
                LabelFor(option),
                option.OptionId,
                IsPrimary: option.Kind is "allow_once" or "allow_always",
                IsDanger: option.Kind == "deny"))
            .ToArray();
        return new PendingApprovalViewModel(request, options);
    }

    private static string LabelFor(PermissionOption option) => option.Kind switch
    {
        "allow_once" => "允许一次",
        "allow_always" => "始终允许",
        "deny" => "拒绝",
        _ => string.IsNullOrWhiteSpace(option.Label) ? option.OptionId : option.Label,
    };
}

/// <summary>One button on the inline approval card.</summary>
public sealed record PendingApprovalOption(string Label, string OptionId, bool IsPrimary, bool IsDanger)
{
    /// <summary>Neither the primary allow nor the destructive deny button.</summary>
    public bool IsNeutral => !IsPrimary && !IsDanger;
}
