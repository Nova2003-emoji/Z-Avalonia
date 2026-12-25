using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Managed worktrees over Domain RPC v1 (<c>worktree.*</c>). Creation/removal policy (dirty
/// checks, in-use guards, bucket layout) stays in <c>zcode_core::worktree</c> — the client only
/// presents the outcome.
/// </summary>
public interface IWorktreeService
{
    Task<IReadOnlyList<WorktreeInfo>> ListAsync(string? workspacePath = null, CancellationToken ct = default);

    Task<WorktreeCreateReceipt> CreateAsync(string? sourcePath = null, string? startRef = null,
        bool carryChanges = false, CancellationToken ct = default);

    Task<WorktreeRemoveReceipt> RemoveAsync(string path, bool force = false, CancellationToken ct = default);
}

public sealed class RpcWorktreeService(RpcClient rpc) : IWorktreeService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<IReadOnlyList<WorktreeInfo>> ListAsync(string? workspacePath = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new WorktreeListParams { WorkspacePath = workspacePath });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.WorktreeList,
            parameters,
            ZCodeJson.Info<WorktreeListResult>(),
            ct: ct).ConfigureAwait(false);
        return result.Worktrees.Select(DtoMapping.ToWorktree).ToArray();
    }

    public async Task<WorktreeCreateReceipt> CreateAsync(string? sourcePath = null, string? startRef = null,
        bool carryChanges = false, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new WorktreeCreateParams
        {
            SourcePath = sourcePath,
            StartRef = startRef,
            CarryChanges = carryChanges,
        });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.WorktreeCreate,
            parameters,
            ZCodeJson.Info<WorktreeCreateResult>(),
            TimeSpan.FromMinutes(3),
            ct).ConfigureAwait(false);
        return new WorktreeCreateReceipt(
            result.Ok,
            result.Worktree is null ? null : DtoMapping.ToWorktree(result.Worktree),
            result.Cwd,
            result.Error?.Code,
            result.Error?.Detail);
    }

    public async Task<WorktreeRemoveReceipt> RemoveAsync(string path, bool force = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var parameters = ZCodeJson.SerializeToElement(new WorktreeRemoveParams { Path = path, Force = force });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.WorktreeRemove,
            parameters,
            ZCodeJson.Info<WorktreeRemoveResult>(),
            TimeSpan.FromMinutes(2),
            ct).ConfigureAwait(false);
        return new WorktreeRemoveReceipt(result.Ok, result.Error?.Code, result.Error?.Detail);
    }
}
