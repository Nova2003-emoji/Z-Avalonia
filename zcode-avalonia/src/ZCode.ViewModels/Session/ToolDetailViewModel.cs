using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ZCode.ViewModels.Session;

/// <summary>
/// Holds the inspected tool card state for the right drawer's "工具详情" tab (P0-5).
/// </summary>
public sealed partial class ToolDetailViewModel : ObservableObject
{
    [ObservableProperty]
    public partial bool HasDetail { get; set; }

    [ObservableProperty]
    public partial string ToolName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ToolIcon { get; set; } = "◈";

    [ObservableProperty]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    public partial string Summary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Arguments { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Output { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DiffText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DurationText { get; set; } = string.Empty;

    public string StatusLabel => HasError ? "失败" : "成功";

    public bool HasArguments => !string.IsNullOrWhiteSpace(Arguments);

    public bool HasOutput => !string.IsNullOrWhiteSpace(Output);

    public bool HasDiff => !string.IsNullOrWhiteSpace(DiffText);

    public bool HasDuration => !string.IsNullOrWhiteSpace(DurationText);

    public string CopyText
    {
        get
        {
            if (!HasDetail) return string.Empty;
            var sb = new StringBuilder();
            sb.Append(ToolName).Append(" (").Append(StatusLabel).AppendLine(")");
            if (!string.IsNullOrWhiteSpace(Summary)) sb.AppendLine(Summary);
            if (!string.IsNullOrWhiteSpace(DurationText)) sb.Append("耗时: ").AppendLine(DurationText);
            if (!string.IsNullOrWhiteSpace(Arguments)) sb.AppendLine().AppendLine("参数:").AppendLine(Arguments);
            if (!string.IsNullOrWhiteSpace(DiffText)) sb.AppendLine().AppendLine("变更:").AppendLine(DiffText);
            if (!string.IsNullOrWhiteSpace(Output)) sb.AppendLine().AppendLine("输出:").AppendLine(Output);
            return sb.ToString().TrimEnd();
        }
    }

    public void LoadFrom(TranscriptCardViewModel card)
    {
        ArgumentNullException.ThrowIfNull(card);
        ToolName = string.IsNullOrWhiteSpace(card.ToolName) ? card.Title : card.ToolName;
        ToolIcon = string.IsNullOrWhiteSpace(card.ToolIcon) ? "◈" : card.ToolIcon;
        HasError = card.HasError;
        Summary = card.Summary ?? string.Empty;
        DurationText = card.Meta ?? string.Empty;

        if (card.DiffLines.Count > 0)
        {
            DiffText = string.Join("\n", card.DiffLines.Select(line => line.Text));
            Arguments = card.Summary ?? string.Empty;
            Output = card.Text ?? string.Empty;
        }
        else if (card.GroupRows.Count > 0)
        {
            DiffText = string.Empty;
            Arguments = string.Join("\n", card.GroupRows.Select(r => $"{r.Name}: {r.Detail}"));
            Output = card.Text ?? string.Empty;
        }
        else
        {
            DiffText = string.Empty;
            Arguments = card.Summary ?? string.Empty;
            Output = card.Text ?? string.Empty;
        }

        HasDetail = true;
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(HasArguments));
        OnPropertyChanged(nameof(HasOutput));
        OnPropertyChanged(nameof(HasDiff));
        OnPropertyChanged(nameof(HasDuration));
        OnPropertyChanged(nameof(CopyText));
    }

    public void Clear()
    {
        HasDetail = false;
        ToolName = string.Empty;
        ToolIcon = "◈";
        HasError = false;
        Summary = string.Empty;
        Arguments = string.Empty;
        Output = string.Empty;
        DiffText = string.Empty;
        DurationText = string.Empty;
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(HasArguments));
        OnPropertyChanged(nameof(HasOutput));
        OnPropertyChanged(nameof(HasDiff));
        OnPropertyChanged(nameof(HasDuration));
        OnPropertyChanged(nameof(CopyText));
    }
}
