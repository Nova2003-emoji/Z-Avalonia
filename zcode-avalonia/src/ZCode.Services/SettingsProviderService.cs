using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Settings, user instructions and personal-provider management over Domain RPC v1
/// (<c>setting.*</c> / <c>provider.*</c>).
/// <para>
/// API keys cross this boundary only as plaintext input to <c>provider.save</c>; hostd seals
/// them with <c>credsec</c> before writing <c>provider_config.json</c>. Nothing here reads or
/// writes credential files directly.
/// </para>
/// </summary>
public interface ISettingsProviderService
{
    Task<SettingResult> GetSettingsAsync(string? workspacePath = null, CancellationToken ct = default);

    Task<SettingResult> UpdateSettingsAsync(Dictionary<string, JsonElement> patch,
        string? workspacePath = null, CancellationToken ct = default);

    Task<UserInstructionsResult> GetUserInstructionsAsync(string? workspacePath = null,
        CancellationToken ct = default);

    Task<UserInstructionsResult> SaveUserInstructionsAsync(string content,
        string? workspacePath = null, CancellationToken ct = default);

    Task<ProviderListResult> ListProvidersAsync(string? workspacePath = null,
        CancellationToken ct = default);

    Task<ProviderSaveResult> SaveProviderAsync(ProviderSaveParams provider,
        CancellationToken ct = default);

    Task<ProviderDeleteResult> DeleteProviderAsync(string providerId, CancellationToken ct = default);

    Task<ProviderSetEnabledResult> SetProviderEnabledAsync(string providerId, bool enabled,
        CancellationToken ct = default);

    Task<ProviderTestResult> TestProviderConnectivityAsync(string providerId, string? modelId = null,
        string? workspacePath = null, CancellationToken ct = default);

    /// <summary><c>provider.listModels</c>: probe the provider's standard <c>/v1/models</c>.</summary>
    Task<ProviderListModelsResult> ListModelsAsync(ProviderListModelsParams parameters,
        CancellationToken ct = default);

    /// <summary><c>provider.resolveModelConfig</c>: match a model ID against built-in smart config rules.</summary>
    Task<ProviderResolveModelConfigResult> ResolveModelConfigAsync(string modelId, string? apiType = null,
        string? baseUrl = null, string? providerName = null, CancellationToken ct = default) =>
        Task.FromResult(new ProviderResolveModelConfigResult { ModelId = modelId ?? string.Empty });

    /// <summary>Sync the models.dev smart model catalog (default: best-effort no-op).</summary>
    Task<ProviderRefreshModelsCatalogResult> RefreshModelsCatalogAsync(bool force = true,
        CancellationToken ct = default) =>
        Task.FromResult(new ProviderRefreshModelsCatalogResult { Success = false, Message = "not supported" });
}

public sealed class RpcSettingsProviderService(RpcClient rpc) : ISettingsProviderService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<SettingResult> GetSettingsAsync(string? workspacePath = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new SettingGetParams { WorkspacePath = workspacePath });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SettingGet,
            parameters,
            ZCodeJson.Info<SettingResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SettingResult> UpdateSettingsAsync(Dictionary<string, JsonElement> patch,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var parameters = ZCodeJson.SerializeToElement(new SettingUpdateParams
        {
            Patch = patch,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SettingUpdate,
            parameters,
            ZCodeJson.Info<SettingResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<UserInstructionsResult> GetUserInstructionsAsync(string? workspacePath = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new UserInstructionsParams { WorkspacePath = workspacePath });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SettingGetUserInstructions,
            parameters,
            ZCodeJson.Info<UserInstructionsResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<UserInstructionsResult> SaveUserInstructionsAsync(string content,
        string? workspacePath = null, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new SaveUserInstructionsParams
        {
            Content = content ?? string.Empty,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SettingSaveUserInstructions,
            parameters,
            ZCodeJson.Info<UserInstructionsResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProviderListResult> ListProvidersAsync(string? workspacePath = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new ProviderListParams { WorkspacePath = workspacePath });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.ProviderList,
            parameters,
            ZCodeJson.Info<ProviderListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProviderSaveResult> SaveProviderAsync(ProviderSaveParams provider,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrWhiteSpace(provider.ProviderName))
        {
            throw new ArgumentException("providerName is required", nameof(provider));
        }
        var parameters = ZCodeJson.SerializeToElement(provider);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.ProviderSave,
            parameters,
            ZCodeJson.Info<ProviderSaveResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProviderDeleteResult> DeleteProviderAsync(string providerId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerId);
        var parameters = ZCodeJson.SerializeToElement(new ProviderDeleteParams { ProviderId = providerId });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.ProviderDelete,
            parameters,
            ZCodeJson.Info<ProviderDeleteResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProviderSetEnabledResult> SetProviderEnabledAsync(string providerId, bool enabled,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerId);
        var parameters = ZCodeJson.SerializeToElement(new ProviderSetEnabledParams
        {
            ProviderId = providerId,
            Enabled = enabled,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.ProviderSetEnabled,
            parameters,
            ZCodeJson.Info<ProviderSetEnabledResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProviderTestResult> TestProviderConnectivityAsync(string providerId,
        string? modelId = null, string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerId);
        var parameters = ZCodeJson.SerializeToElement(new ProviderTestParams
        {
            ProviderId = providerId,
            ModelId = modelId,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.ProviderTestConnectivity,
            parameters,
            ZCodeJson.Info<ProviderTestResult>(),
            TimeSpan.FromMinutes(3),
            ct).ConfigureAwait(false);
    }

    public async Task<ProviderListModelsResult> ListModelsAsync(ProviderListModelsParams parameters,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var element = ZCodeJson.SerializeToElement(parameters);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.ProviderListModels,
            element,
            ZCodeJson.Info<ProviderListModelsResult>(),
            TimeSpan.FromSeconds(15),
            ct).ConfigureAwait(false);
    }

    public async Task<ProviderResolveModelConfigResult> ResolveModelConfigAsync(string modelId,
        string? apiType = null, string? baseUrl = null, string? providerName = null,
        CancellationToken ct = default)
    {
        var element = ZCodeJson.SerializeToElement(new ProviderResolveModelConfigParams
        {
            ModelId = modelId ?? string.Empty,
            ApiType = apiType,
            BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.Trim(),
            ProviderName = string.IsNullOrWhiteSpace(providerName) ? null : providerName.Trim(),
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.ProviderResolveModelConfig,
            element,
            ZCodeJson.Info<ProviderResolveModelConfigResult>(),
            TimeSpan.FromSeconds(5),
            ct).ConfigureAwait(false);
    }

    public async Task<ProviderRefreshModelsCatalogResult> RefreshModelsCatalogAsync(bool force = true,
        CancellationToken ct = default)
    {
        var element = ZCodeJson.SerializeToElement(new ProviderRefreshModelsCatalogParams { Force = force });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.ProviderRefreshModelsCatalog,
            element,
            ZCodeJson.Info<ProviderRefreshModelsCatalogResult>(),
            TimeSpan.FromSeconds(30),
            ct).ConfigureAwait(false);
    }
}
