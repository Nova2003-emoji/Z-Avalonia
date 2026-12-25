using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// MCP server management over Domain RPC v1 (<c>mcp.*</c>). Writes are delegated to hostd, which
/// performs the audited read-merge-write so unrelated config keys survive; this client never
/// touches <c>config.json</c> directly.
/// </summary>
public interface IMcpService
{
    Task<McpListResult> ListAsync(string? workspacePath = null, CancellationToken ct = default);

    Task<McpListResult> SaveAsync(string name, JsonElement config, string? projectPath = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<McpListResult> DeleteAsync(string name, string? projectPath = null, string? source = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<McpListResult> SetEnabledAsync(string name, bool enabled, string? projectPath = null,
        string? source = null, string? workspacePath = null, CancellationToken ct = default);
}

public sealed class RpcMcpService(RpcClient rpc) : IMcpService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<McpListResult> ListAsync(string? workspacePath = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new McpListParams { WorkspacePath = workspacePath });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.McpList,
            parameters,
            ZCodeJson.Info<McpListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<McpListResult> SaveAsync(string name, JsonElement config,
        string? projectPath = null, string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var parameters = ZCodeJson.SerializeToElement(new McpSaveParams
        {
            Name = name,
            Config = config,
            ProjectPath = projectPath,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.McpSave,
            parameters,
            ZCodeJson.Info<McpListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<McpListResult> DeleteAsync(string name, string? projectPath = null,
        string? source = null, string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var parameters = ZCodeJson.SerializeToElement(new McpDeleteParams
        {
            Name = name,
            ProjectPath = projectPath,
            Source = source,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.McpDelete,
            parameters,
            ZCodeJson.Info<McpListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<McpListResult> SetEnabledAsync(string name, bool enabled,
        string? projectPath = null, string? source = null, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var parameters = ZCodeJson.SerializeToElement(new McpSetEnabledParams
        {
            Name = name,
            Enabled = enabled,
            ProjectPath = projectPath,
            Source = source,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.McpSetEnabled,
            parameters,
            ZCodeJson.Info<McpListResult>(),
            ct: ct).ConfigureAwait(false);
    }
}
