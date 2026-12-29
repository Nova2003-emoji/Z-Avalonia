using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Session;

/// <summary>
/// Background bash tasks (M6.3): list what the session snapshot reported, read one work's captured
/// output (<c>session.backgroundBashOutput</c>, ≤ 8 KiB with a truncation flag and the on-disk
/// path) and stop it (<c>session.cancelBackgroundTask</c>).
/// </summary>
public sealed partial class BackgroundTasksViewModel : ObservableObject
{
    private readonly ISessionContextService? _context;
    private readonly Func<string?> _sessionId;

    public BackgroundTasksViewModel(ISessionContextService? context, Func<string?> sessionId)
    {
        _context = context;
        _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
    }

    public ObservableCollection<BackgroundWorkViewModel> Works { get; } = [];

    [ObservableProperty]
    public partial BackgroundWorkViewModel? SelectedWork { get; set; }

    [ObservableProperty]
    public partial string Output { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string OutputLabel { get; set; } = "选择一个后台任务查看输出";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsAvailable { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "后台任务未加载";

    public bool HasWorks => Works.Count > 0;

    public bool CanCancel => SelectedWork is { CanCancel: true } && !IsBusy;

    public bool CanReadOutput => SelectedWork is { IsBash: true } && !IsBusy;

    [RelayCommand]
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_context is null) return;
        if (_sessionId() is not { Length: > 0 } sessionId)
        {
            Reset("后台任务未加载（无会话）");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _context.ListBackgroundWorksAsync(sessionId, ct)
                .ConfigureAwait(true);
            // A switch happened while the RPC was in flight: never paint the old session's works.
            if (!string.Equals(_sessionId(), sessionId, StringComparison.Ordinal)) return;
            var selectedId = SelectedWork?.WorkId;
            Works.Clear();
            foreach (var work in result.Works)
            {
                Works.Add(new BackgroundWorkViewModel(work));
            }

            IsAvailable = true;
            SelectedWork = selectedId is null
                ? Works.FirstOrDefault()
                : Works.FirstOrDefault(work => work.WorkId == selectedId) ?? Works.FirstOrDefault();
            StatusText = Works.Count == 0
                ? "没有后台任务"
                : $"{Works.Count(work => work.IsRunning)} 个运行中 / 共 {Works.Count} 个";
            OnPropertyChanged(nameof(HasWorks));
            OnPropertyChanged(nameof(CanCancel));
        }
        catch (Exception ex)
        {
            if (!string.Equals(_sessionId(), sessionId, StringComparison.Ordinal)) return;
            Reset("后台任务读取失败：" + ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Read the selected work's output (only bash works have captured output).</summary>
    [RelayCommand]
    public async Task LoadOutputAsync(CancellationToken ct = default)
    {
        if (_context is null || SelectedWork is not { } work) return;
        if (_sessionId() is not { Length: > 0 } sessionId) return;
        IsBusy = true;
        try
        {
            var result = await _context.GetBackgroundBashOutputAsync(sessionId, work.WorkId, ct)
                .ConfigureAwait(true);
            if (!string.Equals(_sessionId(), sessionId, StringComparison.Ordinal)) return;
            if (result.HasOutput)
            {
                Output = result.Output ?? string.Empty;
                OutputLabel = result.Truncated == true
                    ? $"输出（已截断）· {result.Status} · {result.OutputPath}"
                    : $"输出 · {result.Status} · {result.OutputPath}";
                StatusText = $"已读取 {work.WorkId} 的输出（{Output.Length} 字符）";
            }
            else
            {
                Output = string.Empty;
                OutputLabel = $"无输出（{result.Kind ?? "unknown"}）";
                StatusText = result.Kind switch
                {
                    "unavailable" => "该任务已不在运行，输出不可用",
                    "unsupported" => "当前 agent 不支持后台输出读取",
                    "read_failed" => "输出文件读取失败",
                    _ => "无输出",
                };
            }
        }
        catch (Exception ex)
        {
            if (!string.Equals(_sessionId(), sessionId, StringComparison.Ordinal)) return;
            OutputLabel = "输出读取失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task CancelSelectedAsync(CancellationToken ct = default)
    {
        if (_context is null || SelectedWork is not { } work) return;
        if (_sessionId() is not { Length: > 0 } sessionId) return;
        IsBusy = true;
        try
        {
            var result = await _context.CancelBackgroundTaskAsync(sessionId, work.WorkId, ct)
                .ConfigureAwait(true);
            if (!string.Equals(_sessionId(), sessionId, StringComparison.Ordinal)) return;
            var message = result.Cancelled
                ? $"已停止 {result.TaskId}（{result.Path}）"
                : $"停止被拒绝：{result.Reason ?? result.Status ?? "unknown"}";
            // Refresh first: it rewrites StatusText with the new work list, so the cancel outcome
            // has to be applied after it to stay readable.
            await RefreshAsync(ct).ConfigureAwait(true);
            if (!string.Equals(_sessionId(), sessionId, StringComparison.Ordinal)) return;
            StatusText = message;
        }
        catch (Exception ex)
        {
            if (!string.Equals(_sessionId(), sessionId, StringComparison.Ordinal)) return;
            StatusText = "停止失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedWorkChanged(BackgroundWorkViewModel? value)
    {
        Output = string.Empty;
        OutputLabel = value is null ? "选择一个后台任务查看输出" : value.Title;
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanReadOutput));
    }

    private void Reset(string status)
    {
        Works.Clear();
        SelectedWork = null;
        Output = string.Empty;
        OutputLabel = "选择一个后台任务查看输出";
        IsAvailable = false;
        StatusText = status;
        OnPropertyChanged(nameof(HasWorks));
        OnPropertyChanged(nameof(CanCancel));
    }
}

/// <summary>One background work row (`bash` / `subagent` / `workflow`).</summary>
public sealed partial class BackgroundWorkViewModel : ObservableObject
{
    public BackgroundWorkViewModel(BackgroundWorkDto work)
    {
        WorkId = work.WorkId;
        Kind = work.Kind;
        Title = string.IsNullOrWhiteSpace(work.Title) ? work.WorkId : work.Title;
        Status = work.Status;
        CanCancel = work.Cancellable ?? string.Equals(work.Status, "running", StringComparison.Ordinal);
        ResultSummary = work.ResultSummary ?? string.Empty;
    }

    public string WorkId { get; }

    public string Kind { get; }

    public string Title { get; }

    public string Status { get; }

    public bool CanCancel { get; }

    public string ResultSummary { get; }

    public bool IsBash => string.Equals(Kind, "bash", StringComparison.Ordinal);

    public bool IsRunning => string.Equals(Status, "running", StringComparison.Ordinal);

    public string KindLabel => Kind switch
    {
        "bash" => "Bash",
        "subagent" => "子代理",
        "workflow" => "工作流",
        _ => Kind,
    };

    public string StatusLabel => Status switch
    {
        "running" => "运行中",
        "resultPending" => "结果待投递",
        "failed" => "失败",
        "cancelled" => "已取消",
        _ => Status,
    };

    public string Label => $"{KindLabel} · {StatusLabel} · {Title}";
}
