using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Removed-project lifecycle over Domain RPC v1: <c>project.listDeleted</c> →
/// <c>project.restore</c> → <c>project.purgeData</c>.
/// <para>
/// Purging removes only ZCode data (agent sessions, directory memory, checkpoints and the
/// tasks-index rows). The user's project folder on disk is never deleted; a running session
/// keeps the soft-deleted row so the purge can be retried later.
/// </para>
/// </summary>
public interface IProjectDataService
{
    Task<IReadOnlyList<Project>> ListDeletedAsync(CancellationToken ct = default);

    Task<Project> RestoreAsync(string projectId, CancellationToken ct = default);

    Task<ProjectPurgeResult> PurgeDataAsync(string projectId, CancellationToken ct = default);
}

public sealed class RpcProjectDataService(RpcClient rpc) : IProjectDataService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<IReadOnlyList<Project>> ListDeletedAsync(CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new ProjectListDeletedParams());
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.ProjectListDeleted,
            parameters,
            ZCodeJson.Info<ProjectListResult>(),
            ct: ct).ConfigureAwait(false);
        return result.Projects.Select(DtoMapping.ToProject).ToArray();
    }

    public async Task<Project> RestoreAsync(string projectId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        var parameters = ZCodeJson.SerializeToElement(new ProjectRestoreParams { ProjectId = projectId });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.ProjectRestore,
            parameters,
            ZCodeJson.Info<ProjectRestoreResult>(),
            ct: ct).ConfigureAwait(false);
        return DtoMapping.ToProject(result.Project);
    }

    public async Task<ProjectPurgeResult> PurgeDataAsync(string projectId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        var parameters = ZCodeJson.SerializeToElement(new ProjectPurgeDataParams { ProjectId = projectId });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.ProjectPurgeData,
            parameters,
            ZCodeJson.Info<ProjectPurgeResult>(),
            TimeSpan.FromMinutes(5),
            ct).ConfigureAwait(false);
    }
}
