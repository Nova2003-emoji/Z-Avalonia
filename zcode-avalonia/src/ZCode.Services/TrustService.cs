using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Workspace trust review over Domain RPC v1 (<c>workspace.hooksTrustGrant</c> /
/// <c>workspace.mcpTrust</c>). hostd publishes the pending hook review and the MCP declaration
/// statuses so this client can show exactly what the user is trusting, then forwards the grant.
/// </summary>
public interface IWorkspaceTrustService
{
    /// <summary>Pending hook review + hook admission for one session (or the newest review).</summary>
    Task<WorkspaceHooksTrustResult> ListHooksAsync(string? sessionId = null,
        CancellationToken ct = default);

    /// <summary>Trust the reviewed hooks by answering the agent's review flow.</summary>
    Task<WorkspaceHooksTrustResult> ApproveHooksAsync(string sessionId,
        IReadOnlyList<string> reviewItemIds, CancellationToken ct = default);

    /// <summary>Grant a hook bundle by digest pair (already-known digests).</summary>
    Task<WorkspaceHooksTrustResult> GrantHookDigestsAsync(string bundleDigest,
        string hookDeclarationDigest, CancellationToken ct = default);

    /// <summary>MCP servers with their declaration digest and trust state.</summary>
    Task<WorkspaceMcpTrustResult> ListMcpAsync(CancellationToken ct = default);

    /// <summary>Grant (<paramref name="trusted"/> true) or revoke workspace trust for one server.</summary>
    Task<WorkspaceMcpTrustResult> SetMcpTrustAsync(string serverName, string declarationDigest,
        bool trusted, CancellationToken ct = default);
}

public sealed class RpcWorkspaceTrustService(RpcClient rpc) : IWorkspaceTrustService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public Task<WorkspaceHooksTrustResult> ListHooksAsync(string? sessionId = null,
        CancellationToken ct = default) =>
        _rpc.RequestAsync(
            DomainProtocol.Methods.WorkspaceHooksTrustGrant,
            ZCodeJson.SerializeToElement(new WorkspaceHooksTrustParams
            {
                Action = "list",
                SessionId = sessionId,
            }),
            ZCodeJson.Info<WorkspaceHooksTrustResult>(),
            ct: ct);

    public Task<WorkspaceHooksTrustResult> ApproveHooksAsync(string sessionId,
        IReadOnlyList<string> reviewItemIds, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentNullException.ThrowIfNull(reviewItemIds);
        if (reviewItemIds.Count == 0)
        {
            throw new ArgumentException("at least one review item is required", nameof(reviewItemIds));
        }
        return _rpc.RequestAsync(
            DomainProtocol.Methods.WorkspaceHooksTrustGrant,
            ZCodeJson.SerializeToElement(new WorkspaceHooksTrustParams
            {
                Action = "approve",
                SessionId = sessionId,
                ReviewItemIds = reviewItemIds.ToArray(),
            }),
            ZCodeJson.Info<WorkspaceHooksTrustResult>(),
            ct: ct);
    }

    public Task<WorkspaceHooksTrustResult> GrantHookDigestsAsync(string bundleDigest,
        string hookDeclarationDigest, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(bundleDigest);
        ArgumentException.ThrowIfNullOrEmpty(hookDeclarationDigest);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.WorkspaceHooksTrustGrant,
            ZCodeJson.SerializeToElement(new WorkspaceHooksTrustParams
            {
                Action = "grant",
                BundleDigest = bundleDigest,
                HookDeclarationDigest = hookDeclarationDigest,
            }),
            ZCodeJson.Info<WorkspaceHooksTrustResult>(),
            ct: ct);
    }

    public Task<WorkspaceMcpTrustResult> ListMcpAsync(CancellationToken ct = default) =>
        _rpc.RequestAsync(
            DomainProtocol.Methods.WorkspaceMcpTrust,
            ZCodeJson.SerializeToElement(new WorkspaceMcpTrustParams { Action = "list" }),
            ZCodeJson.Info<WorkspaceMcpTrustResult>(),
            ct: ct);

    public Task<WorkspaceMcpTrustResult> SetMcpTrustAsync(string serverName, string declarationDigest,
        bool trusted, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(serverName);
        ArgumentException.ThrowIfNullOrEmpty(declarationDigest);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.WorkspaceMcpTrust,
            ZCodeJson.SerializeToElement(new WorkspaceMcpTrustParams
            {
                Action = "set",
                ServerName = serverName,
                DeclarationDigest = declarationDigest,
                Trusted = trusted,
            }),
            ZCodeJson.Info<WorkspaceMcpTrustResult>(),
            ct: ct);
    }
}
