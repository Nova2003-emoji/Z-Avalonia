using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Skill management over Domain RPC v1 (<c>skills.*</c>). hostd enforces the managed roots and
/// keeps plugin skills read-only; save/delete never receive a raw file path from this client.
/// </summary>
public interface ISkillsService
{
    Task<SkillsListResult> ListAsync(string? workspacePath = null, CancellationToken ct = default);

    Task<SkillReadResult> ReadAsync(string skillId, string? workspacePath = null,
        CancellationToken ct = default);

    Task<SkillsListResult> SaveAsync(SkillSaveParams skill, CancellationToken ct = default);

    Task<SkillsListResult> DeleteAsync(string skillId, string? workspacePath = null,
        CancellationToken ct = default);

    Task<SkillsListResult> SetEnabledAsync(string skillId, bool enabled,
        string? workspacePath = null, CancellationToken ct = default);
}

public sealed class RpcSkillsService(RpcClient rpc) : ISkillsService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<SkillsListResult> ListAsync(string? workspacePath = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new SkillsListParams { WorkspacePath = workspacePath });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SkillsList,
            parameters,
            ZCodeJson.Info<SkillsListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SkillReadResult> ReadAsync(string skillId, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(skillId);
        var parameters = ZCodeJson.SerializeToElement(new SkillReadParams
        {
            SkillId = skillId,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SkillsRead,
            parameters,
            ZCodeJson.Info<SkillReadResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SkillsListResult> SaveAsync(SkillSaveParams skill,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(skill);
        if (string.IsNullOrWhiteSpace(skill.Name))
        {
            throw new ArgumentException("skill name is required", nameof(skill));
        }
        var parameters = ZCodeJson.SerializeToElement(skill);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SkillsSave,
            parameters,
            ZCodeJson.Info<SkillsListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SkillsListResult> DeleteAsync(string skillId, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(skillId);
        var parameters = ZCodeJson.SerializeToElement(new SkillDeleteParams
        {
            SkillId = skillId,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SkillsDelete,
            parameters,
            ZCodeJson.Info<SkillsListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SkillsListResult> SetEnabledAsync(string skillId, bool enabled,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(skillId);
        var parameters = ZCodeJson.SerializeToElement(new SkillSetEnabledParams
        {
            SkillId = skillId,
            Enabled = enabled,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SkillsSetEnabled,
            parameters,
            ZCodeJson.Info<SkillsListResult>(),
            ct: ct).ConfigureAwait(false);
    }
}
