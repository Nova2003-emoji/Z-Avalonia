using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Session goal management and composer input prediction (M6.4). `session.goal` maps to the agent's
/// `/goal` actions (`show`, `set`, `replace`, `pause`, `resume`, `clear`); `inputPrediction`
/// suggests a completion for the current draft and is safe to call with an empty draft.
/// </summary>
public interface ISessionGoalService
{
    Task<SessionGoalResult> ShowAsync(string sessionId, string? workspacePath = null,
        CancellationToken ct = default);

    Task<SessionGoalResult> SetAsync(string sessionId, string objective, bool replace = false,
        string? workspacePath = null, CancellationToken ct = default);

    Task<SessionGoalResult> PauseAsync(string sessionId, string? workspacePath = null,
        CancellationToken ct = default);

    Task<SessionGoalResult> ResumeAsync(string sessionId, string? workspacePath = null,
        CancellationToken ct = default);

    Task<SessionGoalResult> ClearAsync(string sessionId, string? workspacePath = null,
        CancellationToken ct = default);

    Task<InputPredictionResult> PredictAsync(string sessionId, long revision, string? draft,
        string? requestId = null, string? workspacePath = null, CancellationToken ct = default);
}

public sealed class RpcSessionGoalService(RpcClient rpc) : ISessionGoalService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public Task<SessionGoalResult> ShowAsync(string sessionId, string? workspacePath = null,
        CancellationToken ct = default) => Send(sessionId, "show", null, workspacePath, ct);

    public Task<SessionGoalResult> SetAsync(string sessionId, string objective, bool replace = false,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objective);
        return Send(sessionId, replace ? "replace" : "set", objective, workspacePath, ct);
    }

    public Task<SessionGoalResult> PauseAsync(string sessionId, string? workspacePath = null,
        CancellationToken ct = default) => Send(sessionId, "pause", null, workspacePath, ct);

    public Task<SessionGoalResult> ResumeAsync(string sessionId, string? workspacePath = null,
        CancellationToken ct = default) => Send(sessionId, "resume", null, workspacePath, ct);

    public Task<SessionGoalResult> ClearAsync(string sessionId, string? workspacePath = null,
        CancellationToken ct = default) => Send(sessionId, "clear", null, workspacePath, ct);

    private Task<SessionGoalResult> Send(string sessionId, string action, string? objective,
        string? workspacePath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.SessionGoal,
            ZCodeJson.SerializeToElement(new SessionGoalParams
            {
                SessionId = sessionId,
                Action = action,
                Objective = objective,
                WorkspacePath = workspacePath,
            }),
            ZCodeJson.Info<SessionGoalResult>(),
            ct: ct);
    }

    public Task<InputPredictionResult> PredictAsync(string sessionId, long revision, string? draft,
        string? requestId = null, string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.SessionInputPrediction,
            ZCodeJson.SerializeToElement(new InputPredictionParams
            {
                SessionId = sessionId,
                Revision = revision,
                Draft = draft,
                RequestId = requestId,
                WorkspacePath = workspacePath,
            }),
            ZCodeJson.Info<InputPredictionResult>(),
            ct: ct);
    }
}
