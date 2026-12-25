using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// CLI-level plugin management over Domain RPC v1 (<c>plugins.*</c>). hostd forwards the agent's
/// own marketplace/plugin state and validates the strict arguments; this client never touches a
/// plugin directory or a marketplace cache. Plugin *UI pages* are not part of this surface.
/// </summary>
public interface IPluginsService
{
    Task<PluginsListResult> ListAsync(string? workspacePath = null, CancellationToken ct = default);

    Task<PluginsOverviewResult> GetOverviewAsync(string? workspacePath = null,
        CancellationToken ct = default);

    Task<PluginsDescribeResult> DescribeAsync(string pluginName, string marketplace,
        string? workspacePath = null, CancellationToken ct = default);

    Task<PluginsInstallResult> InstallAsync(string pluginName, string marketplace,
        string? scope = null, string? workspacePath = null, CancellationToken ct = default);

    Task<PluginsUninstallResult> UninstallAsync(string pluginId, bool removeCache = false,
        string? workspacePath = null, CancellationToken ct = default);

    Task<JsonElement> UpdateAsync(string? pluginId, string? marketplace = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<PluginsSetEnabledResult> SetEnabledAsync(string pluginId, bool enabled,
        string? workspacePath = null, CancellationToken ct = default);

    Task<PluginsConfigureResult> ConfigureAsync(string pluginId, JsonElement options,
        string? scope = null, string? workspacePath = null, CancellationToken ct = default);

    Task<PluginsConfigureResult> ResetConfigAsync(string pluginId, string? scope = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<PluginsValidateResult> ValidateAsync(string? pluginName = null, string? marketplace = null,
        string? source = null, string? workspacePath = null, CancellationToken ct = default);

    Task<PluginOperationResult> RestoreBuiltinAsync(string pluginId, string? workspacePath = null,
        CancellationToken ct = default);

    Task<PluginsCancelOperationResult> CancelOperationAsync(string operationId,
        CancellationToken ct = default);

    Task<PluginsReferenceCatalogResult> GetReferenceCatalogAsync(string? sessionId = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<PluginsMarketplaceMutationResult> AddMarketplaceAsync(string source,
        string? workspacePath = null, CancellationToken ct = default);

    Task<PluginsMarketplaceMutationResult> RemoveMarketplaceAsync(string marketplace,
        string? workspacePath = null, CancellationToken ct = default);

    Task<PluginsMarketplaceMutationResult> UpdateMarketplaceAsync(string? marketplace = null,
        string? workspacePath = null, CancellationToken ct = default);

    /// <summary>Grant/revoke trust for a workspace plugin root (<c>plugins/workspaceTrust</c>).</summary>
    Task<JsonElement> SetWorkspaceTrustAsync(string pluginRoot, string declarationDigest,
        bool trusted, string? workspacePath = null, CancellationToken ct = default);
}

public sealed class RpcPluginsService(RpcClient rpc) : IPluginsService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public Task<PluginsListResult> ListAsync(string? workspacePath = null, CancellationToken ct = default) =>
        CallAsync<PluginsListParams, PluginsListResult>(
            DomainProtocol.Methods.PluginsList,
            new PluginsListParams { WorkspacePath = workspacePath },
            ct);

    public Task<PluginsOverviewResult> GetOverviewAsync(string? workspacePath = null,
        CancellationToken ct = default) =>
        CallAsync<PluginsOverviewParams, PluginsOverviewResult>(
            DomainProtocol.Methods.PluginsOverview,
            new PluginsOverviewParams
            {
                WorkspacePath = workspacePath,
                IncludeExtensionSummary = true,
            },
            ct);

    public Task<PluginsDescribeResult> DescribeAsync(string pluginName, string marketplace,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginName);
        ArgumentException.ThrowIfNullOrEmpty(marketplace);
        return CallAsync<PluginsDescribeParams, PluginsDescribeResult>(
            DomainProtocol.Methods.PluginsDescribe,
            new PluginsDescribeParams
            {
                PluginName = pluginName,
                Marketplace = marketplace,
                WorkspacePath = workspacePath,
            },
            ct);
    }

    public Task<PluginsInstallResult> InstallAsync(string pluginName, string marketplace,
        string? scope = null, string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginName);
        ArgumentException.ThrowIfNullOrEmpty(marketplace);
        return CallAsync<PluginsInstallParams, PluginsInstallResult>(
            DomainProtocol.Methods.PluginsInstall,
            new PluginsInstallParams
            {
                PluginName = pluginName,
                Marketplace = marketplace,
                Scope = scope,
                WorkspacePath = workspacePath,
            },
            ct);
    }

    public Task<PluginsUninstallResult> UninstallAsync(string pluginId, bool removeCache = false,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginId);
        return CallAsync<PluginsUninstallParams, PluginsUninstallResult>(
            DomainProtocol.Methods.PluginsUninstall,
            new PluginsUninstallParams
            {
                PluginId = pluginId,
                RemoveCache = removeCache ? true : null,
                WorkspacePath = workspacePath,
            },
            ct);
    }

    public Task<JsonElement> UpdateAsync(string? pluginId, string? marketplace = null,
        string? workspacePath = null, CancellationToken ct = default) =>
        CallAsync<PluginsUpdateParams, JsonElement>(
            DomainProtocol.Methods.PluginsUpdate,
            new PluginsUpdateParams
            {
                PluginId = pluginId,
                Marketplace = marketplace,
                WorkspacePath = workspacePath,
            },
            ct);

    public Task<PluginsSetEnabledResult> SetEnabledAsync(string pluginId, bool enabled,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginId);
        return CallAsync<PluginsSetEnabledParams, PluginsSetEnabledResult>(
            DomainProtocol.Methods.PluginsSetEnabled,
            new PluginsSetEnabledParams
            {
                PluginId = pluginId,
                Enabled = enabled,
                WorkspacePath = workspacePath,
            },
            ct);
    }

    public Task<PluginsConfigureResult> ConfigureAsync(string pluginId, JsonElement options,
        string? scope = null, string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginId);
        if (options.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("options must be a JSON object", nameof(options));
        }
        return CallAsync<PluginsConfigureParams, PluginsConfigureResult>(
            DomainProtocol.Methods.PluginsConfigure,
            new PluginsConfigureParams
            {
                PluginId = pluginId,
                Options = options,
                Scope = scope,
                WorkspacePath = workspacePath,
            },
            ct);
    }

    public Task<PluginsConfigureResult> ResetConfigAsync(string pluginId, string? scope = null,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginId);
        return CallAsync<PluginsResetConfigParams, PluginsConfigureResult>(
            DomainProtocol.Methods.PluginsResetConfig,
            new PluginsResetConfigParams
            {
                PluginId = pluginId,
                Scope = scope,
                WorkspacePath = workspacePath,
            },
            ct);
    }

    public Task<PluginsValidateResult> ValidateAsync(string? pluginName = null, string? marketplace = null,
        string? source = null, string? workspacePath = null, CancellationToken ct = default) =>
        CallAsync<PluginsValidateParams, PluginsValidateResult>(
            DomainProtocol.Methods.PluginsValidate,
            new PluginsValidateParams
            {
                PluginName = pluginName,
                Marketplace = marketplace,
                Source = source,
                WorkspacePath = workspacePath,
            },
            ct);

    public Task<PluginOperationResult> RestoreBuiltinAsync(string pluginId, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginId);
        return CallAsync<PluginsRestoreBuiltinParams, PluginOperationResult>(
            DomainProtocol.Methods.PluginsRestoreBuiltin,
            new PluginsRestoreBuiltinParams
            {
                PluginId = pluginId,
                WorkspacePath = workspacePath,
            },
            ct);
    }

    public Task<PluginsCancelOperationResult> CancelOperationAsync(string operationId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(operationId);
        return CallAsync<PluginsCancelOperationParams, PluginsCancelOperationResult>(
            DomainProtocol.Methods.PluginsCancelOperation,
            new PluginsCancelOperationParams { OperationId = operationId },
            ct);
    }

    public Task<PluginsReferenceCatalogResult> GetReferenceCatalogAsync(string? sessionId = null,
        string? workspacePath = null, CancellationToken ct = default) =>
        CallAsync<PluginsReferenceCatalogParams, PluginsReferenceCatalogResult>(
            DomainProtocol.Methods.PluginsReferenceCatalog,
            new PluginsReferenceCatalogParams { SessionId = sessionId, WorkspacePath = workspacePath },
            ct);

    public Task<PluginsMarketplaceMutationResult> AddMarketplaceAsync(string source,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        return CallAsync<PluginsMarketplaceAddParams, PluginsMarketplaceMutationResult>(
            DomainProtocol.Methods.PluginsMarketplaceAdd,
            new PluginsMarketplaceAddParams { Source = source, WorkspacePath = workspacePath },
            ct);
    }

    public Task<PluginsMarketplaceMutationResult> RemoveMarketplaceAsync(string marketplace,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(marketplace);
        return CallAsync<PluginsMarketplaceRemoveParams, PluginsMarketplaceMutationResult>(
            DomainProtocol.Methods.PluginsMarketplaceRemove,
            new PluginsMarketplaceRemoveParams
            {
                Marketplace = marketplace,
                WorkspacePath = workspacePath,
            },
            ct);
    }

    public Task<PluginsMarketplaceMutationResult> UpdateMarketplaceAsync(string? marketplace = null,
        string? workspacePath = null, CancellationToken ct = default) =>
        CallAsync<PluginsMarketplaceUpdateParams, PluginsMarketplaceMutationResult>(
            DomainProtocol.Methods.PluginsMarketplaceUpdate,
            new PluginsMarketplaceUpdateParams
            {
                Marketplace = marketplace,
                WorkspacePath = workspacePath,
            },
            ct);

    public Task<JsonElement> SetWorkspaceTrustAsync(string pluginRoot, string declarationDigest,
        bool trusted, string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginRoot);
        ArgumentException.ThrowIfNullOrEmpty(declarationDigest);
        return CallAsync<PluginsWorkspaceTrustParams, JsonElement>(
            DomainProtocol.Methods.PluginsWorkspaceTrust,
            new PluginsWorkspaceTrustParams
            {
                PluginRoot = pluginRoot,
                DeclarationDigest = declarationDigest,
                Trusted = trusted,
                WorkspacePath = workspacePath,
            },
            ct);
    }

    private Task<TResult> CallAsync<TParams, TResult>(string method, TParams parameters,
        CancellationToken ct) where TParams : notnull =>
        _rpc.RequestAsync(method, ZCodeJson.SerializeToElement(parameters),
            ZCodeJson.Info<TResult>(), ct: ct);
}
