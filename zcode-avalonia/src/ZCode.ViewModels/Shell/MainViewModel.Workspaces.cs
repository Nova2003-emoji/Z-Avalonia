using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.DeepLinks;
using ZCode.ViewModels.Git;
using ZCode.ViewModels.Interaction;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Terminal;

namespace ZCode.ViewModels.Shell;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    // ── M6.3 composer completion ───────────────────────────────────────────────────────────

    /// <summary>
    /// Resolve one `/` or `@` token. Slash commands come from the agent's catalog; mentions are
    /// aggregated by hostd (files + skills + plugins). Failures keep the composer usable: the
    /// list closes and the status bar explains what is missing.
    /// </summary>
    private async void OnComposerCompletionRequested(ComposerCompletionRequest request)
    {
        if (_commandsMentions is null)
        {
            Composer.DismissCandidates();
            return;
        }

        var query = request.Query;
        var sessionId = Session.SessionId;
        try
        {
            if (request.Kind == ComposerCompletionKind.Slash)
            {
                var result = await _commandsMentions.QueryCommandsAsync(sessionId, query,
                    limit: 12).ConfigureAwait(true);
                if (!IsCurrentCompletion(request, query)) return;
                Composer.SetCandidates(ComposerCompletionKind.Slash,
                    result.Commands.Select(command => new ComposerCandidateViewModel(
                        "command",
                        "/" + command.Name,
                        string.IsNullOrWhiteSpace(command.InputHint)
                            ? command.Description
                            : command.InputHint,
                        "/" + command.Name + " ")));
                if (result.Commands.Length == 0 && result.Cached == false)
                {
                    StatusText = "斜杠命令目录尚未就绪（会话快照到达后可用）";
                }
            }
            else
            {
                var result = await _commandsMentions.QueryMentionsAsync(sessionId, query,
                    limit: 20).ConfigureAwait(true);
                if (!IsCurrentCompletion(request, query)) return;
                Composer.SetCandidates(ComposerCompletionKind.Mention,
                    result.Items.Select(item => new ComposerCandidateViewModel(
                        item.Kind, item.Label, item.Description, item.InsertText)));
                if (result.Warnings.Length > 0 && result.Items.Length == 0)
                {
                    StatusText = "@ 候选不可用：" + result.Warnings[0];
                }
            }
        }
        catch (Exception ex)
        {
            Composer.DismissCandidates();
            StatusText = "补全失败：" + ex.Message;
        }
    }

    /// <summary>Drop a late answer whose token no longer matches what the composer shows.</summary>
    private bool IsCurrentCompletion(ComposerCompletionRequest request, string query) =>
        ComposerCompletion.TryParse(Composer.Text, out var current) &&
        current.Kind == request.Kind &&
        string.Equals(current.Query, query, StringComparison.Ordinal);

    /// <summary>Coalesced refresh of the context, plan and background panels.</summary>
    public async Task RefreshContextPanelsAsync(string reason)
    {
        if (Interlocked.Exchange(ref _panelsRefreshRunning, 1) != 0) return;
        try
        {
            if (!Session.HasSession)
            {
                return;
            }
            await Context.RefreshAsync().ConfigureAwait(true);
            await Plans.RefreshAsync().ConfigureAwait(true);
            await BackgroundTasks.RefreshAsync().ConfigureAwait(true);
            _log.Log(RpcLogLevel.Trace, $"context panels refreshed ({reason})");
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Debug, "context panel refresh failed: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _panelsRefreshRunning, 0);
        }
    }

    private void OnTasksItemsChanged() => Projects.SyncTasks(Tasks.Items, Tasks.SearchQuery);

    [RelayCommand]
    private void ToggleAndSelectProject(ProjectViewModel? project)
    {
        if (project is null) return;
        project.IsExpanded = !project.IsExpanded;
        Projects.Select(project);
    }

    /// <summary>Sidebar "设图标": cycle a small emoji sidecar through <c>project.setIcon</c>.</summary>
    [RelayCommand]
    private async Task CycleProjectIconAsync(ProjectViewModel? project)
    {
        project ??= Projects.SelectedProject;
        if (project is null) return;
        try
        {
            var current = project.HasCustomIcon ? project.Model.Icon : null;
            var index = Array.IndexOf(ProjectIconCycle, current);
            var next = ProjectIconCycle[(index + 1) % ProjectIconCycle.Length];
            var result = await _projects.SetIconAsync(project.Id, next);
            project.ApplyIcon(result.Icon);
            OnPropertyChanged(nameof(WorkspaceIcon));
            StatusText = string.IsNullOrEmpty(result.Icon)
                ? $"已清除「{project.Name}」的项目图标"
                : $"「{project.Name}」项目图标：{result.Icon}";
        }
        catch (Exception ex)
        {
            StatusText = "设置项目图标失败：" + ex.Message;
        }
    }

    /// <summary>Sidebar "在资源管理器打开": uses the hostd system-editor service, never a shell call.</summary>
    [RelayCommand]
    private async Task OpenProjectFolderAsync(ProjectViewModel? project)
    {
        project ??= Projects.SelectedProject;
        if (project is null) return;
        Settings.SystemEditors.TargetPath = project.PrimaryRoot;
        await Settings.SystemEditors.OpenInFileManagerAsync();
        StatusText = Settings.SystemEditors.StatusText;
    }

    /// <summary>
    /// Deep-link entry point: <c>workspace/open</c> confirms in an independent window and opens a
    /// session there; <c>oauth/callback</c> is attributed by hostd.
    /// </summary>
    public async Task HandleDeepLinkAsync(DeepLink link, CancellationToken ct = default)
    {
        switch (link.Kind)
        {
            case DeepLinkKind.WorkspaceOpen:
                if (link.Path is not { Length: > 0 } path) return;
                bool confirmed;
                try
                {
                    confirmed = await _presenter.ConfirmOpenWorkspaceAsync(path, ct);
                }
                catch (Exception ex)
                {
                    StatusText = "打开工作区窗口失败：" + ex.Message;
                    return;
                }

                if (!confirmed)
                {
                    StatusText = "已取消打开工作区：" + path;
                    return;
                }

                await OpenWorkspaceAsync(path, ct);
                break;

            case DeepLinkKind.OAuthCallback:
                var state = link.Parameters.TryGetValue("state", out var value) ? value : string.Empty;
                var code = link.Parameters.TryGetValue("code", out var forwarded) ? forwarded : null;
                await ForwardOAuthCallbackAsync(state, code, ct);
                break;
        }
    }

    /// <summary>Create + subscribe a session on an explicit workspace path (deep link).</summary>
    public async Task<bool> OpenWorkspaceAsync(string path, CancellationToken ct = default)
    {
        if (!IsConnected)
        {
            StatusText = "未连接 hostd，无法打开工作区";
            return false;
        }

        var prevId = Session.HasSession ? Session.SessionId : null;
        IsBusy = true;
        try
        {
            var info = await _sessions.CreateAsync(null, path, ct: ct);
            if (!string.IsNullOrEmpty(prevId) && !string.Equals(prevId, info.SessionId, StringComparison.Ordinal))
            {
                try { await _sessions.UnsubscribeAsync(prevId, ct); } catch { /* best effort */ }
            }
            await _sessions.SubscribeAsync(info.SessionId, ct);
            await Session.LoadAsync(info, ct);
            Composer.Clear();
            Composer.IsEnabled = true;
            await LoadComposerModelsAsync(ct);
            StatusText = $"已打开工作区 {path} · 会话 {info.SessionId}";
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "打开工作区失败：" + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ForwardOAuthCallbackAsync(string state, string? code = null, CancellationToken ct = default)
    {
        try
        {
            var poll = await _authModels.NotifyCallbackAsync(state, code, ct: ct);
            StatusText = string.Equals(poll.State, "done", StringComparison.Ordinal)
                ? $"OAuth 回调已归因：{poll.Account ?? "已登录"}"
                : "OAuth 回调已转发给 hostd，等待授权完成";
        }
        catch (Exception ex)
        {
            StatusText = "OAuth 回调转发失败：" + ex.Message;
        }
    }

    private void OnProjectSelected(ProjectViewModel project)
    {
        _ = LoadProjectAsync(project);
    }

    private async Task LoadProjectAsync(ProjectViewModel project)
    {
        try
        {
            await Tasks.LoadAsync(project.Id);
            Tasks.ApplyPinnedIds(Layout.PinnedTaskIds);
            Projects.SyncTasks(Tasks.Items, Tasks.SearchQuery);
            StatusText = $"项目：{project.Name} · {Tasks.CountLabel}";
            if (IsFilesPanelVisible && HasFiles) await Files.LoadAsync();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    /// <summary>Coalesced sidebar reload: one refresh per burst of index events.</summary>
    private async void ScheduleSidebarRefresh(string reason)
    {
        _sidebarReason = reason;
        Interlocked.Exchange(ref _sidebarDirty, 1);
        if (Interlocked.Exchange(ref _sidebarRefreshPending, 1) != 0) return;
        try
        {
            await Task.Delay(150);
            _dispatcher.Post(() => _ = RefreshSidebarAsync());
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Debug, "sidebar refresh scheduling failed: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _sidebarRefreshPending, 0);
        }
    }

    private async Task RefreshSidebarAsync()
    {
        while (true)
        {
            if (_sidebarRefreshing) return;
            if (Interlocked.Exchange(ref _sidebarDirty, 0) == 0) return;

            _sidebarRefreshing = true;
            var reason = _sidebarReason;
            try
            {
                await Projects.RefreshAsync();
                await Tasks.RefreshAsync();
                Projects.SyncTasks(Tasks.Items, Tasks.SearchQuery);
                await Groups.LoadAsync();
                await ProjectData.LoadRemovedAsync();
                StatusText = $"侧栏已更新（{reason}）· {Tasks.CountLabel}";
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
            finally
            {
                _sidebarRefreshing = false;
            }
        }
    }

    /// <summary>Remove the selected project (soft delete; the folder on disk stays).</summary>
    [RelayCommand]
    private async Task RemoveSelectedProjectAsync()
    {
        var project = Projects.SelectedProject;
        if (project is null) return;
        await RemoveProjectAsync(project.Id);
    }

    /// <summary>
    /// Soft-remove one project by id. Callers that already hold the id do not depend on the
    /// mutable sidebar selection, which makes the operation deterministic while index events are
    /// still refreshing the tree (the Windows E2E flake).
    /// </summary>
    /// <summary>Create a project (used by the E2E ordering fix and workspace pickers).</summary>
    public async Task<Project?> CreateProjectAsync(string name, IReadOnlyList<string> roots)
    {
        try
        {
            var project = await _projects.CreateAsync(name, roots);
            await Projects.LoadAsync();
            StatusText = "已创建项目 " + project.Name;
            return project;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "创建项目失败：" + ex.Message;
            return null;
        }
    }

    public async Task<bool> RemoveProjectAsync(string projectId)
    {
        var removed = await ProjectData.RemoveProjectAsync(projectId);
        await Projects.LoadAsync();
        if (Projects.Projects.Count > 0) Projects.Select(Projects.Projects[0]);
        StatusText = ProjectData.StatusText;
        return removed;
    }

    /// <summary>Admit the current task list to task groups (system tasks use hostd defaults).</summary>
    [RelayCommand]
    private async Task SyncTaskGroupsAsync()
    {
        var workspace = Projects.SelectedProject?.PrimaryRoot;
        if (string.IsNullOrEmpty(workspace)) return;
        var refs = Tasks.Items
            .Select(task => new TaskGroupTaskRefDto
            {
                HostId = "local",
                WorkspacePath = workspace,
                TaskId = task.TaskId,
            })
            .ToArray();
        await Groups.AdmitAsync(refs);
        StatusText = Groups.StatusText;
    }

    [RelayCommand]
    private async Task RestoreProjectAsync(RemovedProjectViewModel? project)
    {
        await ProjectData.RestoreAsync(project);
        await Projects.LoadAsync();
        StatusText = ProjectData.StatusText;
    }

    [RelayCommand]
    private async Task PurgeProjectDataAsync(RemovedProjectViewModel? project)
    {
        await ProjectData.PurgeAsync(project);
        StatusText = ProjectData.StatusText;
    }

    private void OnSettingsModelsChanged() =>
        _dispatcher.Post(() => _ = LoadComposerModelsAsync());

    /// <summary>Status-bar memory readouts: host RSS (agent status) and the app working set.</summary>
    private void RefreshMemoryLabels()
    {
        try
        {
            var rss = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
            AppMemoryLabel = $"app {rss:0} MB";
        }
        catch (Exception)
        {
            AppMemoryLabel = "app —";
        }

        StatusBar.SetMemory(HostMemoryLabel, AppMemoryLabel);
    }
}
