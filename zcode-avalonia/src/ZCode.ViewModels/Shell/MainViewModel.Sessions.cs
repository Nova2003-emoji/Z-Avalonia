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
    /// <summary>
    /// Activate the session a notification points at: resume it through `session.create`
    /// (draftSessionId), subscribe, and load its transcript. Returns false when it cannot open.
    /// </summary>
    public async Task<bool> ActivateSessionAsync(string? sessionId, string? workspacePath = null,
        CancellationToken ct = default)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(sessionId)) return false;
        if (string.Equals(Session.SessionId, sessionId, StringComparison.Ordinal))
        {
            await ReportNotificationFocusAsync(true, ct);
            StatusText = "已切换到通知会话";
            return true;
        }

        var prevId = Session.HasSession ? Session.SessionId : null;
        try
        {
            var info = await _sessions.CreateAsync(
                projectId: null,
                workspacePath: workspacePath,
                title: null,
                mode: null,
                draftSessionId: sessionId,
                ct: ct);
            if (!string.IsNullOrEmpty(prevId) && !string.Equals(prevId, info.SessionId, StringComparison.Ordinal))
            {
                try { await _sessions.UnsubscribeAsync(prevId, ct); } catch { /* best effort */ }
            }
            await _sessions.SubscribeAsync(info.SessionId, ct);
            await Session.LoadAsync(info, ct);
            await ReportNotificationFocusAsync(true, ct);
            StatusText = $"已切换到通知会话 {info.SessionId}";
            ScheduleSidebarRefresh("notification");
            return true;
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Warning, "activate session failed: " + ex.Message);
            StatusText = "切换通知会话失败：" + ex.Message;
            return false;
        }
    }

    public bool CanNavigateSessionBack => _sessionHistoryIndex > 0;

    public bool CanNavigateSessionForward =>
        _sessionHistoryIndex >= 0 && _sessionHistoryIndex < _sessionHistory.Count - 1;

    private void RecordSessionVisit(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || _navigatingHistory) return;
        if (_sessionHistoryIndex >= 0 &&
            _sessionHistoryIndex < _sessionHistory.Count &&
            string.Equals(_sessionHistory[_sessionHistoryIndex], sessionId, StringComparison.Ordinal))
        {
            return;
        }

        if (_sessionHistoryIndex < _sessionHistory.Count - 1)
        {
            _sessionHistory.RemoveRange(_sessionHistoryIndex + 1, _sessionHistory.Count - _sessionHistoryIndex - 1);
        }

        _sessionHistory.Add(sessionId);
        if (_sessionHistory.Count > 30)
        {
            _sessionHistory.RemoveAt(0);
        }

        _sessionHistoryIndex = _sessionHistory.Count - 1;
        NotifySessionHistoryChanged();
    }

    private void NotifySessionHistoryChanged()
    {
        OnPropertyChanged(nameof(CanNavigateSessionBack));
        OnPropertyChanged(nameof(CanNavigateSessionForward));
        NavigateSessionBackCommand.NotifyCanExecuteChanged();
        NavigateSessionForwardCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanNavigateSessionBack))]
    private async Task NavigateSessionBackAsync()
    {
        if (!CanNavigateSessionBack) return;
        await NavigateToHistoryIndexAsync(_sessionHistoryIndex - 1);
    }

    [RelayCommand(CanExecute = nameof(CanNavigateSessionForward))]
    private async Task NavigateSessionForwardAsync()
    {
        if (!CanNavigateSessionForward) return;
        await NavigateToHistoryIndexAsync(_sessionHistoryIndex + 1);
    }

    private async Task NavigateToHistoryIndexAsync(int index)
    {
        if (index < 0 || index >= _sessionHistory.Count) return;
        var sessionId = _sessionHistory[index];
        _sessionHistoryIndex = index;
        NotifySessionHistoryChanged();

        var existing = Tasks.Items.FirstOrDefault(t =>
            string.Equals(t.TaskId, sessionId, StringComparison.Ordinal));
        var target = existing ?? new TaskItemViewModel(new TaskItem(
            sessionId,
            Projects.SelectedProject?.Id ?? string.Empty,
            sessionId,
            "idle",
            null,
            DateTimeOffset.UtcNow,
            false,
            false));

        CloseSettings();
        _navigatingHistory = true;
        try
        {
            await OpenTaskAsync(target);
        }
        finally
        {
            _navigatingHistory = false;
        }
    }

    [RelayCommand]
    private async Task SelectTaskAsync(TaskItemViewModel? task)
    {
        if (task is null) return;
        // Selecting raises Tasks.SelectedTask → OnTasksPropertyChanged; suppress that path so the
        // session is opened exactly once (the previous code raced two OpenTaskAsync calls).
        _suppressTaskSelectionOpen = true;
        try
        {
            Tasks.SelectedTask = task;
        }
        finally
        {
            _suppressTaskSelectionOpen = false;
        }
        await OpenTaskAsync(task);
    }

    [RelayCommand]
    private async Task NewSessionAsync() => await NewSessionInProjectAsync(Projects.SelectedProject);

    [RelayCommand]
    public async Task NewSessionInProjectAsync(ProjectViewModel? project)
    {
        CloseSettings();
        if (!IsConnected) return;

        var prevId = Session.HasSession ? Session.SessionId : null;
        IsBusy = true;
        try
        {
            if (project is not null) Projects.SelectedProject = project;
            // Send both projectId and workspacePath: hostd resolves either form (§4.4).
            var info = await _sessions.CreateAsync(project?.Id, project?.PrimaryRoot, mode: DefaultSessionMode);
            if (!string.IsNullOrEmpty(prevId) && !string.Equals(prevId, info.SessionId, StringComparison.Ordinal))
            {
                try { await _sessions.UnsubscribeAsync(prevId); } catch { /* best effort */ }
            }
            await _sessions.SubscribeAsync(info.SessionId);
            await Session.LoadAsync(info);
            Tasks.SetActiveTask(info.SessionId);

            Composer.Clear();
            Composer.IsEnabled = true;
            await LoadComposerModelsAsync();
            ScheduleSidebarRefresh("session.create");
            StatusText = $"新会话 {info.SessionId} · {Session.WindowLabel}";
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "创建会话失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LoadOlderAsync()
    {
        IsSessionMenuOpen = false;
        if (!Session.HasMoreBefore || Session.IsLoadingOlder) return;

        try
        {
            bool loaded = await Session.LoadOlderAsync();
            StatusText = loaded ? $"向上翻页：{Session.WindowLabel}" : "已经到最早的一行";
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "翻页失败：" + ex.Message;
        }
    }

    /// <summary>Bound to the send button / Enter: takes text from the composer, then sends.</summary>
    [RelayCommand]
    private void Send() => Composer.SendCommand.Execute(null);

    [RelayCommand]
    private async Task StopAsync()
    {
        IsSessionMenuOpen = false;
        try
        {
            await Session.StopAsync();
            StatusText = "已请求停止当前回合";
        }
        catch (Exception ex)
        {
            StatusText = "停止失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        IsSessionMenuOpen = false;
        if (!Session.HasSession) return;

        string? title;
        try
        {
            title = await _presenter.ShowRenameAsync(Session.Title);
        }
        catch (Exception ex)
        {
            StatusText = "重命名窗口失败：" + ex.Message;
            return;
        }

        if (string.IsNullOrWhiteSpace(title) || string.Equals(title, Session.Title, StringComparison.Ordinal)) return;

        try
        {
            await Session.RenameAsync(title.Trim());
            StatusText = "已重命名会话";
        }
        catch (Exception ex)
        {
            StatusText = "重命名失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        IsSessionMenuOpen = false;
        string? query;
        try
        {
            query = await _presenter.ShowSearchAsync(_lastSearch ?? string.Empty);
        }
        catch (Exception ex)
        {
            StatusText = "搜索窗口失败：" + ex.Message;
            return;
        }

        if (string.IsNullOrWhiteSpace(query)) return;

        _lastSearch = query.Trim();
        SearchRequested?.Invoke(_lastSearch);
        StatusText = $"搜索：{_lastSearch}";
    }

    /// <summary>
    /// Manual IME/UI check for the permission window without needing the Rust host.
    /// Shows the real window and reports the chosen option; no RPC round-trip.
    /// </summary>
    [RelayCommand]
    private async Task ShowPermissionDemoAsync()
    {
        var demoId = "demo-" + Guid.NewGuid().ToString("N")[..6];
        var request = new PermissionRequest(
            demoId,
            demoId,
            PermissionKind.Permission,
            Session.SessionId ?? "sess_demo",
            "shell",
            "medium",
            "演示：允许在 Mock 工作区执行 `git status` 吗？（可试中文输入）",
            [
                new PermissionOption("allow_once", "允许一次", "allow_once"),
                new PermissionOption("allow_session", "本会话允许", "allow_session"),
                new PermissionOption("deny", "拒绝", "deny"),
            ],
            DateTimeOffset.UtcNow.AddMinutes(5));

        var decision = await _presenter.ShowPermissionAsync(new PermissionDialogViewModel(request));
        StatusText = decision is null ? "权限弹窗已取消" : $"权限弹窗选择：{decision.OptionId}";
    }

    /// <summary>Load the model catalog for the composer (session-scoped selection).</summary>
    public async Task LoadComposerModelsAsync(CancellationToken ct = default)
    {
        try
        {
            var models = await _authModels.ListModelsAsync(Session.SessionId, ct);
            Session.Cards.SetModelCatalog(models);
            Composer.SetModels(models, Session.Model);
            if (!string.IsNullOrEmpty(Session.Mode)) Composer.SetMode(Session.Mode);
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Debug, "model.list failed: " + ex.Message);
        }
    }

    private void OnComposerSend(string text) => _ = SendTextAsync(text);

    private async Task SendTextAsync(string text)
    {
        if (!Session.HasSession)
        {
            StatusText = "没有活动会话";
            return;
        }

        var attachments = Composer.PendingAttachments.ToArray();
        if (!string.IsNullOrWhiteSpace(Session.SessionId))
        {
            _latestUserPromptBySession[Session.SessionId] = text;
            _decisionGate.ResetCircuitBreaker(Session.SessionId);
        }
        try
        {
            var receipt = await Session.SendAsync(text, attachments);
            if (receipt.Accepted)
            {
                Composer.ClearAttachments();
                ScheduleSidebarRefresh("session.send");
            }
            StatusText = receipt.Accepted
                ? $"已发送 {receipt.TurnId}{(attachments.Length > 0 ? $" · {attachments.Length} 个附件" : string.Empty)}"
                : "发送被本地服务拒绝";
        }
        catch (RpcException ex)
        {
            LastError = ex.Message;
            StatusText = ex.DomainCode switch
            {
                DomainErrorCodes.AgentStarting => "agent 正在启动，请稍后重试",
                DomainErrorCodes.AgentNotReady => "agent 尚未就绪",
                DomainErrorCodes.AgentExited => "agent 已退出",
                _ => "发送失败：" + ex.Message,
            };
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "发送失败：" + ex.Message;
        }
    }

    /// <summary>Upload a local file and add its committed ref to the composer.</summary>
    public async Task<bool> AddAttachmentAsync(string filePath)
    {
        if (Session.SessionId is not { Length: > 0 } sessionId)
        {
            StatusText = "没有活动会话，无法添加附件";
            return false;
        }
        if (_attachments is null)
        {
            StatusText = "附件服务不可用";
            return false;
        }

        try
        {
            StatusText = "正在上传附件…";
            var uploaded = await _attachments.UploadFileAsync(sessionId, filePath);
            Composer.AddAttachment(uploaded.ToRef());
            StatusText = $"已添加附件：{uploaded.FileName}（{uploaded.TotalBytes / 1024.0:0.#} KiB，{uploaded.Chunks} 分块）";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = "附件上传失败：" + ex.Message;
            return false;
        }
    }

    public void RemoveAttachment(AttachmentRefDto? attachment) => Composer.RemoveAttachment(attachment);

    /// <summary>Files changed by the newest turn (or the supplied checkpoint).</summary>
    public async Task<SessionFileChangesResult?> LoadFileChangesAsync(SessionCheckpointTarget? target = null)
    {
        try
        {
            var result = await Session.GetFileChangesAsync(target);
            StatusText = result.Files == 0
                ? "当前 checkpoint 没有文件改动"
                : $"文件改动：{result.Files} 个文件 +{result.Additions} -{result.Deletions}";
            return result;
        }
        catch (Exception ex)
        {
            StatusText = "读取文件改动失败：" + ex.Message;
            return null;
        }
    }

    public async Task<SessionRewindPreviewResult?> PreviewRewindAsync(SessionCheckpointTarget? target = null)
    {
        try
        {
            var result = await Session.PreviewRewindAsync(target);
            StatusText = result.CanApply
                ? $"可回退：恢复 {result.SafeFiles.Length} 个文件"
                : $"无法回退：{result.UnsafeFiles.Length} 个冲突文件";
            return result;
        }
        catch (Exception ex)
        {
            StatusText = ex.Message.Contains("guard.actionUnavailable", StringComparison.OrdinalIgnoreCase)
                ? "当前轮次没有可回退的文件变更"
                : "读取回退预览失败：" + ex.Message;
            return null;
        }
    }

    public async Task<bool> RewindAsync(SessionCheckpointTarget? target = null)
    {
        try
        {
            var result = await Session.RewindAsync(target);
            StatusText = result.Applied
                ? "文件已恢复到选定 checkpoint"
                : result.Preview is { CanApply: false }
                    ? "回退被拒绝：存在冲突或缺失 checkpoint"
                    : "回退未应用";
            return result.Applied;
        }
        catch (Exception ex)
        {
            StatusText = "回退失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>Seed every assistant card with its turn rate line (history + latest).</summary>
    private async Task LoadTranscriptRatesAsync()
    {
        if (_telemetry is null || Session.SessionId is not { Length: > 0 } sessionId) return;
        try
        {
            var result = await _telemetry.GetTurnMetricsAsync(sessionId).ConfigureAwait(true);
            if (!string.Equals(sessionId, Session.SessionId, StringComparison.Ordinal)) return;
            if (result.Turns.Length > 0) Session.Cards.ApplyTurnMetrics(result.Turns);
            else if (result.Latest is { } latest) Session.Cards.ApplyTurnMetrics(latest);
            if (result.Active is { } active) Session.Cards.ApplyTurnMetrics(active);
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Debug, "turn rate history unavailable: " + ex.Message);
        }
    }

    /// <summary>Copy one transcript card (window owns the clipboard).</summary>
    [RelayCommand]
    private void CopyCard(TranscriptCardViewModel? card)
    {
        if (card is null) return;
        var text = card.CopyText;
        if (string.IsNullOrEmpty(text)) return;
        ClipboardTextRequested?.Invoke(text);
        StatusText = card.IsThinking
            ? "已复制思考过程"
            : card.IsAssistant ? "已复制回答" : "已复制消息";
    }

    /// <summary>Fork from a specific card (row id + entity id) instead of the newest turn.</summary>
    [RelayCommand]
    private void ForkCard(TranscriptCardViewModel? card)
    {
        if (card is null) return;
        ForkRequested?.Invoke(CheckpointFor(card));
    }

    /// <summary>Rewind files to a specific card's checkpoint via preview + confirmation (P0-4).</summary>
    [RelayCommand]
    private void RewindCard(TranscriptCardViewModel? card)
    {
        if (card is null) return;
        RewindRequested?.Invoke(CheckpointFor(card));
    }

    /// <summary>Open the right drawer on the real tool detail surface (P0-5).</summary>
    [RelayCommand]
    private void OpenCardDetail(TranscriptCardViewModel? card)
    {
        if (card is not null)
        {
            ToolDetail.LoadFrom(card);
        }
        Layout.RightDrawerOpen = true;
        Layout.RightDrawerTab = "tool";
        ApplyRightDrawerTab("tool");
        StatusText = card is null
            ? "已打开工具详情"
            : $"已在右侧抽屉打开 {ToolDetail.ToolName} 详情";
    }

    [RelayCommand]
    private void CopyToolDetail()
    {
        var text = ToolDetail.CopyText;
        if (string.IsNullOrEmpty(text)) return;
        ClipboardTextRequested?.Invoke(text);
        StatusText = $"已复制 {ToolDetail.ToolName} 详情";
    }

    private static SessionCheckpointTarget? CheckpointFor(TranscriptCardViewModel? card) =>
        card is { RowId: > 0 }
            ? new SessionCheckpointTarget { RowId = card.RowId, EntityId = card.PartId }
            : null;

    /// <summary>Answer the inline approval card without leaving the timeline.</summary>
    [RelayCommand]
    private void ResolvePendingApproval(PendingApprovalOption? option)
    {
        if (option is null || PendingApproval is not { } pending) return;
        if (_coordinator.ResolveInline(pending.RequestId, option.OptionId))
        {
            StatusText = $"已选择：{option.Label}";
        }
    }

    /// <summary>Fork a new session from the newest assistant reply (the host picks the row).</summary>
    public async Task<SessionForkResult?> ForkAsync(SessionCheckpointTarget? target = null)
    {
        try
        {
            var result = await Session.ForkAsync(target);
            StatusText = $"已分叉新会话：{result.SessionId}";
            if (!string.IsNullOrWhiteSpace(result.SessionId))
            {
                // Land on the fork so the user keeps working in the new branch instead of the old one.
                await OpenForkedSessionAsync(result.SessionId);
            }
            ScheduleSidebarRefresh("session.fork");
            return result;
        }
        catch (Exception ex)
        {
            StatusText = "分叉失败：" + ex.Message;
            return null;
        }
    }

    /// <summary>Switch the transcript to a freshly forked session (keeps the fork's own title/workspace).</summary>
    private async Task OpenForkedSessionAsync(string sessionId)
    {
        var seq = Interlocked.Increment(ref _openSessionSeq);
        var prevId = Session.HasSession ? Session.SessionId : null;

        // The fork inherits the *current session's* project. Only trust the sidebar's selection when
        // it really is the current session; otherwise a stale selection would file the fork under
        // another project.
        var selected = Tasks.SelectedTask;
        var sourceProjectId = selected is not null && !string.IsNullOrEmpty(prevId) &&
                              string.Equals(selected.TaskId, prevId, StringComparison.Ordinal)
            ? selected.ProjectId
            : null;
        var projectId = !string.IsNullOrWhiteSpace(sourceProjectId)
            ? sourceProjectId
            : Projects.SelectedProject?.Id ?? string.Empty;
        var workspace = !string.IsNullOrWhiteSpace(Session.WorkspacePath)
            ? Session.WorkspacePath
            : Projects.Projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal))?.PrimaryRoot
              ?? Projects.SelectedProject?.PrimaryRoot
              ?? string.Empty;
        var info = new SessionInfo(
            sessionId,
            projectId,
            workspace,
            "分叉会话",
            Session.Model ?? string.Empty,
            Session.Mode ?? DefaultSessionMode ?? string.Empty);
        try
        {
            if (!string.IsNullOrEmpty(prevId) && !string.Equals(prevId, sessionId, StringComparison.Ordinal))
            {
                try { await _sessions.UnsubscribeAsync(prevId); } catch { /* best effort */ }
                if (Volatile.Read(ref _openSessionSeq) != seq) return;
            }
            await _sessions.SubscribeAsync(sessionId);
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            await Session.LoadAsync(info);
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            await LoadTranscriptRatesAsync();
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            Tasks.SetActiveTask(sessionId);
            if (!string.IsNullOrEmpty(Session.Mode)) Composer.SetMode(Session.Mode);
            await LoadComposerModelsAsync();
            StatusText = $"已分叉新会话：{sessionId}";
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Warning, "open forked session failed: " + ex.Message);
            StatusText = $"已分叉新会话：{sessionId}（打开失败：{ex.Message}）";
        }
    }

    private void OnComposerModelSelected(ModelDescriptor model) => _ = SwitchModelAsync(model, Composer.SelectedReasoningLevel);

    private void OnComposerReasoningLevelChanged(ModelDescriptor model, string level) =>
        _ = SwitchModelAsync(model, level, isReasoningOnly: true);

    private async Task SwitchModelAsync(ModelDescriptor model, string? thoughtLevel = null, bool isReasoningOnly = false)
    {
        if (!Session.HasSession || Session.SessionId is not { Length: > 0 } sessionId)
        {
            StatusText = "请先创建会话再切换模型（model.select 需要 sessionId）";
            return;
        }

        Composer.IsModelSwitching = true;
        try
        {
            var selection = await _authModels.SelectAsync(model.ProviderId, model.ModelId, "session", sessionId, thoughtLevel);
            Composer.ConfirmModelSelection();
            var friendlyModel = ModelDisplayFormatter.Format(
                string.IsNullOrEmpty(selection.ProviderId)
                    ? $"{model.ProviderId}/{model.ModelId}"
                    : $"{selection.ProviderId}/{selection.ModelId}",
                Composer.Models);
            StatusText = isReasoningOnly && !string.IsNullOrWhiteSpace(thoughtLevel)
                ? $"思考深度已切换：{ComposerViewModel.FormatReasoningLevel(thoughtLevel)}（{friendlyModel}）"
                : $"模型已切换：{friendlyModel}";
            // Keep Session.Model as the raw "{providerId}/{modelId}" identity key so
            // Composer.SetModels(models, Session.Model) can always match it back.
            Session.Model = string.IsNullOrEmpty(selection.ProviderId)
                ? $"{model.ProviderId}/{model.ModelId}"
                : $"{selection.ProviderId}/{selection.ModelId}";
        }
        catch (Exception ex)
        {
            if (isReasoningOnly) Composer.RevertReasoningLevel();
            else Composer.RevertModelSelection();
            var friendlyError = HumanizeErrorText(ex.Message);
            LastError = "切换模型失败：" + friendlyError;
            StatusText = "切换模型失败：" + friendlyError;
        }
        finally
        {
            Composer.IsModelSwitching = false;
        }
    }

    private void OnComposerModeChanged(string mode) => _ = SwitchModeAsync(mode);

    private async Task SwitchModeAsync(string mode)
    {
        if (!Session.HasSession || Session.SessionId is not { Length: > 0 } sessionId)
        {
            StatusText = "请先创建会话再切换模式";
            return;
        }

        try
        {
            await _sessions.SetModeAsync(sessionId, mode);
            Composer.ConfirmMode();
            StatusText = $"模式：{mode}";
            Session.Mode = mode;
        }
        catch (Exception ex)
        {
            Composer.RevertMode();
            LastError = "切换模式失败：" + ex.Message;
            StatusText = "切换模式失败：" + ex.Message;
        }
    }

    private void ApplyAgentStatus(AgentStatus status)
    {
        HostMemoryLabel = status.RssMb > 0 ? $"host {status.RssMb:0} MB" : "host —";
        StatusBar.SetMemory(HostMemoryLabel, AppMemoryLabel);
        RefreshMemoryLabels();
        AgentStatusText = status.State switch
        {
            AgentState.Ready =>
                $"agent ready · pid {status.Pid?.ToString() ?? "—"} · {status.RssMb:0} MB · {status.Workspaces} workspace",
            AgentState.Starting => "agent starting…",
            AgentState.Degraded => "agent degraded" + (status.LastError is null ? "" : " · " + status.LastError),
            AgentState.Exited => "agent exited" + (status.LastError is null ? "" : " · " + status.LastError),
            _ => "agent cold",
        };

        switch (status.State)
        {
            case AgentState.Exited:
            case AgentState.Cold:
                // Idle reaping or a crash: resident deltas are dead, but the transcript window is
                // still valid. The next send cold-starts the agent; the re-subscribe then replays a
                // snapshot so the session never goes blank.
                if (!_agentLost && IsConnected)
                {
                    StatusText = status.State == AgentState.Exited
                        ? "agent 已退出（空闲回收或异常），会话内容保留；发送消息会自动冷启动"
                        : "agent 已回收空闲进程，发送消息会自动冷启动";
                }

                _agentLost = status.State == AgentState.Exited || _agentLost;
                // The process is gone: its turn can never complete and its prompts can never be
                // answered. End the spinner, drop the stale inline approval, and release every
                // pending interaction so a cold-restart does not resurface a dead prompt.
                Session.FinishStreaming();
                PendingApproval = null;
                _coordinator.CancelAll(status.State == AgentState.Exited ? "agent-exited" : "agent-cold");
                break;

            case AgentState.Ready:
                if (_agentLost)
                {
                    _agentLost = false;
                    StatusText = "agent 已就绪，正在恢复会话…";
                    if (Session.SessionId is { Length: > 0 } sessionId) _ = RecoverSessionAsync(sessionId);
                }

                break;
        }
    }

    /// <summary>
    /// Re-subscribe + reload after the agent restarted (idle reap, crash, logEpoch change). The
    /// subscription returns a fresh snapshot, which <see cref="SessionViewModel.ApplySnapshot"/>
    /// renders, so an idle-recycled session is never left blank.
    /// </summary>
    private async Task RecoverSessionAsync(string sessionId)
    {
        if (!IsConnected) return;
        if (Session.SessionId is { Length: > 0 } active &&
            !string.Equals(active, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await _sessions.SubscribeAsync(sessionId);
            await Session.LoadInitialAsync();
            StatusText = $"会话已恢复 · {Session.WindowLabel}";
        }
        catch (RpcException ex)
        {
            StatusText = ex.DomainCode switch
            {
                DomainErrorCodes.AgentStarting => "agent 正在启动，稍后重试",
                DomainErrorCodes.AgentNotReady => "agent 尚未就绪",
                _ => "会话恢复失败：" + ex.Message,
            };
        }
        catch (Exception ex)
        {
            StatusText = "会话恢复失败：" + ex.Message;
        }
    }

    /// <summary>
    /// Drop an inline approval (and any other session's queued prompts) when the shell moves to the
    /// session <paramref name="activeSessionId"/> (null = nothing to keep). The prompt belongs to the
    /// session that raised it; keeping it on screen would answer the wrong session.
    /// </summary>
    private void CancelApprovalsForOtherSessions(string? activeSessionId)
    {
        // A pending inline card belongs to the session that raised it; a switch always invalidates it.
        if (PendingApproval is { } pending &&
            !string.Equals(pending.Request.SessionId, activeSessionId, StringComparison.Ordinal))
        {
            PendingApproval = null;
        }

        // Ask the coordinator to abandon every prompt that is not for the session we are opening.
        if (activeSessionId is { Length: > 0 }) _coordinator.CancelForSessionExcept(activeSessionId);
        else _coordinator.CancelAll("session-switch");
    }

    private void OnPinnedTasksChanged() =>
        Tasks.ApplyPinnedIds(Layout.PinnedTaskIds);

    private void OnTaskPinToggleRequested(TaskItemViewModel task) =>
        Layout.SetTaskPinned(task.TaskId, task.IsPinned);

    private void OnTasksPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskListViewModel.HasSearchQuery))
        {
            OnPropertyChanged(nameof(IsSidebarSearchVisible));
            OnPropertyChanged(nameof(SidebarSearchAnimatedHeight));
            OnPropertyChanged(nameof(SidebarSearchOpacity));
            return;
        }
        if (e.PropertyName != nameof(TaskListViewModel.SelectedTask)) return;
        if (_suppressTaskSelectionOpen) return;
        if (Tasks.SelectedTask is { } task) _ = OpenTaskAsync(task);
    }

    /// <summary>Switch the active transcript to the selected task's session (P0-2/P0-3).</summary>
    public async Task OpenTaskAsync(TaskItemViewModel? task)
    {
        if (task is null || string.IsNullOrWhiteSpace(task.TaskId)) return;
        CloseSettings();

        // Bump FIRST, before any early return: on a rapid A → B → A sequence the final A click
        // must invalidate the still-in-flight B open (otherwise B wins and the UI shows B).
        var seq = Interlocked.Increment(ref _openSessionSeq);
        if (string.Equals(Session.SessionId, task.TaskId, StringComparison.Ordinal)) return;

        // Leaving a session: its approvals and its predicted continuation no longer apply.
        CancelApprovalsForOtherSessions(task.TaskId);
        Composer.ClearPrediction();

        // Resolve the workspace from the task's own project (a sidebar row can belong to a project
        // that is not the current selection), falling back to the selected project.
        var workspace = Projects.Projects
            .FirstOrDefault(proj => string.Equals(proj.Id, task.ProjectId, StringComparison.Ordinal))
            ?.PrimaryRoot ?? Projects.SelectedProject?.PrimaryRoot ?? string.Empty;
        var info = new SessionInfo(
            task.TaskId,
            task.ProjectId,
            workspace,
            task.Title,
            Session.Model ?? string.Empty,
            Session.Mode ?? DefaultSessionMode ?? string.Empty);
        var prevId = Session.HasSession ? Session.SessionId : null;
        try
        {
            if (!string.IsNullOrEmpty(prevId))
            {
                try { await _sessions.UnsubscribeAsync(prevId); } catch { /* best effort */ }
                if (Volatile.Read(ref _openSessionSeq) != seq) return;
            }
            await _sessions.SubscribeAsync(info.SessionId);
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            await Session.LoadAsync(info);
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            await LoadTranscriptRatesAsync();
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            Tasks.SetActiveTask(info.SessionId);
            Tasks.SetUnread(task.TaskId, false);
            if (!string.IsNullOrEmpty(Session.Mode)) Composer.SetMode(Session.Mode);
            await LoadComposerModelsAsync();
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            await RefreshContextPanelsAsync("task");
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            StatusText = $"已切换会话：{task.DisplayTitle}";
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            StatusText = "切换会话失败：" + ex.Message;
        }
    }

    /// <summary>Rename a specific sidebar task (even if it is not the active session).</summary>
    [RelayCommand]
    private async Task RenameTaskAsync(TaskItemViewModel? task)
    {
        if (task is null || string.IsNullOrWhiteSpace(task.TaskId)) return;
        string? title;
        try
        {
            title = await _presenter.ShowRenameAsync(task.Title);
        }
        catch (Exception ex)
        {
            StatusText = "重命名窗口失败：" + ex.Message;
            return;
        }

        if (string.IsNullOrWhiteSpace(title) || string.Equals(title.Trim(), task.Title, StringComparison.Ordinal))
        {
            return;
        }

        var trimmed = title.Trim();
        try
        {
            await _sessions.SetTitleAsync(task.TaskId, trimmed);
            Tasks.ApplyTitle(task.TaskId, trimmed);
            if (string.Equals(Session.SessionId, task.TaskId, StringComparison.Ordinal))
            {
                Session.Title = trimmed;
            }
            StatusText = $"已重命名会话：{trimmed}";
        }
        catch (Exception ex)
        {
            StatusText = "重命名失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private void RequestDeleteTask(TaskItemViewModel? task)
    {
        if (task is null) return;
        DeleteTaskRequested?.Invoke(task);
    }

    /// <summary>Delete a confirmed session/task and cleanly switch or reset if it was active.</summary>
    public async Task DeleteTaskAsync(TaskItemViewModel? task)
    {
        if (task is null || string.IsNullOrWhiteSpace(task.TaskId)) return;
        var deletedId = task.TaskId;
        var wasActive = string.Equals(Session.SessionId, deletedId, StringComparison.Ordinal);
        var workspace = Projects.Projects
            .FirstOrDefault(proj => string.Equals(proj.Id, task.ProjectId, StringComparison.Ordinal))
            ?.PrimaryRoot ?? Projects.SelectedProject?.PrimaryRoot;
        try
        {
            await _tasks.DeleteAsync(deletedId, workspace);
            Tasks.RemoveLocal(deletedId);
            if (wasActive)
            {
                // Stop an in-flight turn and drop the subscription *before* clearing/switching, so
                // late stream frames from the deleted session cannot land in the next transcript.
                if (Session.IsStreaming)
                {
                    try { await Session.StopAsync(); } catch { /* best effort */ }
                }
                try { await _sessions.UnsubscribeAsync(deletedId); } catch { /* best effort */ }
                Interlocked.Increment(ref _openSessionSeq);
                // The deleted session's approvals and prediction are dead with it.
                CancelApprovalsForOtherSessions(null);
                Composer.ClearPrediction();
                var next = Tasks.Items.FirstOrDefault();
                if (next is not null)
                {
                    await OpenTaskAsync(next);
                }
                else
                {
                    Session.Clear();
                    Tasks.SetActiveTask(null);
                }
            }
            ScheduleSidebarRefresh("task.delete");
            StatusText = $"已删除会话：{task.Title}";
        }
        catch (Exception ex)
        {
            StatusText = "删除会话失败：" + ex.Message;
        }
    }
}
