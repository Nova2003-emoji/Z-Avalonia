using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Context surfaces over Domain RPC v1: composition (token breakdown), manual compaction, plans
/// and background bash output/cancel. hostd forwards the agent's v4 shapes verbatim, so the DTOs
/// stay 1:1 with <c>crates/zcode-hostd/src/methods/session.rs</c>.
/// </summary>
public interface ISessionContextService : IDisposable
{
    /// <summary><c>evt.session.contextComposition</c>: re-read the composition when this fires.</summary>
    event Action<SessionContextCompositionEvent>? ContextCompositionChanged;

    Task<SessionContextCompositionResult> GetContextCompositionAsync(string sessionId,
        CancellationToken ct = default);

    /// <summary><c>session.compact</c>; the ACK is asynchronous — the transcript shows the result.</summary>
    Task<SessionCompactResult> CompactAsync(string sessionId, string? instructions = null,
        CancellationToken ct = default);

    /// <summary>Terminal plan proposals plus the session's live Todo plan.</summary>
    Task<SessionPlansResult> GetPlansAsync(string sessionId, CancellationToken ct = default);

    /// <summary>Background works reported by the session snapshot (bash/subagent/workflow).</summary>
    Task<SessionBackgroundBashOutputResult> ListBackgroundWorksAsync(string sessionId,
        CancellationToken ct = default);

    /// <summary>Captured output of one background bash work (≤ 8 KiB, possibly truncated).</summary>
    Task<SessionBackgroundBashOutputResult> GetBackgroundBashOutputAsync(string sessionId,
        string workId, CancellationToken ct = default);

    Task<SessionCancelBackgroundTaskResult> CancelBackgroundTaskAsync(string sessionId,
        string taskId, CancellationToken ct = default);
}

public sealed class RpcSessionContextService : ISessionContextService
{
    private readonly RpcClient _rpc;
    private readonly IDisposable _subscription;

    public RpcSessionContextService(RpcClient rpc)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _subscription = _rpc.On(DomainProtocol.Events.SessionContextComposition, OnCompositionChanged);
    }

    public event Action<SessionContextCompositionEvent>? ContextCompositionChanged;

    public async Task<SessionContextCompositionResult> GetContextCompositionAsync(string sessionId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        var parameters = ZCodeJson.SerializeToElement(new SessionContextCompositionParams
        {
            SessionId = sessionId,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionContextComposition,
            parameters,
            ZCodeJson.Info<SessionContextCompositionResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SessionCompactResult> CompactAsync(string sessionId, string? instructions = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        var parameters = ZCodeJson.SerializeToElement(new SessionCompactParams
        {
            SessionId = sessionId,
            Instructions = string.IsNullOrWhiteSpace(instructions) ? null : instructions.Trim(),
        });
        // Compaction is allowed five minutes by the CLI; the RPC client waits for the ACK.
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionCompact,
            parameters,
            ZCodeJson.Info<SessionCompactResult>(),
            timeout: TimeSpan.FromSeconds(340),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SessionPlansResult> GetPlansAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        var parameters = ZCodeJson.SerializeToElement(new SessionPlansParams { SessionId = sessionId });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionPlans,
            parameters,
            ZCodeJson.Info<SessionPlansResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SessionBackgroundBashOutputResult> ListBackgroundWorksAsync(string sessionId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        var parameters = ZCodeJson.SerializeToElement(new SessionBackgroundBashOutputParams
        {
            SessionId = sessionId,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionBackgroundBashOutput,
            parameters,
            ZCodeJson.Info<SessionBackgroundBashOutputResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SessionBackgroundBashOutputResult> GetBackgroundBashOutputAsync(string sessionId,
        string workId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(workId);
        var parameters = ZCodeJson.SerializeToElement(new SessionBackgroundBashOutputParams
        {
            SessionId = sessionId,
            WorkId = workId,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionBackgroundBashOutput,
            parameters,
            ZCodeJson.Info<SessionBackgroundBashOutputResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SessionCancelBackgroundTaskResult> CancelBackgroundTaskAsync(string sessionId,
        string taskId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(taskId);
        var parameters = ZCodeJson.SerializeToElement(new SessionCancelBackgroundTaskParams
        {
            SessionId = sessionId,
            TaskId = taskId,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionCancelBackgroundTask,
            parameters,
            ZCodeJson.Info<SessionCancelBackgroundTaskResult>(),
            ct: ct).ConfigureAwait(false);
    }

    private void OnCompositionChanged(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        SessionContextCompositionEvent? dto;
        try
        {
            dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<SessionContextCompositionEvent>());
        }
        catch (JsonException)
        {
            return;
        }

        if (dto is not null) ContextCompositionChanged?.Invoke(dto);
    }

    public void Dispose() => _subscription.Dispose();
}
