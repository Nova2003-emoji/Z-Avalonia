using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Workspace interaction/model-IO/off-peak/DWF preference updates and reply-language readback
/// (M6.4). One call may patch several preferences; hostd fans them out to the agent's strict
/// per-preference requests and returns each result.
/// </summary>
public interface IWorkspacePreferencesService
{
    Task<WorkspacePreferencesResult> UpdateAsync(WorkspacePreferencesParams preferences,
        CancellationToken ct = default);

    Task<WorkspacePreferencesResult> ReadReplyLanguageAsync(string sessionId,
        string? workspacePath = null, CancellationToken ct = default);

    Task<DynamicWorkflowPolicyResult> UpdateDynamicWorkflowPolicyAsync(bool enabled,
        string? mode = null, string? workspacePath = null, CancellationToken ct = default);
}

public sealed class RpcWorkspacePreferencesService(RpcClient rpc) : IWorkspacePreferencesService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public Task<WorkspacePreferencesResult> UpdateAsync(WorkspacePreferencesParams preferences,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.WorkspaceUpdatePreferences,
            ZCodeJson.SerializeToElement(preferences),
            ZCodeJson.Info<WorkspacePreferencesResult>(),
            ct: ct);
    }

    public Task<WorkspacePreferencesResult> ReadReplyLanguageAsync(string sessionId,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        return UpdateAsync(new WorkspacePreferencesParams
        {
            SessionId = sessionId,
            WorkspacePath = workspacePath,
        }, ct);
    }

    public Task<DynamicWorkflowPolicyResult> UpdateDynamicWorkflowPolicyAsync(bool enabled,
        string? mode = null, string? workspacePath = null, CancellationToken ct = default) =>
        _rpc.RequestAsync(
            DomainProtocol.Methods.WorkspaceUpdateDynamicWorkflowPolicy,
            ZCodeJson.SerializeToElement(new DynamicWorkflowPolicyParams
            {
                Enabled = enabled,
                Mode = mode,
                WorkspacePath = workspacePath,
            }),
            ZCodeJson.Info<DynamicWorkflowPolicyResult>(),
            ct: ct);
}
