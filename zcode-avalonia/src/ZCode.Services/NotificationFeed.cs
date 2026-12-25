using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>One desktop notification request produced by hostd.</summary>
public sealed record TaskNotification(
    string Id,
    string Kind,
    string Title,
    string Body,
    string? TaskId,
    string? SessionId,
    string? WorkspacePath)
{
    public bool IsPermission => Kind is "permission_required" or "ask_user";

    public bool IsAutomation => Kind == "automation_completed";

    public static TaskNotification From(TaskNotificationDto dto) => new(
        dto.Id,
        dto.Kind,
        dto.Title,
        dto.Body,
        dto.TaskId,
        dto.SessionId,
        dto.WorkspacePath);
}

/// <summary>
/// `evt.notification.task` feed plus the `notification.focus` report.
/// <para>
/// The UI owns presentation (Windows toast / Linux notify-send / E2E probe); this service only
/// carries hostd's decision, so the "is this session on screen?" logic stays in one place.
/// </para>
/// </summary>
public interface ITaskNotificationFeed
{
    /// <summary>Raised on the RPC pump thread; marshal to the UI thread.</summary>
    event Action<TaskNotification>? Received;

    /// <summary>Tell hostd which session is on screen and whether the window is active.</summary>
    Task ReportFocusAsync(string? sessionId, bool focused, CancellationToken ct = default);
}

public sealed class RpcTaskNotificationFeed : ITaskNotificationFeed, IDisposable
{
    private readonly RpcClient _rpc;
    private readonly IDisposable _subscription;

    public RpcTaskNotificationFeed(RpcClient rpc)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _subscription = _rpc.On(DomainProtocol.Events.NotificationTask, OnNotification);
    }

    public event Action<TaskNotification>? Received;

    public async Task ReportFocusAsync(string? sessionId, bool focused,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new NotificationFocusParams
        {
            SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
            Focused = focused,
        });
        _ = await _rpc.RequestAsync(
            DomainProtocol.Methods.NotificationFocus,
            parameters,
            ZCodeJson.Info<NotificationFocusResult>(),
            ct: ct).ConfigureAwait(false);
    }

    private void OnNotification(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        TaskNotificationDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<TaskNotificationDto>());
        }
        catch (JsonException)
        {
            return;
        }

        if (dto is null || string.IsNullOrEmpty(dto.Kind)) return;
        Received?.Invoke(TaskNotification.From(dto));
    }

    public void Dispose() => _subscription.Dispose();
}
