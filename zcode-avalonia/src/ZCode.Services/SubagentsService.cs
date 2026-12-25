using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Subagent management over Domain RPC v1 (<c>subagents.*</c>). Built-in and plugin agents are
/// read-only for content changes but may receive enable toggles / model overrides; file writes
/// stay inside hostd's audited agent directories.
/// </summary>
public interface ISubagentsService
{
    Task<SubagentsListResult> ListAsync(string? workspacePath = null, CancellationToken ct = default);

    Task<SubagentsListResult> SaveAsync(SubagentSaveParams agent, CancellationToken ct = default);

    Task<SubagentsListResult> DeleteAsync(string filePath, string? agentId = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<SubagentsListResult> SetEnabledAsync(string agentId, bool enabled,
        string? workspacePath = null, CancellationToken ct = default);

    Task<SubagentsListResult> SetBuiltInModelOverrideAsync(SubagentModelOverrideParams model,
        CancellationToken ct = default);
}

public sealed class RpcSubagentsService(RpcClient rpc) : ISubagentsService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<SubagentsListResult> ListAsync(string? workspacePath = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new SubagentsListParams { WorkspacePath = workspacePath });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SubagentsList,
            parameters,
            ZCodeJson.Info<SubagentsListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SubagentsListResult> SaveAsync(SubagentSaveParams agent,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (string.IsNullOrWhiteSpace(agent.Config.Name))
        {
            throw new ArgumentException("agent name is required", nameof(agent));
        }
        var parameters = ZCodeJson.SerializeToElement(agent);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SubagentsSave,
            parameters,
            ZCodeJson.Info<SubagentsListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SubagentsListResult> DeleteAsync(string filePath, string? agentId = null,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        var parameters = ZCodeJson.SerializeToElement(new SubagentDeleteParams
        {
            FilePath = filePath,
            AgentId = agentId,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SubagentsDelete,
            parameters,
            ZCodeJson.Info<SubagentsListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SubagentsListResult> SetEnabledAsync(string agentId, bool enabled,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(agentId);
        var parameters = ZCodeJson.SerializeToElement(new SubagentSetEnabledParams
        {
            AgentId = agentId,
            Enabled = enabled,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SubagentsSetEnabled,
            parameters,
            ZCodeJson.Info<SubagentsListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SubagentsListResult> SetBuiltInModelOverrideAsync(
        SubagentModelOverrideParams model, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrEmpty(model.AgentName);
        var parameters = ZCodeJson.SerializeToElement(model);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SubagentsSetBuiltInModelOverride,
            parameters,
            ZCodeJson.Info<SubagentsListResult>(),
            ct: ct).ConfigureAwait(false);
    }
}
