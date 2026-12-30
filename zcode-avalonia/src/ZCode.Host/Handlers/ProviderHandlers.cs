using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers <c>provider.*</c> RPC handlers:
/// <c>provider.list</c>, <c>provider.save</c>, <c>provider.delete</c>,
/// <c>provider.setEnabled</c>, <c>provider.listModels</c>, and <c>provider.testConnectivity</c>.
/// </summary>
public sealed class ProviderHandlers
{
    private static readonly TimeSpan RefreshRegistryTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConnectivityTimeout = TimeSpan.FromSeconds(120);

    private readonly ProviderConfigStore _store;
    private readonly AgentSupervisor? _supervisor;
    private readonly WorkspaceResolver? _workspace;

    public ProviderHandlers(
        ProviderConfigStore store,
        AgentSupervisor? supervisor = null,
        WorkspaceResolver? workspace = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _supervisor = supervisor;
        _workspace = workspace;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.ProviderList, HandleList);
        dispatcher.Register(DomainProtocol.Methods.ProviderSave, HandleSave);
        dispatcher.Register(DomainProtocol.Methods.ProviderDelete, HandleDelete);
        dispatcher.Register(DomainProtocol.Methods.ProviderSetEnabled, HandleSetEnabled);
        dispatcher.Register(DomainProtocol.Methods.ProviderListModels, HandleListModels);
        dispatcher.Register(DomainProtocol.Methods.ProviderResolveModelConfig, HandleResolveModelConfig);
        dispatcher.Register(DomainProtocol.Methods.ProviderRefreshModelsCatalog, HandleRefreshModelsCatalog);
        if (_supervisor is not null && _workspace is not null)
        {
            dispatcher.Register(DomainProtocol.Methods.ProviderTestConnectivity, HandleTestConnectivity);
        }
    }

    private ValueTask<byte[]> HandleList(JsonElement? p, CancellationToken ct)
    {
        var (providers, defaultProviderId) = _store.ListProviders();
        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("providers");
            w.WriteStartArray();
            foreach (var prov in providers)
                WriteProviderSummary(w, prov);
            w.WriteEndArray();
            w.WriteNumber("revision", _store.Revision);
            if (defaultProviderId is not null)
                w.WriteString("defaultProviderId", defaultProviderId);
        });
        return ValueTask.FromResult(bytes);
    }

    private async ValueTask<byte[]> HandleSave(JsonElement? p, CancellationToken ct)
    {
        var saved = _store.SaveProvider(p);
        if (_supervisor is not null)
        {
            await _supervisor.RefreshProviderRegistriesAsync("provider-save", RefreshRegistryTimeout, ct)
                .ConfigureAwait(false);
        }
        return InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("provider");
            WriteProviderSummary(w, saved);
            w.WriteNumber("revision", _store.Revision);
        });
    }

    private async ValueTask<byte[]> HandleDelete(JsonElement? p, CancellationToken ct)
    {
        var providerId = HostDatabase.GetTrimmedString(p, "providerId")
            ?? throw HostRpcException.InvalidParams("providerId is required");

        _store.DeleteProvider(providerId);
        if (_supervisor is not null)
        {
            await _supervisor.RefreshProviderRegistriesAsync("provider-delete", RefreshRegistryTimeout, ct)
                .ConfigureAwait(false);
        }
        return InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteString("deleted", providerId);
            w.WriteNumber("revision", _store.Revision);
        });
    }

    private async ValueTask<byte[]> HandleSetEnabled(JsonElement? p, CancellationToken ct)
    {
        var providerId = HostDatabase.GetTrimmedString(p, "providerId")
            ?? throw HostRpcException.InvalidParams("providerId is required");
        var enabled = HostDatabase.GetBool(p, "enabled")
            ?? throw HostRpcException.InvalidParams("enabled is required");

        var updated = _store.SetProviderEnabled(providerId, enabled);
        if (_supervisor is not null)
        {
            await _supervisor.RefreshProviderRegistriesAsync("provider-set-enabled", RefreshRegistryTimeout, ct)
                .ConfigureAwait(false);
        }
        return InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("provider");
            WriteProviderSummary(w, updated);
            w.WriteNumber("revision", _store.Revision);
        });
    }

    private async ValueTask<byte[]> HandleListModels(JsonElement? p, CancellationToken ct)
    {
        var providerId = HostDatabase.GetTrimmedString(p, "providerId");
        var baseUrl = HostDatabase.GetTrimmedString(p, "baseUrl");
        var apiType = HostDatabase.GetTrimmedString(p, "apiType");
        var apiKey = HostDatabase.GetTrimmedString(p, "apiKey");

        var (resolvedId, resolvedBaseUrl, models, modelDetails) = await _store
            .ListRemoteModelsAsync(providerId, baseUrl, apiType, apiKey, ct)
            .ConfigureAwait(false);

        return InProcessHostDispatcher.WriteJsonObject(w =>
        {
            if (resolvedId is not null) w.WriteString("providerId", resolvedId);
            else w.WriteNull("providerId");
            w.WriteString("baseUrl", resolvedBaseUrl);
            w.WritePropertyName("models");
            w.WriteStartArray();
            foreach (var m in models) w.WriteStringValue(m);
            w.WriteEndArray();
            w.WritePropertyName("modelDetails");
            w.WriteStartArray();
            foreach (var d in modelDetails)
            {
                w.WriteStartObject();
                w.WriteString("modelId", d.ModelId);
                if (d.ContextWindow is > 0) w.WriteNumber("contextWindow", d.ContextWindow.Value);
                w.WriteBoolean("supportsVision", d.SupportsVision);
                w.WriteBoolean("matchedSmartConfig", d.MatchedSmartConfig);
                if (d.ConfigSource is not null) w.WriteString("configSource", d.ConfigSource);
                if (!string.IsNullOrWhiteSpace(d.DisplayName)) w.WriteString("displayName", d.DisplayName);
                WriteCapabilities(w, d.MaxOutputTokens, d.ReasoningLevels, d.SupportsPdf, d.SupportsAudio,
                    d.SupportsVideo, d.SupportsToolCall, d.SupportsJsonSchemaOutput,
                    d.SupportsNativeWebSearch, d.SupportsMidConversationSystem);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
    }

    private ValueTask<byte[]> HandleResolveModelConfig(JsonElement? p, CancellationToken ct)
    {
        var modelId = HostDatabase.GetTrimmedString(p, "modelId") ?? string.Empty;
        var apiType = HostDatabase.GetTrimmedString(p, "apiType");
        var baseUrl = HostDatabase.GetTrimmedString(p, "baseUrl");
        var providerName = HostDatabase.GetTrimmedString(p, "providerName");
        var resolved = _store.ResolveModelConfig(modelId, apiType, baseUrl, providerName);

        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteString("modelId", resolved.ModelId);
            w.WriteBoolean("matchedSmartConfig", resolved.Matched);
            if (resolved.MatchedPattern is not null) w.WriteString("matchedPattern", resolved.MatchedPattern);
            if (resolved.ContextWindow is > 0) w.WriteNumber("contextWindow", resolved.ContextWindow.Value);
            w.WriteBoolean("supportsVision", resolved.SupportsVision);
            if (resolved.ConfigSource is not null) w.WriteString("configSource", resolved.ConfigSource);
            if (!string.IsNullOrWhiteSpace(resolved.DisplayName)) w.WriteString("displayName", resolved.DisplayName);
            WriteCapabilities(w, resolved.MaxOutputTokens, resolved.ReasoningLevels, resolved.SupportsPdf,
                resolved.SupportsAudio, resolved.SupportsVideo, resolved.SupportsToolCall,
                resolved.SupportsJsonSchemaOutput, resolved.SupportsNativeWebSearch,
                resolved.SupportsMidConversationSystem);
        });
        return ValueTask.FromResult(bytes);
    }

    private async ValueTask<byte[]> HandleRefreshModelsCatalog(JsonElement? p, CancellationToken ct)
    {
        var force = HostDatabase.GetBool(p, "force") ?? true;
        var result = await _store.RefreshModelsCatalogAsync(force, ct).ConfigureAwait(false);

        return InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteBoolean("success", result.Success);
            w.WriteNumber("providerCount", result.ProviderCount);
            w.WriteNumber("modelCount", result.ModelCount);
            w.WriteBoolean("fromCache", result.FromCache);
            if (result.FetchedAtUtc is { } fetchedAt) w.WriteNumber("fetchedAtUtc", fetchedAt.ToUnixTimeMilliseconds());
            else w.WriteNull("fetchedAtUtc");
            if (!string.IsNullOrWhiteSpace(result.Message)) w.WriteString("message", result.Message);
        });
    }

    private async ValueTask<byte[]> HandleTestConnectivity(JsonElement? p, CancellationToken ct)
    {
        var providerId = HostDatabase.GetTrimmedString(p, "providerId")
            ?? throw HostRpcException.InvalidParams("providerId is required");
        var explicitModelId = HostDatabase.GetTrimmedString(p, "modelId");

        var (providers, _) = _store.ListProviders();
        var provider = providers.FirstOrDefault(x => string.Equals(x.ProviderId, providerId, StringComparison.Ordinal))
            ?? throw new HostRpcException(HostErrorCodes.ProviderError, $"provider.not-found: {providerId}", "provider.not-found");

        var modelId = explicitModelId ?? provider.Models.FirstOrDefault()?.ModelId;
        if (string.IsNullOrWhiteSpace(modelId))
            throw new HostRpcException(HostErrorCodes.ProviderError, $"provider.no-models: {providerId}", "provider.no-models");

        var ws = _workspace!.Resolve(p);
        IAgentClient agent;
        try
        {
            agent = await _supervisor!.EnsureAsync(ws, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return WriteConnectivityResult(false, ex.Message);
        }

        // Best-effort refresh registry (15s)
        try
        {
            await agent.RequestAsync("provider/refreshRegistry", new JsonObject
            {
                ["reason"] = "test-model-connectivity",
            }, RefreshRegistryTimeout, ct).ConfigureAwait(false);
        }
        catch
        {
            // Ignored per Rust provider.rs.
        }

        try
        {
            var reasoningLevel = _store.ResolveDefaultReasoningLevel(providerId, modelId);
            var res = await agent.RequestAsync("provider/testModelConnectivity", new JsonObject
            {
                ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
                ["selection"] = new JsonObject
                {
                    ["providerId"] = providerId,
                    ["modelId"] = modelId,
                    ["options"] = new JsonObject
                    {
                        ["reasoningLevel"] = reasoningLevel,
                    },
                },
            }, ConnectivityTimeout, ct).ConfigureAwait(false);

            bool success = res?["success"] is JsonValue sv && sv.TryGetValue<bool>(out var sb)
                ? sb
                : (res?["ok"] is JsonValue ov && ov.TryGetValue<bool>(out var ob) ? ob : true);
            var msg = V4ProtocolTranslator.FindString(res?["error"] as JsonObject, "message")
                ?? V4ProtocolTranslator.FindString(res as JsonObject, "message");
            msg = HumanizeProviderMessage(msg, providerId, provider.ProviderName);
            return WriteConnectivityResult(success, msg);
        }
        catch (HostRpcException ex) when (ex.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
        {
            return WriteConnectivityResult(false, "provider.test-timeout");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return WriteConnectivityResult(false, HumanizeProviderMessage(ex.Message, providerId, provider.ProviderName));
        }
    }

    private static string? HumanizeProviderMessage(string? message, string providerId, string? providerName)
    {
        if (string.IsNullOrWhiteSpace(message)) return message;
        var map = !string.IsNullOrWhiteSpace(providerId) && !string.IsNullOrWhiteSpace(providerName)
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [providerId] = providerName }
            : null;
        return ZCode.Domain.Models.ModelDisplayFormatter.HumanizeText(message, providerNames: map);
    }

    private static byte[] WriteConnectivityResult(bool success, string? message) =>
        InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteBoolean("success", success);
            if (!string.IsNullOrWhiteSpace(message))
                w.WriteString("message", message);
        });

    private static void WriteProviderSummary(Utf8JsonWriter w, ProviderSummaryRecord p)
    {
        w.WriteStartObject();
        w.WriteString("providerId", p.ProviderId);
        w.WriteString("providerName", p.ProviderName);
        w.WriteBoolean("enabled", p.Enabled);
        w.WriteString("baseUrl", p.BaseUrl);
        w.WriteString("apiType", p.ApiType);
        w.WriteBoolean("hasApiKey", p.HasApiKey);
        w.WritePropertyName("models");
        w.WriteStartArray();
        foreach (var m in p.Models)
        {
            w.WriteStartObject();
            w.WriteString("modelId", m.ModelId);
            w.WriteString("displayName", m.DisplayName);
            w.WriteBoolean("enabled", m.Enabled);
            w.WriteNumber("contextWindow", m.ContextWindow);
            w.WriteBoolean("supportsVision", m.SupportsVision);
            w.WriteBoolean("matchedSmartConfig", m.MatchedSmartConfig);
            if (m.ConfigSource is not null) w.WriteString("configSource", m.ConfigSource);
            WriteCapabilities(w, m.MaxOutputTokens, m.ReasoningLevels, m.SupportsPdf, m.SupportsAudio,
                m.SupportsVideo, m.SupportsToolCall, m.SupportsJsonSchemaOutput,
                m.SupportsNativeWebSearch, m.SupportsMidConversationSystem);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteCapabilities(
        Utf8JsonWriter w,
        long? maxOutputTokens,
        string[]? reasoningLevels,
        bool supportsPdf,
        bool supportsAudio,
        bool supportsVideo,
        bool supportsToolCall,
        bool supportsJsonSchemaOutput,
        bool supportsNativeWebSearch,
        bool supportsMidConversationSystem)
    {
        if (maxOutputTokens is > 0) w.WriteNumber("maxOutputTokens", maxOutputTokens.Value);
        if (reasoningLevels is { Length: > 0 })
        {
            w.WritePropertyName("reasoningLevels");
            w.WriteStartArray();
            foreach (var level in reasoningLevels) w.WriteStringValue(level);
            w.WriteEndArray();
        }
        w.WriteBoolean("supportsPdf", supportsPdf);
        w.WriteBoolean("supportsAudio", supportsAudio);
        w.WriteBoolean("supportsVideo", supportsVideo);
        w.WriteBoolean("supportsToolCall", supportsToolCall);
        w.WriteBoolean("supportsJsonSchemaOutput", supportsJsonSchemaOutput);
        w.WriteBoolean("supportsNativeWebSearch", supportsNativeWebSearch);
        w.WriteBoolean("supportsMidConversationSystem", supportsMidConversationSystem);
    }
}
