using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Local memory files (M6.4): global (`~/.zcode/memories`) and workspace
/// (`&lt;workspace&gt;/.zcode/memories`) markdown notes. hostd validates names and refuses
/// symlink/traversal escapes; this client never touches the filesystem itself.
/// </summary>
public interface IMemoryService
{
    Task<MemoryListResult> ListAsync(string? scope = null, string? workspacePath = null,
        CancellationToken ct = default);

    Task<MemoryReadResult> ReadAsync(string scope, string name, string? workspacePath = null,
        CancellationToken ct = default);

    Task<MemorySaveResult> SaveAsync(string scope, string name, string content,
        string? workspacePath = null, CancellationToken ct = default);

    Task<MemoryDeleteResult> DeleteAsync(string scope, string name, string? workspacePath = null,
        CancellationToken ct = default);

    Task<MemoryClearResult> ClearAsync(string scope, string? workspacePath = null,
        CancellationToken ct = default);
}

public sealed class RpcMemoryService(RpcClient rpc) : IMemoryService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public Task<MemoryListResult> ListAsync(string? scope = null, string? workspacePath = null,
        CancellationToken ct = default) =>
        _rpc.RequestAsync(
            DomainProtocol.Methods.MemoryList,
            ZCodeJson.SerializeToElement(new MemoryListParams
            {
                Scope = scope,
                WorkspacePath = workspacePath,
            }),
            ZCodeJson.Info<MemoryListResult>(),
            ct: ct);

    public Task<MemoryReadResult> ReadAsync(string scope, string name, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.MemoryRead,
            ZCodeJson.SerializeToElement(new MemoryReadParams
            {
                Scope = scope,
                Name = name,
                WorkspacePath = workspacePath,
            }),
            ZCodeJson.Info<MemoryReadResult>(),
            ct: ct);
    }

    public Task<MemorySaveResult> SaveAsync(string scope, string name, string content,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(content);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.MemorySave,
            ZCodeJson.SerializeToElement(new MemorySaveParams
            {
                Scope = scope,
                Name = name,
                Content = content,
                WorkspacePath = workspacePath,
            }),
            ZCodeJson.Info<MemorySaveResult>(),
            ct: ct);
    }

    public Task<MemoryDeleteResult> DeleteAsync(string scope, string name, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.MemoryDelete,
            ZCodeJson.SerializeToElement(new MemoryDeleteParams
            {
                Scope = scope,
                Name = name,
                WorkspacePath = workspacePath,
            }),
            ZCodeJson.Info<MemoryDeleteResult>(),
            ct: ct);
    }

    public Task<MemoryClearResult> ClearAsync(string scope, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.MemoryClear,
            ZCodeJson.SerializeToElement(new MemoryClearParams
            {
                Scope = scope,
                WorkspacePath = workspacePath,
            }),
            ZCodeJson.Info<MemoryClearResult>(),
            ct: ct);
    }
}
