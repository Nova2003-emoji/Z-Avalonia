using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Services;

namespace ZCode.ViewModels.Session;

/// <summary>
/// Session Goal (M6.4). The agent's `/goal` target is shown in the session header; setting,
/// pausing, resuming and clearing all go through `session.goal` and start a goal turn when the
/// agent accepts a new objective.
/// </summary>
public sealed partial class SessionGoalViewModel : ObservableObject
{
    private readonly ISessionGoalService? _goals;
    private readonly Func<string?> _sessionId;
    private readonly Func<string?> _workspacePath;

    public SessionGoalViewModel(ISessionGoalService? goals = null, Func<string?>? sessionId = null,
        Func<string?>? workspacePath = null)
    {
        _goals = goals;
        _sessionId = sessionId ?? (() => null);
        _workspacePath = workspacePath ?? (() => null);
        StatusText = goals is null ? "未连接 hostd（目标不可用）" : "目标未加载";
    }

    public bool IsAvailable => _goals is not null;

    [ObservableProperty]
    public partial string GoalText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Objective { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasGoal { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [RelayCommand]
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_goals is null || _sessionId() is not { Length: > 0 } sessionId) return;
        IsBusy = true;
        try
        {
            await ApplyAsync(await _goals.ShowAsync(sessionId, _workspacePath(), ct)
                .ConfigureAwait(true), "目标已刷新").ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText = "目标读取失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<bool> SetObjectiveAsync(string objective, CancellationToken ct = default)
    {
        if (_goals is null || _sessionId() is not { Length: > 0 } sessionId) return false;
        if (string.IsNullOrWhiteSpace(objective))
        {
            StatusText = "目标内容不能为空";
            return false;
        }
        IsBusy = true;
        try
        {
            var result = await _goals.SetAsync(sessionId, objective.Trim(),
                workspacePath: _workspacePath(), ct: ct).ConfigureAwait(true);
            await ApplyAsync(result, "目标已设置").ConfigureAwait(true);
            return true;
        }
        catch (Exception ex)
        {
            StatusText = "设置目标失败：" + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SetAsync(CancellationToken ct = default) =>
        await SetObjectiveAsync(Objective, ct).ConfigureAwait(true);

    [RelayCommand]
    public async Task PauseAsync(CancellationToken ct = default)
    {
        if (_goals is null || _sessionId() is not { Length: > 0 } sessionId) return;
        try
        {
            await ApplyAsync(await _goals.PauseAsync(sessionId, _workspacePath(), ct)
                .ConfigureAwait(true), "目标已暂停").ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText = "暂停目标失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task ResumeAsync(CancellationToken ct = default)
    {
        if (_goals is null || _sessionId() is not { Length: > 0 } sessionId) return;
        try
        {
            await ApplyAsync(await _goals.ResumeAsync(sessionId, _workspacePath(), ct)
                .ConfigureAwait(true), "目标已恢复").ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText = "恢复目标失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task ClearAsync(CancellationToken ct = default)
    {
        if (_goals is null || _sessionId() is not { Length: > 0 } sessionId) return;
        try
        {
            await ApplyAsync(await _goals.ClearAsync(sessionId, _workspacePath(), ct)
                .ConfigureAwait(true), "目标已清除").ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText = "清除目标失败：" + ex.Message;
        }
    }

    private Task ApplyAsync(Domain.Rpc.SessionGoalResult result, string status)
    {
        GoalText = result.Response;
        HasGoal = !string.IsNullOrWhiteSpace(result.Response) &&
                  !result.Response.Contains("No goal", StringComparison.OrdinalIgnoreCase) &&
                  !result.Response.Contains("cleared", StringComparison.OrdinalIgnoreCase) &&
                  !result.Response.Contains("Goal management is not available", StringComparison.OrdinalIgnoreCase);
        StatusText = status + (string.IsNullOrWhiteSpace(result.Response) ? string.Empty : "：" + result.Response);
        return Task.CompletedTask;
    }
}
