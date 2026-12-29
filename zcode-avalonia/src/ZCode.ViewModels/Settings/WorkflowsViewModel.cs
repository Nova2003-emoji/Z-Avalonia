using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Dynamic workflow viewer (M6.4). Saved workflows come from `workflows.list`, their run history
/// from `workflows.runs` and the current session's runs/events/artifacts from the v4 conversation
/// gateway. The UI stays a minimal list + detail text: scripts and artifact payloads are
/// agent-owned JSON, so they are shown verbatim rather than re-modeled.
/// </summary>
public sealed partial class WorkflowsViewModel : ObservableObject
{
    private readonly IWorkflowsService? _workflows;
    private readonly Func<string?> _workspacePath;

    public WorkflowsViewModel(IWorkflowsService? workflows = null,
        Func<string?>? workspacePath = null)
    {
        _workflows = workflows;
        _workspacePath = workspacePath ?? (() => null);
        StatusText = workflows is null ? "未连接 hostd（工作流不可用）" : "工作流未加载";
    }

    public ObservableCollection<WorkflowRowViewModel> Workflows { get; } = [];

    public ObservableCollection<WorkflowRunRowViewModel> Runs { get; } = [];

    public string[] Scopes { get; } = ["project", "global"];

    public string[] PolicyModes { get; } = ["disabled", "onDemand", "alwaysOn"];

    public bool IsAvailable => _workflows is not null;

    [ObservableProperty]
    public partial string Scope { get; set; } = "project";

    [ObservableProperty]
    public partial WorkflowRowViewModel? SelectedWorkflow { get; set; }

    [ObservableProperty]
    public partial WorkflowRunRowViewModel? SelectedRun { get; set; }

    [ObservableProperty]
    public partial string DetailText { get; set; } = "选择一个工作流或运行以查看详情。";

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool PolicyEnabled { get; set; }

    [ObservableProperty]
    public partial string PolicyMode { get; set; } = "onDemand";

    [ObservableProperty]
    public partial string PolicyStatusText { get; set; } = "动态工作流策略未设置";

    public string CountLabel => $"{Workflows.Count} 个工作流 · {Runs.Count} 次运行";

    [RelayCommand]
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_workflows is null) return;
        IsBusy = true;
        try
        {
            var result = await _workflows.ListAsync(_workspacePath(), Scope, ct)
                .ConfigureAwait(true);
            Workflows.Clear();
            foreach (var entry in Enumerate(result, "workflows"))
            {
                Workflows.Add(WorkflowRowViewModel.From(entry));
            }
            StatusText = CountLabel;
        }
        catch (Exception ex)
        {
            StatusText = "工作流加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task LoadRunsAsync(CancellationToken ct = default)
    {
        if (_workflows is null) return;
        IsBusy = true;
        try
        {
            var result = await _workflows.RunsAsync(SelectedWorkflow?.Name, Scope, 50,
                _workspacePath(), ct).ConfigureAwait(true);
            ApplyRuns(result);
            StatusText = CountLabel;
        }
        catch (Exception ex)
        {
            StatusText = "运行历史加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Session-owned runs (`session.workflowRuns`), used by the main window entry point.</summary>
    public async Task LoadSessionRunsAsync(string? sessionId, CancellationToken ct = default)
    {
        if (_workflows is null || string.IsNullOrEmpty(sessionId)) return;
        IsBusy = true;
        try
        {
            var result = await _workflows.SessionRunsAsync(sessionId, 50, _workspacePath(), ct)
                .ConfigureAwait(true);
            ApplyRuns(result);
            StatusText = Runs.Count == 0
                ? "当前会话还没有工作流运行"
                : $"当前会话 {Runs.Count} 次工作流运行";
        }
        catch (Exception ex)
        {
            StatusText = "会话工作流运行加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task LoadRunDetailsAsync(CancellationToken ct = default)
    {
        if (_workflows is null || SelectedRun is null) return;
        if (string.IsNullOrEmpty(SelectedRun.SessionId))
        {
            // Saved-run history has separate artifacts; the minimal UI shows the run summary.
            DetailText = SelectedRun.Summary;
            return;
        }
        IsBusy = true;
        try
        {
            var events = await _workflows.SessionRunEventsAsync(
                SelectedRun.SessionId, SelectedRun.RunId, null, 100, _workspacePath(), ct)
                .ConfigureAwait(true);
            var artifacts = await _workflows.SessionRunArtifactsAsync(
                SelectedRun.SessionId, SelectedRun.RunId, _workspacePath(), ct)
                .ConfigureAwait(true);
            DetailText = SelectedRun.Summary + "\n\n事件：\n" +
                         Format(events, "events") + "\n\n产物：\n" + Format(artifacts, "artifacts");
            StatusText = "运行详情已加载";
        }
        catch (Exception ex)
        {
            StatusText = "运行详情加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteSelectedAsync(CancellationToken ct = default)
    {
        if (_workflows is null || SelectedWorkflow is null) return;
        try
        {
            var result = await _workflows.DeleteAsync(SelectedWorkflow.Name, SelectedWorkflow.Scope,
                _workspacePath(), ct).ConfigureAwait(true);
            StatusText = result.Ok ? "工作流已删除" : "删除失败：" + (result.Reason ?? result.Detail ?? "unknown");
            await LoadAsync(ct);
        }
        catch (Exception ex)
        {
            StatusText = "删除工作流失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task MoveSelectedAsync(CancellationToken ct = default)
    {
        if (_workflows is null || SelectedWorkflow is null) return;
        try
        {
            var result = await _workflows.MoveAsync(SelectedWorkflow.Name, _workspacePath(), ct)
                .ConfigureAwait(true);
            StatusText = result.Ok
                ? $"工作流已移动：{result.From} → {result.To}"
                : "移动失败：" + (result.Reason ?? result.Detail ?? "unknown");
            await LoadAsync(ct);
        }
        catch (Exception ex)
        {
            StatusText = "移动工作流失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task SavePolicyAsync(CancellationToken ct = default)
    {
        if (_workflows is null) return;
        try
        {
            var result = await _workflows.UpdatePolicyAsync(PolicyEnabled, PolicyMode,
                _workspacePath(), ct).ConfigureAwait(true);
            PolicyEnabled = result.Enabled;
            PolicyMode = result.Mode ?? PolicyMode;
            PolicyStatusText = result.Enabled
                ? $"动态工作流已启用（{PolicyMode}）"
                : "动态工作流已关闭";
            StatusText = PolicyStatusText;
        }
        catch (Exception ex)
        {
            PolicyStatusText = "策略更新失败：" + ex.Message;
            StatusText = PolicyStatusText;
        }
    }

    private void ApplyRuns(JsonElement result)
    {
        Runs.Clear();
        foreach (var run in Enumerate(result, "runs"))
        {
            Runs.Add(WorkflowRunRowViewModel.From(run));
        }
    }

    private static IEnumerable<JsonElement> Enumerate(JsonElement element, string property)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(property, out var array) &&
            array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray()) yield return item;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) yield return item;
        }
    }

    private static string Format(JsonElement element, string property)
    {
        var items = Enumerate(element, property).ToArray();
        if (items.Length == 0) return "（空）";
        return string.Join('\n', items.Select(item => item.GetRawText()));
    }
}

public sealed record WorkflowRowViewModel
{
    public string Name { get; init; } = string.Empty;
    public string Scope { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string? Path { get; init; }

    public string Label => string.IsNullOrEmpty(Description) ? Name : $"{Name} — {Description}";
    public string ScopeLabel => Scope switch
    {
        "global" => "全局",
        "project" => "项目",
        _ => Scope,
    };

    public static WorkflowRowViewModel From(JsonElement element) => new()
    {
        Name = Text(element, "name") ?? string.Empty,
        Scope = Text(element, "scope") ?? string.Empty,
        Description = Text(element, "description") ?? string.Empty,
        Path = Text(element, "path"),
    };

    internal static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static long Number(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number)
            ? number
            : 0;
}

public sealed record WorkflowRunRowViewModel
{
    public string RunId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string? SessionId { get; init; }
    public long UpdatedAt { get; init; }
    public int ArtifactCount { get; init; }

    public string Label => $"{(string.IsNullOrEmpty(Name) ? RunId : Name)} · {Status}";
    public string Summary =>
        $"runId={RunId}\nname={Name}\nstatus={Status}\nupdatedAt={UpdatedAt}\nartifacts={ArtifactCount}";

    public static WorkflowRunRowViewModel From(JsonElement element) => new()
    {
        RunId = WorkflowRowViewModel.Text(element, "runId") ?? string.Empty,
        Name = WorkflowRowViewModel.Text(element, "name") ??
               WorkflowRowViewModel.Text(element, "label") ?? string.Empty,
        Status = WorkflowRowViewModel.Text(element, "status") ??
                 WorkflowRowViewModel.Text(element, "phase") ?? string.Empty,
        SessionId = WorkflowRowViewModel.Text(element, "sessionId"),
        UpdatedAt = WorkflowRowViewModel.Number(element, "updatedAt"),
        ArtifactCount = element.ValueKind == JsonValueKind.Object &&
                        element.TryGetProperty("artifacts", out var artifacts) &&
                        artifacts.ValueKind == JsonValueKind.Array
            ? artifacts.GetArrayLength()
            : 0,
    };
}
