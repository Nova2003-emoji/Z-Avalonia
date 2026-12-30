using System.ComponentModel;
using ZCode.Domain.Models;
using ZCode.Services;
using ZCode.Services.WebRemote;
using ZCode.ViewModels.Interaction;
using ZCode.ViewModels.Session;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// Live bridge connecting <see cref="LocalWebRemoteServer"/> to the running desktop
/// <see cref="MainViewModel"/>, <see cref="InteractionCoordinator"/>, and host RPC services.
/// Keeps desktop &amp; mobile/web clients synchronized for session transcripts, send/interrupt,
/// and permission approvals.
/// </summary>
public sealed class DesktopWebRemoteBridge : ILocalWebRemoteBridge, IDisposable
{
    private readonly MainViewModel _main;
    private readonly ISessionService _sessions;
    private readonly IProjectService _projects;
    private readonly ITaskService _tasks;
    private readonly IInteractionService _interactions;
    private readonly InteractionCoordinator _coordinator;
    private readonly IUiDispatcher _dispatcher;
    private int _disposed;

    public DesktopWebRemoteBridge(
        MainViewModel main,
        ISessionService sessions,
        IProjectService projects,
        ITaskService tasks,
        IInteractionService interactions,
        InteractionCoordinator coordinator,
        IUiDispatcher dispatcher)
    {
        _main = main ?? throw new ArgumentNullException(nameof(main));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        _interactions = interactions ?? throw new ArgumentNullException(nameof(interactions));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;

        _sessions.DeltaReceived += OnSessionDelta;
        _sessions.RowReceived += OnSessionRow;
        _sessions.SnapshotReceived += OnSessionSnapshot;
        _sessions.TitleChanged += OnSessionTitleChanged;
        _sessions.IndexChanged += OnSessionIndexChanged;
        _tasks.IndexChanged += OnTaskIndexChanged;
        _coordinator.PromptShown += OnPromptShown;
        _coordinator.PromptResolved += OnPromptResolved;
        _main.Session.PropertyChanged += OnSessionPropertyChanged;
    }

    public event Action<WebRemoteSseEventDto>? EventRaised;

    public async Task<WebRemoteStateDto> GetStateAsync(CancellationToken ct = default)
    {
        var uiSnapshot = await RunOnUiAsync(() =>
        {
            var projects = _main.Projects.Projects
                .Select(p => new WebRemoteProjectDto
                {
                    Id = p.Id,
                    Name = p.Name,
                    PrimaryRoot = p.PrimaryRoot,
                    Icon = p.Model.Icon,
                })
                .ToArray();

            var activeSessionId = _main.Session.SessionId;
            var activeIsStreaming = _main.Session.IsStreaming;
            var sessions = new List<WebRemoteSessionSummaryDto>(_main.Tasks.Items.Count + 1);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var item in _main.Tasks.Items)
            {
                seen.Add(item.TaskId);
                var isActive = !string.IsNullOrEmpty(activeSessionId) &&
                               string.Equals(item.TaskId, activeSessionId, StringComparison.Ordinal);
                sessions.Add(new WebRemoteSessionSummaryDto
                {
                    SessionId = item.TaskId,
                    ProjectId = item.ProjectId,
                    Title = string.IsNullOrWhiteSpace(item.Title) ? item.TaskId : item.Title,
                    Phase = item.Phase,
                    UpdatedAt = item.Model.UpdatedAt,
                    IsActive = isActive,
                    IsStreaming = isActive && activeIsStreaming,
                    Model = isActive ? _main.Session.Model : null,
                    Mode = isActive ? _main.Session.Mode : null,
                });
            }

            if (!string.IsNullOrEmpty(activeSessionId) && seen.Add(activeSessionId))
            {
                sessions.Insert(0, new WebRemoteSessionSummaryDto
                {
                    SessionId = activeSessionId,
                    ProjectId = _main.Projects.SelectedProject?.Id ?? string.Empty,
                    Title = _main.Session.DisplayTitle,
                    Phase = activeIsStreaming ? "running" : "idle",
                    UpdatedAt = DateTimeOffset.UtcNow,
                    IsActive = true,
                    IsStreaming = activeIsStreaming,
                    Model = _main.Session.Model,
                    Mode = _main.Session.Mode,
                });
            }

            return (
                Connected: _main.IsConnected,
                ActiveSessionId: activeSessionId,
                IsStreaming: activeIsStreaming,
                Projects: projects,
                Sessions: sessions);
        }, ct);

        // If desktop sidebar hasn't loaded yet, query RPC directly as a fallback.
        var projectsList = uiSnapshot.Projects;
        if (projectsList.Length == 0 && uiSnapshot.Connected)
        {
            try
            {
                var rpcProjects = await _projects.ListAsync(ct);
                projectsList = rpcProjects
                    .Select(p => new WebRemoteProjectDto
                    {
                        Id = p.Id,
                        Name = p.Name,
                        PrimaryRoot = p.PrimaryRoot,
                        Icon = p.Icon,
                    })
                    .ToArray();
            }
            catch
            {
                // Best-effort fallback.
            }
        }

        var pending = _coordinator.GetPendingRequestsSnapshot()
            .Select(ToPendingPermissionDto)
            .ToArray();

        return new WebRemoteStateDto
        {
            App = "ZCode Avalonia",
            Connected = uiSnapshot.Connected,
            ActiveSessionId = uiSnapshot.ActiveSessionId,
            IsStreaming = uiSnapshot.IsStreaming,
            Projects = projectsList,
            Sessions = [.. uiSnapshot.Sessions],
            PendingPermissions = pending,
        };
    }

    public async Task<WebRemoteMessagesResponseDto?> GetSessionMessagesAsync(
        string sessionId,
        int limit = 100,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var boundedLimit = Math.Clamp(limit, 1, 500);

        var activeSnapshot = await RunOnUiAsync(() =>
        {
            if (string.Equals(_main.Session.SessionId, sessionId, StringComparison.Ordinal))
            {
                var msgs = _main.Session.Messages;
                var slice = msgs.Count > boundedLimit
                    ? msgs.Skip(msgs.Count - boundedLimit).ToArray()
                    : msgs.ToArray();
                return new WebRemoteMessagesResponseDto
                {
                    SessionId = sessionId,
                    Title = _main.Session.DisplayTitle,
                    IsStreaming = _main.Session.IsStreaming,
                    Model = _main.Session.Model,
                    Mode = _main.Session.Mode,
                    Messages = slice.Select(ToMessageDto).ToArray(),
                };
            }
            return null;
        }, ct);

        if (activeSnapshot is not null && activeSnapshot.Messages.Length > 0)
        {
            return activeSnapshot;
        }

        try
        {
            var page = await _sessions.LoadRowsAsync(sessionId, beforeRowId: null, limit: boundedLimit, ct);
            var title = activeSnapshot?.Title ?? sessionId;
            return new WebRemoteMessagesResponseDto
            {
                SessionId = sessionId,
                Title = title,
                IsStreaming = activeSnapshot?.IsStreaming ?? false,
                Model = activeSnapshot?.Model,
                Mode = activeSnapshot?.Mode,
                Messages = page.Items.Select(ToMessageDto).ToArray(),
            };
        }
        catch
        {
            return activeSnapshot;
        }
    }

    public async Task<WebRemoteSendResponseDto> SendMessageAsync(
        string sessionId,
        string text,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new KeyNotFoundException("会话 ID 不能为空");
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("消息内容不能为空", nameof(text));

        var trimmed = text.Trim();

        var isActive = await RunOnUiAsync(
            () => string.Equals(_main.Session.SessionId, sessionId, StringComparison.Ordinal), ct);

        SessionSendReceipt receipt;
        if (isActive)
        {
            // Drive the active SessionViewModel on the UI thread so desktop transcript & status stay synced.
            receipt = await RunOnUiTaskAsync(() => _main.Session.SendAsync(trimmed, ct), ct);
        }
        else
        {
            receipt = await _sessions.SendAsync(sessionId, trimmed, ct);
        }

        return new WebRemoteSendResponseDto
        {
            Accepted = receipt.Accepted,
            TurnId = receipt.TurnId,
            SessionId = sessionId,
        };
    }

    public async Task<WebRemoteInterruptResponseDto> InterruptSessionAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new KeyNotFoundException("会话 ID 不能为空");

        var isActive = await RunOnUiAsync(
            () => string.Equals(_main.Session.SessionId, sessionId, StringComparison.Ordinal), ct);

        if (isActive)
        {
            await RunOnUiTaskAsync(() => _main.Session.StopAsync(ct), ct);
        }
        else
        {
            await _sessions.InterruptAsync(sessionId, "web-remote-interrupt", ct);
        }

        return new WebRemoteInterruptResponseDto
        {
            Interrupted = true,
            SessionId = sessionId,
        };
    }

    public async Task<WebRemotePermissionRespondResponseDto> RespondPermissionAsync(
        string requestId,
        string decision,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(requestId))
            throw new KeyNotFoundException("权限请求 ID 不能为空");
        if (string.IsNullOrWhiteSpace(decision))
            throw new ArgumentException("审批决定不能为空", nameof(decision));

        var pending = _coordinator.GetPendingRequestsSnapshot();
        var match = pending.FirstOrDefault(r =>
            string.Equals(r.Id, requestId, StringComparison.Ordinal) ||
            string.Equals(r.RequestId, requestId, StringComparison.Ordinal));

        if (match is null)
        {
            throw new KeyNotFoundException($"未找到待处理的权限请求：{requestId}");
        }

        var (resolvedOptionId, cancelAsDeny) = MapDecisionToOption(match, decision.Trim());

        if (cancelAsDeny)
        {
            if (!_coordinator.CancelInline(match.Id))
            {
                await _interactions.CancelAsync(match.Id, "denied-by-web-remote", ct);
            }
            return new WebRemotePermissionRespondResponseDto
            {
                Resolved = true,
                RequestId = match.Id,
                OptionId = "deny",
            };
        }

        if (!_coordinator.ResolveInline(match.Id, resolvedOptionId!))
        {
            await _interactions.ResolveAsync(
                new InteractionDecision(match.Id, match.Kind, resolvedOptionId), ct);
        }

        return new WebRemotePermissionRespondResponseDto
        {
            Resolved = true,
            RequestId = match.Id,
            OptionId = resolvedOptionId!,
        };
    }

    /// <summary>
    /// Map standard web decisions (<c>allow_once</c>, <c>allow_session</c>, <c>allow_always</c>,
    /// <c>deny</c>) or an explicit <c>OptionId</c> onto the real ZCode permission contract.
    /// </summary>
    public static (string? OptionId, bool CancelAsDeny) MapDecisionToOption(
        PermissionRequest request,
        string decision)
    {
        ArgumentNullException.ThrowIfNull(request);
        var normalized = decision.Trim().ToLowerInvariant();

        // 1. Exact optionId match
        var exactId = request.Options.FirstOrDefault(o =>
            string.Equals(o.OptionId, decision, StringComparison.OrdinalIgnoreCase));
        if (exactId is not null) return (exactId.OptionId, false);

        // 2. Exact kind match
        var exactKind = request.Options.FirstOrDefault(o =>
            string.Equals(o.Kind, normalized, StringComparison.OrdinalIgnoreCase));
        if (exactKind is not null) return (exactKind.OptionId, false);

        // 3. Semantic alias mapping (allow_session <-> allow_always)
        if (normalized is "allow_session" or "allow_always")
        {
            var alias = request.Options.FirstOrDefault(o =>
                string.Equals(o.Kind, "allow_session", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(o.Kind, "allow_always", StringComparison.OrdinalIgnoreCase));
            if (alias is not null) return (alias.OptionId, false);
        }

        if (normalized == "allow_once")
        {
            var allow = request.Options.FirstOrDefault(o =>
                string.Equals(o.Kind, "allow_once", StringComparison.OrdinalIgnoreCase));
            if (allow is not null) return (allow.OptionId, false);
        }

        if (normalized == "deny")
        {
            var deny = request.Options.FirstOrDefault(o =>
                string.Equals(o.Kind, "deny", StringComparison.OrdinalIgnoreCase));
            if (deny is not null) return (deny.OptionId, false);
            return (null, true);
        }

        throw new ArgumentException($"不支持的审批选项：{decision}", nameof(decision));
    }

    private void OnSessionDelta(TranscriptDelta delta)
    {
        if (delta is null) return;
        if (delta.Kind is TranscriptDeltaKind.TurnStart or TranscriptDeltaKind.TurnEnd)
        {
            Emit(new WebRemoteSseEventDto
            {
                Type = "session_status",
                SessionId = delta.SessionId,
                IsStreaming = delta.Kind == TranscriptDeltaKind.TurnStart,
                Timestamp = DateTimeOffset.UtcNow,
            });
            return;
        }

        Emit(new WebRemoteSseEventDto
        {
            Type = "session_delta",
            SessionId = delta.SessionId,
            PartId = delta.PartId,
            Role = RoleToWire(delta.Role),
            Delta = delta.Delta,
            Text = delta.Text,
            IsFinal = delta.IsFinal,
            Timestamp = DateTimeOffset.UtcNow,
        });
    }

    private void OnSessionRow(TranscriptRow row)
    {
        if (row is null) return;
        Emit(new WebRemoteSseEventDto
        {
            Type = "session_row",
            SessionId = row.SessionId,
            PartId = row.PartId,
            Role = RoleToWire(row.Role),
            Kind = row.Kind,
            Text = row.Text,
            ToolName = row.ToolName,
            IsFinal = row.IsFinal,
            Timestamp = DateTimeOffset.UtcNow,
        });
    }

    private void OnSessionSnapshot(SessionSnapshot snapshot)
    {
        if (snapshot is null) return;
        Emit(new WebRemoteSseEventDto
        {
            Type = "session_snapshot",
            SessionId = snapshot.SessionId,
            Title = snapshot.Title,
            IsStreaming = snapshot.CanStop,
            Timestamp = DateTimeOffset.UtcNow,
        });
    }

    private void OnSessionTitleChanged(string sessionId, string title) =>
        Emit(new WebRemoteSseEventDto
        {
            Type = "state_changed",
            SessionId = sessionId,
            Title = title,
            Timestamp = DateTimeOffset.UtcNow,
        });

    private void OnSessionIndexChanged(SessionIndexChanged _) =>
        Emit(new WebRemoteSseEventDto
        {
            Type = "state_changed",
            Timestamp = DateTimeOffset.UtcNow,
        });

    private void OnTaskIndexChanged(TaskIndexChanged _) =>
        Emit(new WebRemoteSseEventDto
        {
            Type = "state_changed",
            Timestamp = DateTimeOffset.UtcNow,
        });

    private void OnPromptShown(PermissionRequest request)
    {
        if (request is null) return;
        Emit(new WebRemoteSseEventDto
        {
            Type = "permission_requested",
            SessionId = request.SessionId,
            PendingPermission = ToPendingPermissionDto(request),
            Timestamp = DateTimeOffset.UtcNow,
        });
    }

    private void OnPromptResolved(string requestId, string? decision) =>
        Emit(new WebRemoteSseEventDto
        {
            Type = "permission_resolved",
            ResolvedRequestId = requestId,
            Decision = decision,
            Timestamp = DateTimeOffset.UtcNow,
        });

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SessionViewModel.IsStreaming))
        {
            Emit(new WebRemoteSseEventDto
            {
                Type = "session_status",
                SessionId = _main.Session.SessionId,
                IsStreaming = _main.Session.IsStreaming,
                Timestamp = DateTimeOffset.UtcNow,
            });
        }
        else if (e.PropertyName == nameof(SessionViewModel.SessionId))
        {
            Emit(new WebRemoteSseEventDto
            {
                Type = "state_changed",
                SessionId = _main.Session.SessionId,
                Timestamp = DateTimeOffset.UtcNow,
            });
        }
    }

    private void Emit(WebRemoteSseEventDto dto)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        EventRaised?.Invoke(dto);
    }

    private async Task<T> RunOnUiAsync<T>(Func<T> func, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.CanBeCanceled ? ct.Register(() => tcs.TrySetCanceled(ct)) : default;

        _dispatcher.Post(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return await tcs.Task;
    }

    private async Task<T> RunOnUiTaskAsync<T>(Func<Task<T>> func, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.CanBeCanceled ? ct.Register(() => tcs.TrySetCanceled(ct)) : default;

        _dispatcher.Post(async () =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }
            try
            {
                var result = await func();
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return await tcs.Task;
    }

    private async Task RunOnUiTaskAsync(Func<Task> func, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.CanBeCanceled ? ct.Register(() => tcs.TrySetCanceled(ct)) : default;

        _dispatcher.Post(async () =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }
            try
            {
                await func();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        await tcs.Task;
    }

    private static WebRemotePendingPermissionDto ToPendingPermissionDto(PermissionRequest request)
    {
        var extracted = PermissionDisplayFormatter.ExtractDetail(request);
        var question = !string.IsNullOrWhiteSpace(request.Question)
            ? request.Question
            : !string.IsNullOrWhiteSpace(extracted.Summary)
                ? extracted.Summary
                : !string.IsNullOrWhiteSpace(extracted.CommandOrArgs)
                    ? "即将执行以下操作，是否允许？"
                    : "工具请求执行，是否允许？";
        return new()
        {
            RequestId = request.Id,
            SessionId = request.SessionId,
            Kind = request.Kind switch
            {
                PermissionKind.UserInput => "user_input",
                PermissionKind.Plan => "plan",
                _ => "permission",
            },
            ToolName = request.ToolName,
            RiskLevel = PermissionDisplayFormatter.LocalizeRiskLevel(request.RiskLevel),
            Question = question,
            Detail = extracted.CommandOrArgs,
            Options = request.Options
                .Select(o => new WebRemotePermissionOptionDto
                {
                    OptionId = o.OptionId,
                    Label = PermissionDisplayFormatter.LocalizeOptionLabel(o),
                    Kind = o.Kind,
                    Description = PermissionDisplayFormatter.LocalizeOptionDescription(o.Description),
                })
                .ToArray(),
            ExpiresAt = request.ExpiresAt,
        };
    }

    private static WebRemoteMessageDto ToMessageDto(TranscriptMessage message) =>
        new()
        {
            PartId = message.PartId,
            Role = RoleToWire(message.Role),
            Kind = string.IsNullOrWhiteSpace(message.Kind) ? "text" : message.Kind,
            Text = message.Text,
            ToolName = message.ToolName,
            IsStreaming = message.IsStreaming,
            CreatedAt = message.CreatedAt == default ? null : message.CreatedAt,
        };

    private static string RoleToWire(TranscriptRole role) => role switch
    {
        TranscriptRole.User => "user",
        TranscriptRole.Tool => "tool",
        TranscriptRole.System => "system",
        _ => "assistant",
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _sessions.DeltaReceived -= OnSessionDelta;
        _sessions.RowReceived -= OnSessionRow;
        _sessions.SnapshotReceived -= OnSessionSnapshot;
        _sessions.TitleChanged -= OnSessionTitleChanged;
        _sessions.IndexChanged -= OnSessionIndexChanged;
        _tasks.IndexChanged -= OnTaskIndexChanged;
        _coordinator.PromptShown -= OnPromptShown;
        _coordinator.PromptResolved -= OnPromptResolved;
        _main.Session.PropertyChanged -= OnSessionPropertyChanged;
    }
}
