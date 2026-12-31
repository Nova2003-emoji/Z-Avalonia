using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Services;

namespace ZCode.ViewModels.Git;

/// <summary>
/// Git panel: changed files, diff preview, staging/commit (with AI commit message) and managed
/// worktrees. All data comes from <c>git.*</c>/<c>worktree.*</c>; the client never runs git.
/// </summary>
public sealed partial class GitPanelViewModel : ObservableObject
{
    private readonly IGitService? _git;
    private readonly IWorktreeService? _worktrees;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<string?> _workspace;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsRepository { get; set; }

    [ObservableProperty]
    public partial string BranchLabel { get; set; } = "—";

    [ObservableProperty]
    public partial string StatusLabel { get; set; } = "尚未读取";

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial GitFileViewModel? SelectedFile { get; set; }

    [ObservableProperty]
    public partial string DiffText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DiffLabel { get; set; } = "选择文件查看 diff";

    [ObservableProperty]
    public partial string CommitMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewWorktreeRef { get; set; } = "HEAD";

    [ObservableProperty]
    public partial string WorktreeStatus { get; set; } = "—";

    [ObservableProperty]
    public partial string WorktreeCountLabel { get; set; } = "—";

    [ObservableProperty]
    public partial WorktreeViewModel? SelectedWorktree { get; set; }

    public GitPanelViewModel(IGitService? git, IWorktreeService? worktrees, Func<string?> workspace,
        IUiDispatcher? dispatcher = null)
    {
        _git = git;
        _worktrees = worktrees;
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
    }

    public ObservableCollection<GitFileViewModel> Files { get; } = [];

    public ObservableCollection<WorktreeViewModel> Worktrees { get; } = [];

    /// <summary>Confirmation for destructive actions (discard/forced worktree removal).</summary>
    public Func<string, Task<bool>>? ConfirmAsync { get; set; }

    public string CountLabel => $"{Files.Count} 个变更";

    public string StagedLabel => $"{Files.Count(file => file.IsStaged)} 个已暂存";

    public bool HasDiff => !string.IsNullOrWhiteSpace(DiffText);

    partial void OnDiffTextChanged(string value) => OnPropertyChanged(nameof(HasDiff));

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_git is null) return;
        if (IsBusy) return;

        IsBusy = true;
        Error = null;
        try
        {
            var status = await _git.GetStatusAsync(_workspace());
            Apply(status);
            StatusLabel = status.IsRepository
                ? $"{(status.IsDirty ? "有未提交变更" : "工作区干净")} · revision {status.Revision}"
                : "当前目录不是 Git 仓库";
            await RefreshWorktreesAsync();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusLabel = "读取 Git 状态失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedFileChanged(GitFileViewModel? value)
    {
        if (value is null) return;
        _ = LoadDiffAsync(value);
    }

    /// <summary>Load the diff for one file (also used by tests).</summary>
    public async Task LoadDiffAsync(GitFileViewModel file)
    {
        if (_git is null) return;
        try
        {
            var diff = await _git.GetDiffAsync(file.Model.Path, file.IsStaged, _workspace());
            var text = diff.HasPatch
                ? diff.Patch!
                : diff.Truncated
                    ? "（diff 过大，已截断）" + Environment.NewLine + (diff.Summary ?? string.Empty)
                    : diff.Availability == "binary"
                        ? "（二进制文件，无法预览）"
                        : diff.Summary ?? "（无差异）";
            DiffText = text;
            DiffLabel = $"{file.RepoRelativePath} · {diff.Availability}";
        }
        catch (Exception ex)
        {
            DiffText = string.Empty;
            DiffLabel = "读取 diff 失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task StageAsync(GitFileViewModel? file)
    {
        if (_git is null || file is null) return;
        await MutateAsync(() => _git.StageAsync([file.Model.Path], _workspace()), "已暂存 " + file.RepoRelativePath);
    }

    [RelayCommand]
    public async Task UnstageAsync(GitFileViewModel? file)
    {
        if (_git is null || file is null) return;
        await MutateAsync(() => _git.UnstageAsync([file.Model.Path], _workspace()), "已取消暂存 " + file.RepoRelativePath);
    }

    [RelayCommand]
    public async Task StageAllAsync()
    {
        if (_git is null) return;
        var paths = Files.Where(file => !file.IsStaged && !file.IsConflicted)
            .Select(file => file.Model.Path).ToArray();
        if (paths.Length == 0) return;
        await MutateAsync(() => _git.StageAsync(paths, _workspace()), $"已暂存 {paths.Length} 个文件");
    }

    [RelayCommand]
    public async Task DiscardAsync(GitFileViewModel? file)
    {
        if (_git is null || file is null) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm($"丢弃 {file.RepoRelativePath} 的{(file.IsStaged ? "已暂存" : "未暂存")}更改？此操作不可撤销。"))
        {
            return;
        }

        await MutateAsync(() => _git.DiscardAsync([file.Model.Path], file.IsStaged, _workspace()),
            "已丢弃 " + file.RepoRelativePath);
    }

    [RelayCommand]
    public async Task CommitAsync()
    {
        if (_git is null) return;
        if (string.IsNullOrWhiteSpace(CommitMessage))
        {
            StatusLabel = "提交信息不能为空";
            return;
        }

        IsBusy = true;
        Error = null;
        try
        {
            // An explicit stage wins: commit only what the user staged. With nothing staged the
            // quick-commit path keeps committing every tracked working change.
            var hasStaged = Files.Any(file => file.IsStaged);
            var receipt = await _git.CommitAsync(CommitMessage.Trim(), stagedOnly: hasStaged,
                workspacePath: _workspace());
            CommitMessage = string.Empty;
            StatusLabel = $"已提交 {Short(receipt.CommitHash)} · {receipt.Message}";
            Apply(receipt.Status);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusLabel = "提交失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task GenerateCommitMessageAsync()
    {
        if (_git is null) return;
        IsBusy = true;
        Error = null;
        try
        {
            var hasStaged = Files.Any(file => file.IsStaged);
            CommitMessage = await _git.GenerateCommitMessageAsync(_workspace(), locale: "zh-CN",
                includeUnstaged: !hasStaged);
            StatusLabel = "已生成提交信息（可编辑后提交）";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusLabel = "生成提交信息失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task CreateWorktreeAsync()
    {
        if (_worktrees is null) return;
        IsBusy = true;
        Error = null;
        try
        {
            var reference = string.IsNullOrWhiteSpace(NewWorktreeRef) ? null : NewWorktreeRef.Trim();
            var receipt = await _worktrees.CreateAsync(_workspace(), reference);
            WorktreeStatus = receipt.Ok
                ? $"已创建 worktree：{receipt.Cwd}"
                : $"创建工作树失败：{receipt.ErrorCode} {receipt.ErrorDetail}".TrimEnd();
            if (!receipt.Ok && receipt.ErrorDetail is { Length: > 0 } detail) Error = detail;
            await RefreshWorktreesAsync();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            WorktreeStatus = "创建工作树失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RemoveWorktreeAsync(WorktreeViewModel? worktree)
    {
        if (_worktrees is null || worktree is null) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm($"删除 worktree {worktree.Path}？正在使用的会话/终端会阻止删除。"))
        {
            return;
        }

        IsBusy = true;
        Error = null;
        try
        {
            var receipt = await _worktrees.RemoveAsync(worktree.Path);
            if (!receipt.Ok && (receipt.ErrorCode is "worktree-dirty" or "worktree-in-use") && ConfirmAsync is { } ask &&
                await ask(receipt.ErrorCode == "worktree-dirty"
                    ? "工作树中还有真实未提交改动，仍要强制删除吗？"
                    : "该工作树仍被会话/终端占用，无法删除。"))
            {
                receipt = await _worktrees.RemoveAsync(worktree.Path, force: true);
            }

            WorktreeStatus = receipt.Ok
                ? "已删除 worktree"
                : $"删除失败：{receipt.ErrorCode} {receipt.ErrorDetail}".TrimEnd();
            await RefreshWorktreesAsync();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            WorktreeStatus = "删除 worktree 失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task RefreshWorktreesAsync()
    {
        if (_worktrees is null) return;
        try
        {
            var entries = await _worktrees.ListAsync(_workspace());
            _dispatcher.Post(() =>
            {
                Worktrees.Clear();
                foreach (var entry in entries) Worktrees.Add(new WorktreeViewModel(entry));
                WorktreeCountLabel = entries.Count == 0 ? "没有托管 worktree" : $"{entries.Count} 个 worktree";
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Post(() => WorktreeStatus = "读取 worktree 失败：" + ex.Message);
        }
    }

    private async Task MutateAsync(Func<Task> action, string done)
    {
        IsBusy = true;
        Error = null;
        try
        {
            await action();
            StatusLabel = done;
            var status = await _git!.GetStatusAsync(_workspace());
            Apply(status);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusLabel = "操作失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Apply(GitRepoStatus status)
    {
        IsRepository = status.IsRepository;
        BranchLabel = status.IsRepository
            ? $"{status.BranchName ?? "(detached)"}" +
              (status.Ahead > 0 || status.Behind > 0 ? $" ↑{status.Ahead} ↓{status.Behind}" : string.Empty)
            : "非 Git 仓库";
        Files.Clear();
        foreach (var change in status.Changes) Files.Add(new GitFileViewModel(change));
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(StagedLabel));
    }

    private static string Short(string hash) => hash.Length <= 8 ? hash : hash[..8];
}

public sealed partial class GitFileViewModel : ObservableObject
{
    public GitFileViewModel(GitChange model) => Model = model;

    public GitChange Model { get; }

    public string Path => Model.Path;

    public string RepoRelativePath => Model.RepoRelativePath;

    public string Section => Model.Section;

    public bool IsStaged => Model.IsStaged;

    public bool IsConflicted => Model.IsConflicted;

    public bool IsUntracked => Model.IsUntracked;

    public string KindLabel => Model.Kind switch
    {
        "added" => "新增",
        "deleted" => "删除",
        "renamed" => "重命名",
        "modified" => "修改",
        _ => Model.Kind,
    };

    public string SectionLabel => Model.Section switch
    {
        "staged" => "已暂存",
        "unstaged" => "未暂存",
        "untracked" => "未跟踪",
        "conflicted" => "冲突",
        _ => Model.Section,
    };

    public string DiffStat => Model.Added == 0 && Model.Removed == 0
        ? string.Empty
        : $"+{Model.Added} / -{Model.Removed}";

    public bool HasAdded => Model.Added > 0;

    public bool HasRemoved => Model.Removed > 0;

    public string AddedLabel => Model.Added > 0 ? $"+{Model.Added}" : string.Empty;

    public string RemovedLabel => Model.Removed > 0 ? $"-{Model.Removed}" : string.Empty;

    public bool IsStagedBadge => string.Equals(Model.Section, "staged", StringComparison.Ordinal);

    public bool IsUntrackedBadge => string.Equals(Model.Section, "untracked", StringComparison.Ordinal);

    public bool IsConflictedBadge => string.Equals(Model.Section, "conflicted", StringComparison.Ordinal);

    public bool IsUnstagedBadge => !IsStagedBadge && !IsUntrackedBadge && !IsConflictedBadge;
}

public sealed record WorktreeViewModel(WorktreeInfo Model)
{
    public string Path => Model.Path;

    public string SourceRoot => Model.SourceRoot;

    public string HeadLabel => string.IsNullOrEmpty(Model.Head) ? "—" : Model.Head![..Math.Min(8, Model.Head!.Length)];

    public string StateLabel => Model.State switch
    {
        "ok" => Model.Dirty == true ? "有改动" : "干净",
        "missing" => "目录缺失",
        _ => Model.State,
    };

    public bool IsDirty => Model.Dirty == true;
}
