using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

public interface IProjectService
{
    Task<IReadOnlyList<Project>> ListAsync(CancellationToken ct = default);

    Task<ProjectTree> GetTreeAsync(string projectId, CancellationToken ct = default);

    /// <summary>Create a project from one or more absolute roots (`project.create`).</summary>
    Task<Project> CreateAsync(string name, IReadOnlyList<string> roots,
        CancellationToken ct = default);

    /// <summary>Soft-delete ("remove") a project; its folder on disk is never deleted.</summary>
    Task DeleteAsync(string projectId, CancellationToken ct = default);

    /// <summary><c>project.setIcon</c>: persist an emoji/built-in icon (null clears it).</summary>
    Task<ProjectSetIconResult> SetIconAsync(string projectId, string? icon,
        CancellationToken ct = default);

    /// <summary><c>project.getIcons</c>: the whole local icon sidecar.</summary>
    Task<ProjectIconsResult> GetIconsAsync(CancellationToken ct = default);
}

public sealed class RpcProjectService(RpcClient rpc) : IProjectService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<IReadOnlyList<Project>> ListAsync(CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new ProjectListParams());
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.ProjectList,
            parameters,
            ZCodeJson.Info<ProjectListResult>(),
            ct: ct).ConfigureAwait(false);

        return result.Projects.Select(DtoMapping.ToProject).ToArray();
    }

    public async Task<ProjectTree> GetTreeAsync(string projectId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        var parameters = ZCodeJson.SerializeToElement(new ProjectTreeParams { ProjectId = projectId });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.ProjectTree,
            parameters,
            ZCodeJson.Info<ProjectTreeResult>(),
            ct: ct).ConfigureAwait(false);

        return new ProjectTree(
            result.ProjectId,
            result.Roots.Select(DtoMapping.ToNode).ToArray());
    }

    public async Task<Project> CreateAsync(string name, IReadOnlyList<string> roots,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(roots);
        if (roots.Count == 0) throw new ArgumentException("at least one root is required", nameof(roots));
        var parameters = ZCodeJson.SerializeToElement(new ProjectCreateParams
        {
            Name = name,
            Roots = roots.ToArray(),
        });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.ProjectCreate,
            parameters,
            ZCodeJson.Info<ProjectDto>(),
            ct: ct).ConfigureAwait(false);
        return DtoMapping.ToProject(result);
    }

    public async Task DeleteAsync(string projectId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        var parameters = ZCodeJson.SerializeToElement(new ProjectDeleteParams { ProjectId = projectId });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.ProjectDelete,
            parameters,
            ZCodeJson.Info<AckResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProjectSetIconResult> SetIconAsync(string projectId, string? icon,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        var parameters = ZCodeJson.SerializeToElement(new ProjectSetIconParams
        {
            ProjectId = projectId,
            Icon = icon,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.ProjectSetIcon,
            parameters,
            ZCodeJson.Info<ProjectSetIconResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProjectIconsResult> GetIconsAsync(CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new ProjectListParams());
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.ProjectGetIcons,
            parameters,
            ZCodeJson.Info<ProjectIconsResult>(),
            ct: ct).ConfigureAwait(false);
    }
}
