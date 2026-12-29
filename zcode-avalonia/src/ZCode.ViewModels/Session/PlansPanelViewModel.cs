using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Session;

/// <summary>
/// Plans / Todo panel (M6.3). Two data sources from <c>session.plans</c>:
/// <list type="bullet">
/// <item><see cref="Items"/> — the session's live Todo plan (<c>snapshot.plan.items</c>) with
///   pending / inProgress / completed states;</item>
/// <item><see cref="Proposals"/> — terminal ExitPlanMode tool calls from
///   <c>v4/conversation/plans</c>, i.e. plan-mode proposals the user asked for.</item>
/// </list>
/// hostd refreshes the snapshot cache on every frame, so the shell only re-reads on session switch
/// and at turn boundaries.
/// </summary>
public sealed partial class PlansPanelViewModel : ObservableObject
{
    private readonly ISessionContextService? _context;
    private readonly Func<string?> _sessionId;

    public PlansPanelViewModel(ISessionContextService? context, Func<string?> sessionId)
    {
        _context = context;
        _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
    }

    public ObservableCollection<PlanItemViewModel> Items { get; } = [];

    public ObservableCollection<PlanProposalViewModel> Proposals { get; } = [];

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsAvailable { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "计划未加载";

    [ObservableProperty]
    public partial string SummaryLabel { get; set; } = "计划 —";

    public bool HasPlan => Items.Count > 0;

    public int CompletedCount => Items.Count(item => item.IsCompleted);

    [RelayCommand]
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_context is null) return;
        if (_sessionId() is not { Length: > 0 } sessionId)
        {
            Reset("计划未加载（无会话）");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _context.GetPlansAsync(sessionId, ct).ConfigureAwait(true);
            // A switch happened while the RPC was in flight: this payload belongs to the old session.
            if (!string.Equals(_sessionId(), sessionId, StringComparison.Ordinal)) return;
            Apply(result);
        }
        catch (Exception ex)
        {
            if (!string.Equals(_sessionId(), sessionId, StringComparison.Ordinal)) return;
            Reset("计划读取失败：" + ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Apply(SessionPlansResult result)
    {
        Items.Clear();
        foreach (var item in result.Plan?.Items ?? [])
        {
            Items.Add(new PlanItemViewModel(item));
        }

        Proposals.Clear();
        foreach (var plan in result.Plans)
        {
            Proposals.Add(new PlanProposalViewModel(plan));
        }

        IsAvailable = true;
        SummaryLabel = Items.Count == 0
            ? Proposals.Count == 0 ? "计划 —" : $"计划提议 {Proposals.Count}"
            : $"计划 {CompletedCount}/{Items.Count}";
        StatusText = Items.Count == 0 && Proposals.Count == 0
            ? "当前会话还没有计划"
            : $"{Items.Count} 个待办 · {Proposals.Count} 个提议 · seq {result.AtSeq}";
        OnPropertyChanged(nameof(HasPlan));
    }

    private void Reset(string status)
    {
        Items.Clear();
        Proposals.Clear();
        IsAvailable = false;
        SummaryLabel = "计划 —";
        StatusText = status;
        OnPropertyChanged(nameof(HasPlan));
    }
}

/// <summary>One Todo row with its state label.</summary>
public sealed partial class PlanItemViewModel : ObservableObject
{
    public PlanItemViewModel(PlanItemDto item)
    {
        Id = item.Id;
        Content = item.Content;
        Status = item.Status;
    }

    public string Id { get; }

    public string Content { get; }

    public string Status { get; }

    public bool IsCompleted => string.Equals(Status, "completed", StringComparison.Ordinal);

    public bool IsInProgress => string.Equals(Status, "inProgress", StringComparison.Ordinal);

    public string StatusLabel => Status switch
    {
        "completed" => "已完成",
        "inProgress" => "进行中",
        _ => "待办",
    };

    public string Marker => IsCompleted ? "✓" : IsInProgress ? "▶" : "○";
}

/// <summary>One plan-mode proposal (terminal ExitPlanMode row).</summary>
public sealed partial class PlanProposalViewModel : ObservableObject
{
    public PlanProposalViewModel(PlanProposalDto proposal)
    {
        RowId = proposal.RowId;
        ToolName = proposal.ToolName ?? proposal.EntityId ?? "plan";
        Text = string.IsNullOrWhiteSpace(proposal.InputText)
            ? proposal.Status ?? proposal.State ?? string.Empty
            : proposal.InputText!;
    }

    public long RowId { get; }

    public string ToolName { get; }

    public string Text { get; }

    public string Label => $"#{RowId} · {ToolName}";
}
