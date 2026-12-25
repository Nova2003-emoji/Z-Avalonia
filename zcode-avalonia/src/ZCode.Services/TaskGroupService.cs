using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Task-group organization over Domain RPC v1 (<c>task.group.*</c>). Every mutation is followed
/// by hostd's <c>evt.task.index</c>, so the sidebar refreshes without a manual reload; the
/// structure itself is persisted in the tasks-index database.
/// </summary>
public interface ITaskGroupService
{
    Task<TaskGroupStructureDto> ListAsync(CancellationToken ct = default);

    Task<TaskGroupDto> SaveAsync(TaskGroupSaveParams group, CancellationToken ct = default);

    Task MoveAsync(TaskGroupMoveParams move, CancellationToken ct = default);

    Task UngroupAsync(string groupId, CancellationToken ct = default);

    Task ReorderAsync(TaskGroupReorderParams reorder, CancellationToken ct = default);

    Task DeleteAsync(string groupId, CancellationToken ct = default);

    Task AdmitAsync(TaskGroupAdmitParams admit, CancellationToken ct = default);
}

public sealed class RpcTaskGroupService(RpcClient rpc) : ITaskGroupService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<TaskGroupStructureDto> ListAsync(CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new TaskGroupListParams());
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.TaskGroupList,
            parameters,
            ZCodeJson.Info<TaskGroupStructureDto>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<TaskGroupDto> SaveAsync(TaskGroupSaveParams group,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        var parameters = ZCodeJson.SerializeToElement(group);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.TaskGroupSave,
            parameters,
            ZCodeJson.Info<TaskGroupDto>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task MoveAsync(TaskGroupMoveParams move, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(move);
        var parameters = ZCodeJson.SerializeToElement(move);
        await _rpc.RequestAsync(
            DomainProtocol.Methods.TaskGroupMove,
            parameters,
            EmptyResult.Info,
            ct: ct).ConfigureAwait(false);
    }

    public async Task UngroupAsync(string groupId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(groupId);
        var parameters = ZCodeJson.SerializeToElement(new TaskGroupUngroupParams { GroupId = groupId });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.TaskGroupUngroup,
            parameters,
            EmptyResult.Info,
            ct: ct).ConfigureAwait(false);
    }

    public async Task ReorderAsync(TaskGroupReorderParams reorder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reorder);
        var parameters = ZCodeJson.SerializeToElement(reorder);
        await _rpc.RequestAsync(
            DomainProtocol.Methods.TaskGroupReorder,
            parameters,
            EmptyResult.Info,
            ct: ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string groupId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(groupId);
        var parameters = ZCodeJson.SerializeToElement(new TaskGroupDeleteParams { GroupId = groupId });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.TaskGroupDelete,
            parameters,
            EmptyResult.Info,
            ct: ct).ConfigureAwait(false);
    }

    public async Task AdmitAsync(TaskGroupAdmitParams admit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(admit);
        var parameters = ZCodeJson.SerializeToElement(admit);
        await _rpc.RequestAsync(
            DomainProtocol.Methods.TaskGroupAdmit,
            parameters,
            EmptyResult.Info,
            ct: ct).ConfigureAwait(false);
    }
}

/// <summary><c>AckResult</c> shape for methods whose payload is not consumed.</summary>
internal static class EmptyResult
{
    internal static readonly System.Text.Json.Serialization.Metadata.JsonTypeInfo<AckResult> Info =
        ZCodeJson.Info<AckResult>();
}
