using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ZCode.Host.Host;
using ZCode.Host.Security;

namespace ZCode.Host.Storage;

public sealed record ProviderModelSummary(
    string ModelId,
    string DisplayName,
    bool Enabled,
    long ContextWindow,
    bool SupportsVision = false,
    bool MatchedSmartConfig = false,
    string[]? ReasoningLevels = null,
    string? ConfigSource = null,
    long? MaxOutputTokens = null,
    bool SupportsPdf = false,
    bool SupportsAudio = false,
    bool SupportsVideo = false,
    bool SupportsToolCall = false,
    bool SupportsJsonSchemaOutput = false,
    bool SupportsNativeWebSearch = false,
    bool SupportsMidConversationSystem = false);

public sealed record FetchedRemoteModel(
    string ModelId,
    long? ContextWindow,
    bool SupportsVision,
    bool MatchedSmartConfig,
    long? MaxOutputTokens,
    string? ConfigSource = null,
    string? DisplayName = null,
    string[]? ReasoningLevels = null,
    bool SupportsPdf = false,
    bool SupportsAudio = false,
    bool SupportsVideo = false,
    bool SupportsToolCall = false,
    bool SupportsJsonSchemaOutput = false,
    bool SupportsNativeWebSearch = false,
    bool SupportsMidConversationSystem = false);

public sealed record ProviderSummaryRecord(
    string ProviderId,
    string ProviderName,
    bool Enabled,
    string BaseUrl,
    string ApiType,
    bool HasApiKey,
    IReadOnlyList<ProviderModelSummary> Models);

/// <summary>
/// Manages <c>&lt;home&gt;/.zcode/v2/provider_config.json</c> (atomic <c>0600</c> writes under
/// directory lock), mirrors keys into <see cref="CredentialStore"/> under <c>provider:{id}:apiKey</c>,
/// probes <c>/v1/models</c> directly via <see cref="HttpClient"/>, and provides opaque provider ID
/// humanization (<see cref="FormatDisplayModel"/>).
/// </summary>
public sealed partial class ProviderConfigStore : IDisposable
{
    public const int ListModelsTimeoutSeconds = 10;

    /// <summary>Hard cap on a <c>/v1/models</c> response body (a catalog of model IDs is small; 2 MiB is generous).</summary>
    public const int MaxModelsResponseBytes = 2 * 1024 * 1024;

    private readonly ZCodePaths _paths;
    private readonly CredentialStore _credStore;
    private readonly HttpClient? _ownedHttp;
    private readonly HttpClient _http;
    private readonly BuiltinModelRuleCatalog _builtinCatalog;
    private readonly ModelsDevCatalog? _ownedModelsDevCatalog;
    private readonly ModelsDevCatalog _modelsDevCatalog;
    private readonly Lock _writeGate = new();
    private long _revision;

    public ProviderConfigStore(
        ZCodePaths paths,
        CredentialStore credStore,
        HttpClient? httpClient = null,
        BuiltinModelRuleCatalog? builtinCatalog = null,
        ModelsDevCatalog? modelsDevCatalog = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _credStore = credStore ?? throw new ArgumentNullException(nameof(credStore));
        // Only the default client gets the hardened handler: an injected client (tests, callers that
        // need a specific policy) keeps full control over its own transport.
        if (httpClient is null)
        {
            _ownedHttp = new HttpClient(BoundedHttp.CreateDefaultHandler())
            {
                Timeout = TimeSpan.FromSeconds(ListModelsTimeoutSeconds),
            };
            _http = _ownedHttp;
        }
        else
        {
            _http = httpClient;
        }
        _builtinCatalog = builtinCatalog ?? new BuiltinModelRuleCatalog(() => _paths.DiscoverBuiltinProviderConfig());
        if (modelsDevCatalog is null)
        {
            _ownedModelsDevCatalog = new ModelsDevCatalog(() => Path.Combine(_paths.ZCodeHome, "cache"));
            _modelsDevCatalog = _ownedModelsDevCatalog;
        }
        else
        {
            _modelsDevCatalog = modelsDevCatalog;
        }

        EnsureSchemaCompliantOnDisk();
    }

    public void Dispose()
    {
        _ownedHttp?.Dispose();
        _ownedModelsDevCatalog?.Dispose();
    }

    /// <summary>
    /// Resolve smart configuration for <paramref name="modelId"/> with the following precedence:
    /// <list type="number">
    /// <item><c>zcode-builtin.json</c> (wire-exact, including <c>optionSpecs.reasoningLevel.map</c>),</item>
    /// <item><c>models.dev</c> (context/vision/limits, never fabricating an agent wire map).</item>
    /// </list>
    /// Builtin matches opportunistically borrow any context/output/display name models.dev knows
    /// but the builtin rule left null.
    /// </summary>
    public ResolvedModelSmartConfig ResolveModelConfig(
        string modelId,
        string? apiType = null,
        string? baseUrl = null,
        string? providerName = null)
    {
        var builtin = _builtinCatalog.Resolve(modelId, apiType);
        var modelsDev = _modelsDevCatalog.Resolve(modelId, baseUrl, providerName);

        if (builtin.Matched)
        {
            // Builtin rules own the result; models.dev only fills fields the builtin rule left unset.
            var bProps = builtin.MergedConfig?["properties"];
            var bInput = bProps?["inputFormat"];
            return builtin with
            {
                ConfigSource = "builtin",
                ContextWindow = builtin.ContextWindow ?? modelsDev?.ContextWindow,
                MaxOutputTokens = builtin.MaxOutputTokens ?? modelsDev?.MaxOutputTokens,
                DisplayName = builtin.DisplayName ?? modelsDev?.DisplayName,
                ReasoningLevels = builtin.ReasoningLevels ?? modelsDev?.ReasoningLevels,
                SupportsPdf = bInput?["supportsPdf"] is not null ? builtin.SupportsPdf : (modelsDev?.SupportsPdf ?? builtin.SupportsPdf),
                SupportsAudio = bInput?["supportsAudio"] is not null ? builtin.SupportsAudio : (modelsDev?.SupportsAudio ?? builtin.SupportsAudio),
                SupportsVideo = bInput?["supportsVideo"] is not null ? builtin.SupportsVideo : (modelsDev?.SupportsVideo ?? builtin.SupportsVideo),
                SupportsToolCall = bProps?["supportsToolCall"] is not null ? builtin.SupportsToolCall : (modelsDev?.SupportsToolCall ?? builtin.SupportsToolCall),
                SupportsJsonSchemaOutput = bProps?["supportsJsonSchemaOutput"] is not null ? builtin.SupportsJsonSchemaOutput : (modelsDev?.SupportsJsonSchemaOutput ?? builtin.SupportsJsonSchemaOutput),
            };
        }

        if (modelsDev is null)
            return ResolvedModelSmartConfig.Unmatched(modelId?.Trim() ?? string.Empty);

        return new ResolvedModelSmartConfig(
            modelId?.Trim() ?? string.Empty,
            Matched: true,
            MatchedPattern: $"models.dev:{modelsDev.ProviderSlug}/{modelsDev.ModelId}",
            ContextWindow: modelsDev.ContextWindow,
            SupportsVision: modelsDev.SupportsVision,
            MaxOutputTokens: modelsDev.MaxOutputTokens,
            MergedConfig: modelsDev.ToConfigJsonObject(),
            ConfigSource: "models.dev",
            DisplayName: modelsDev.DisplayName,
            ReasoningLevels: modelsDev.ReasoningLevels,
            SupportsPdf: modelsDev.SupportsPdf,
            SupportsAudio: modelsDev.SupportsAudio,
            SupportsVideo: modelsDev.SupportsVideo,
            SupportsToolCall: modelsDev.SupportsToolCall ?? false,
            SupportsJsonSchemaOutput: modelsDev.SupportsJsonSchemaOutput ?? false);
    }

    /// <summary>
    /// Refresh the models.dev catalog (best-effort; never throws for network/parse failures).
    /// </summary>
    public Task<ModelsDevRefreshResult> RefreshModelsCatalogAsync(bool forceRefresh = true, CancellationToken ct = default) =>
        _modelsDevCatalog.EnsureFreshAsync(forceRefresh, ct);

    /// <summary>
    /// Resolve the effective default <c>reasoningLevel</c> for a provider/model pair from saved
    /// <c>provider_config.json</c> rules or built-in <c>zcode-builtin.json</c> <c>optionSpecs</c>.
    /// </summary>
    public string ResolveDefaultReasoningLevel(string providerId, string modelId)
    {
        var (providers, _) = ListProviders();
        var provider = providers.FirstOrDefault(p => string.Equals(p.ProviderId, providerId, StringComparison.Ordinal));
        var levels = provider?.Models
            .FirstOrDefault(m => string.Equals(m.ModelId, modelId, StringComparison.Ordinal))
            ?.ReasoningLevels;

        if (levels is null || levels.Length == 0)
        {
            var smart = _builtinCatalog.Resolve(modelId, provider?.ApiType);
            levels = ExtractReasoningLevels(smart.MergedConfig);
        }

        if (levels is { Length: > 0 })
        {
            return levels[^1];
        }

        return "max";
    }

    public long Revision => Volatile.Read(ref _revision);

    public (List<ProviderSummaryRecord> Providers, string? DefaultProviderId) ListProviders()
    {
        var root = LoadCheckedOrEmpty();
        var config = root["config"] as JsonObject;
        var defaultProviderId = config?["defaultModelSelection"]?["providerId"]?.GetValue<string>();

        var rulesById = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var rulesOrder = new List<string>();
        if (config?["providerConfigRules"]?["providerRules"] is JsonArray rulesArr)
        {
            foreach (var item in rulesArr)
            {
                if (item is not JsonObject obj) continue;
                var pid = obj["providerId"]?.GetValue<string>()?.Trim();
                if (string.IsNullOrEmpty(pid)) continue;
                if (!rulesById.ContainsKey(pid)) rulesOrder.Add(pid);
                rulesById[pid] = obj;
            }
        }

        // Index model rules by (providerId, modelId)
        var modelRules = new Dictionary<(string, string), JsonObject>();
        if (config?["modelConfigRules"]?["providerModelRules"] is JsonArray mArr)
        {
            foreach (var item in mArr)
            {
                if (item is not JsonObject mObj) continue;
                var pid = mObj["providerId"]?.GetValue<string>();
                var mid = mObj["modelId"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(pid) && !string.IsNullOrEmpty(mid))
                    modelRules[(pid, mid)] = mObj;
            }
        }

        var orderedIds = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (config?["providerOrder"] is JsonArray orderArr)
        {
            foreach (var item in orderArr)
            {
                var pid = item?.GetValue<string>()?.Trim();
                if (!string.IsNullOrEmpty(pid) && rulesById.ContainsKey(pid) && seen.Add(pid))
                    orderedIds.Add(pid);
            }
        }
        foreach (var pid in rulesOrder)
        {
            if (seen.Add(pid)) orderedIds.Add(pid);
        }

        var sidecarLabels = LoadModelLabels();
        var summaries = new List<ProviderSummaryRecord>(orderedIds.Count);
        foreach (var pid in orderedIds)
        {
            summaries.Add(BuildSummary(pid, rulesById[pid], modelRules, sidecarLabels));
        }

        return (summaries, string.IsNullOrWhiteSpace(defaultProviderId) ? null : defaultProviderId);
    }

    public ProviderSummaryRecord SaveProvider(JsonElement? req)
    {
        if (req is not { ValueKind: JsonValueKind.Object } obj)
            throw HostRpcException.InvalidParams("params must be an object");

        var reqId = HostDatabase.GetTrimmedString(req, "providerId");
        var reqName = HostDatabase.GetTrimmedString(req, "providerName");
        if (reqName is null && reqId is null)
            throw HostRpcException.InvalidParams("providerName is required");

        var providerId = reqId ?? $"provider-{Guid.NewGuid():N}";
        var providerName = reqName ?? providerId;
        var enabled = HostDatabase.GetBool(req, "enabled") ?? true;
        var baseUrl = HostDatabase.GetTrimmedString(req, "baseUrl") ?? string.Empty;
        var apiType = NormalizeApiType(HostDatabase.GetTrimmedString(req, "apiType"));
        var apiKey = HostDatabase.GetTrimmedString(req, "apiKey");
        var clearApiKey = HostDatabase.GetBool(req, "clearApiKey") ?? false;

        var models = new List<ModelSaveInput>();
        if (obj.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in modelsEl.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object)
                    throw HostRpcException.InvalidParams("models[].modelId is required");
                var mid = HostDatabase.GetTrimmedString(m, "modelId")
                    ?? throw HostRpcException.InvalidParams("models[].modelId is required");
                var mEnabled = HostDatabase.GetBool(m, "enabled") ?? true;
                var cw = HostDatabase.GetInt64(m, "contextWindow");
                if (cw is <= 0) cw = null;
                var maxOutput = HostDatabase.GetInt64(m, "maxOutputTokens");
                if (maxOutput is <= 0) maxOutput = null;
                var reasoningLevels = ParseReasoningLevels(m);
                models.Add(new ModelSaveInput(
                    mid,
                    mEnabled,
                    cw,
                    HostDatabase.GetBool(m, "supportsVision"),
                    HostDatabase.GetTrimmedString(m, "displayName"),
                    maxOutput,
                    reasoningLevels,
                    HostDatabase.GetBool(m, "supportsPdf"),
                    HostDatabase.GetBool(m, "supportsAudio"),
                    HostDatabase.GetBool(m, "supportsVideo"),
                    HostDatabase.GetBool(m, "supportsToolCall"),
                    HostDatabase.GetBool(m, "supportsJsonSchemaOutput"),
                    HostDatabase.GetBool(m, "supportsNativeWebSearch"),
                    HostDatabase.GetBool(m, "supportsMidConversationSystem")));
            }
        }

        lock (_writeGate)
        {
            // Seal or clear master copy in credentials.json
            var credKey = $"provider:{providerId}:apiKey";
            if (clearApiKey)
            {
                _credStore.UpdateMany([(credKey, null)]);
            }
            else if (apiKey is not null)
            {
                _credStore.UpdateMany([(credKey, apiKey)]);
            }

            var root = LoadCheckedOrEmpty();
            var labels = LoadModelLabels();
            SanitizeProviderConfigForOfficialSchema(root, labels);
            var config = EnsureConfigObject(root);
            var providerRules = EnsureArray(EnsureObject(config, "providerConfigRules"), "providerRules");
            var providerOrder = EnsureArray(config, "providerOrder");
            var modelConfigRules = EnsureObject(config, "modelConfigRules");
            var providerModelRules = EnsureArray(modelConfigRules, "providerModelRules");
            var manualModelRules = EnsureArray(modelConfigRules, "manualProviderModelRules");

            // Find existing provider rule to preserve existing apiKey if neither apiKey nor clearApiKey given
            JsonObject? existingRule = null;
            int existingIdx = -1;
            for (int i = 0; i < providerRules.Count; i++)
            {
                if (providerRules[i] is JsonObject r && r["providerId"]?.GetValue<string>() == providerId)
                {
                    existingRule = r;
                    existingIdx = i;
                    break;
                }
            }

            string effectiveApiKey = clearApiKey
                ? string.Empty
                : apiKey
                  ?? existingRule?["config"]?["access"]?["apiKey"]?.GetValue<string>()
                  ?? string.Empty;

            var modelIdList = models.Select(m => m.ModelId).Distinct(StringComparer.Ordinal).ToList();
            var modelIdsNode1 = new JsonArray(modelIdList.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray());
            var modelIdsNode2 = new JsonArray(modelIdList.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray());

            var newRule = new JsonObject
            {
                ["providerId"] = providerId,
                ["providerName"] = providerName,
                ["enabled"] = enabled,
                ["config"] = new JsonObject
                {
                    ["group"] = "standard-personal",
                    ["access"] = new JsonObject
                    {
                        ["type"] = "api-key",
                        ["apiKey"] = effectiveApiKey,
                    },
                    ["api"] = new JsonObject
                    {
                        ["type"] = apiType,
                        ["baseUrl"] = baseUrl,
                    },
                    ["personalModelIds"] = modelIdsNode1,
                    ["modelOrder"] = modelIdsNode2,
                },
            };

            if (existingIdx >= 0)
                providerRules[existingIdx] = newRule;
            else
                providerRules.Add((JsonNode)newRule);

            if (!providerOrder.Any(n => n?.GetValue<string>() == providerId))
                providerOrder.Add((JsonNode)JsonValue.Create(providerId)!);

            // Snapshot existing providerModelRules so custom fields (displayName, custom optionSpecs,
            // supportsPdf, etc.) are preserved when updating an existing provider.
            var existingModelConfigs = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var item in providerModelRules)
            {
                if (item is JsonObject ruleObj
                    && ruleObj["providerId"]?.GetValue<string>() == providerId
                    && ruleObj["modelId"]?.GetValue<string>() is { Length: > 0 } existingMid
                    && ruleObj["config"] is JsonObject existingCfg
                    && !existingModelConfigs.ContainsKey(existingMid))
                {
                    existingModelConfigs[existingMid] = existingCfg.DeepClone().AsObject();
                }
            }

            // Replace model rules for this provider (deduplicated by ModelId)
            RemoveProviderModelRules(providerModelRules, providerId);
            RemoveProviderModelRules(manualModelRules, providerId);

            var writtenModels = new HashSet<string>(StringComparer.Ordinal);
            var existingLabels = labels.TryGetValue(providerId, out var prevMap)
                ? new Dictionary<string, string>(prevMap, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            var nextLabels = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var model in models)
            {
                if (!writtenModels.Add(model.ModelId)) continue;
                var smart = ResolveModelConfig(model.ModelId, apiType, baseUrl, providerName);
                var effectiveCw = model.ContextWindow ?? smart.ContextWindow ?? 128000;
                existingModelConfigs.TryGetValue(model.ModelId, out var existingCfg);
                providerModelRules.Add((JsonNode)new JsonObject
                {
                    ["providerId"] = providerId,
                    ["modelId"] = model.ModelId,
                    ["config"] = BuildPersonalModelConfig(model, effectiveCw, smart, existingCfg),
                });

                if (!string.IsNullOrWhiteSpace(model.DisplayName)
                    && !string.Equals(model.DisplayName, model.ModelId, StringComparison.Ordinal))
                {
                    nextLabels[model.ModelId] = model.DisplayName;
                }
                else if (model.DisplayName is null
                    && existingLabels.TryGetValue(model.ModelId, out var preservedLabel)
                    && !string.IsNullOrWhiteSpace(preservedLabel))
                {
                    nextLabels[model.ModelId] = preservedLabel;
                }
            }

            if (nextLabels.Count > 0)
                labels[providerId] = nextLabels;
            else
                labels.Remove(providerId);

            WriteAtomicPrivate(root);
            SaveModelLabels(labels);
            Interlocked.Increment(ref _revision);
        }

        var (all, _) = ListProviders();
        return all.FirstOrDefault(p => p.ProviderId == providerId)
            ?? throw new HostRpcException(HostErrorCodes.InternalError, "provider.save: provider not found after write");
    }

    public void DeleteProvider(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            throw HostRpcException.InvalidParams("providerId is required");

        lock (_writeGate)
        {
            var root = LoadCheckedOrEmpty();
            var labels = LoadModelLabels();
            SanitizeProviderConfigForOfficialSchema(root, labels);
            var config = EnsureConfigObject(root);
            var providerRules = EnsureArray(EnsureObject(config, "providerConfigRules"), "providerRules");
            var providerOrder = EnsureArray(config, "providerOrder");
            var modelConfigRules = EnsureObject(config, "modelConfigRules");
            var providerModelRules = EnsureArray(modelConfigRules, "providerModelRules");
            var manualModelRules = EnsureArray(modelConfigRules, "manualProviderModelRules");

            for (int i = providerRules.Count - 1; i >= 0; i--)
            {
                if (providerRules[i] is JsonObject r && r["providerId"]?.GetValue<string>() == providerId)
                    providerRules.RemoveAt(i);
            }
            for (int i = providerOrder.Count - 1; i >= 0; i--)
            {
                if (providerOrder[i]?.GetValue<string>() == providerId)
                    providerOrder.RemoveAt(i);
            }
            RemoveProviderModelRules(providerModelRules, providerId);
            RemoveProviderModelRules(manualModelRules, providerId);

            var removedLabel = labels.Remove(providerId);
            WriteAtomicPrivate(root);
            if (removedLabel) SaveModelLabels(labels);
            _credStore.UpdateMany([($"provider:{providerId}:apiKey", null)]);
            Interlocked.Increment(ref _revision);
        }
    }

    public ProviderSummaryRecord SetProviderEnabled(string providerId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            throw HostRpcException.InvalidParams("providerId is required");

        lock (_writeGate)
        {
            var root = LoadCheckedOrEmpty();
            var labels = LoadModelLabels();
            var sanitized = SanitizeProviderConfigForOfficialSchema(root, labels);
            var config = EnsureConfigObject(root);
            var providerRules = EnsureArray(EnsureObject(config, "providerConfigRules"), "providerRules");

            JsonObject? target = null;
            foreach (var item in providerRules)
            {
                if (item is JsonObject r && r["providerId"]?.GetValue<string>() == providerId)
                {
                    target = r;
                    break;
                }
            }

            if (target is null)
                throw ProviderError("provider.not-found", $"provider.not-found: {providerId}");

            target["enabled"] = enabled;
            WriteAtomicPrivate(root);
            if (sanitized) SaveModelLabels(labels);
            Interlocked.Increment(ref _revision);
        }

        var (all, _) = ListProviders();
        return all.FirstOrDefault(p => p.ProviderId == providerId)
            ?? throw ProviderError("provider.not-found", $"provider.not-found: {providerId}");
    }

    // ── Direct /v1/models Probing (Exact port of provider_models.rs) ────────────────────────────

    public async Task<(string? ProviderId, string BaseUrl, List<string> Models, List<FetchedRemoteModel> ModelDetails)> ListRemoteModelsAsync(
        string? providerId,
        string? explicitBaseUrl,
        string? explicitApiType,
        string? explicitApiKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerId) && string.IsNullOrWhiteSpace(explicitBaseUrl))
            throw HostRpcException.InvalidParams("providerId or baseUrl is required");

        string baseUrl = explicitBaseUrl?.Trim() ?? string.Empty;
        string apiType = explicitApiType?.Trim() ?? string.Empty;
        string? apiKey = string.IsNullOrWhiteSpace(explicitApiKey) ? null : explicitApiKey.Trim();

        if (!string.IsNullOrWhiteSpace(providerId))
        {
            var (providers, _) = ListProviders();
            var saved = providers.FirstOrDefault(p => p.ProviderId == providerId)
                ?? throw ProviderError("provider.not-found", $"provider.not-found: {providerId}");
            if (string.IsNullOrEmpty(baseUrl)) baseUrl = saved.BaseUrl;
            if (string.IsNullOrEmpty(apiType)) apiType = saved.ApiType;
            if (apiKey is null)
            {
                try
                {
                    apiKey = _credStore.Get($"provider:{providerId}:apiKey");
                }
                catch { }
            }
        }

        if (string.IsNullOrEmpty(apiType)) apiType = "openai-chat-completions";

        // Warm the models.dev cache in parallel with /v1/models so slow/offline models.dev never
        // blocks starting the user's provider request.
        using var warmCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        warmCts.CancelAfter(TimeSpan.FromSeconds(2));
        var warmTask = WarmModelsDevAsync(warmCts.Token);

        try
        {
            var providerName = !string.IsNullOrWhiteSpace(providerId)
                ? ListProviders().Providers
                    .FirstOrDefault(p => string.Equals(p.ProviderId, providerId, StringComparison.Ordinal))
                    ?.ProviderName
                : null;

            var modelsUrl = BuildModelsUrl(baseUrl);
            using var req = new HttpRequestMessage(HttpMethod.Get, modelsUrl);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                if (apiType.Contains("anthropic", StringComparison.OrdinalIgnoreCase))
                {
                    req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                    req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                }
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw ProviderError("provider.failed", $"provider-models.request: {ex.Message}");
            }

            using (resp)
            {
                string body;
                try
                {
                    body = await BoundedHttp.ReadBodyAsync(resp, MaxModelsResponseBytes, ct).ConfigureAwait(false);
                }
                catch (BoundedHttp.BodyTooLargeException ex)
                {
                    throw ProviderError("provider.failed", $"provider-models.body: response exceeds {ex.MaxBytes} bytes");
                }
                catch (Exception ex)
                {
                    throw ProviderError("provider.failed", $"provider-models.body: {ex.Message}");
                }

                if (!resp.IsSuccessStatusCode)
                {
                    var snippet = body.Length > 160 ? body[..160] : body;
                    throw ProviderError("provider.failed", $"provider-models.status: HTTP {(int)resp.StatusCode} {snippet}");
                }

                // Wait briefly for the parallel models.dev warm-up (already bounded by 2s warmCts).
                await warmTask.ConfigureAwait(false);

                var parsed = ParseModelsResponseWithMetadata(body);
                var ids = new List<string>(parsed.Count);
                var details = new List<FetchedRemoteModel>(parsed.Count);
                foreach (var item in parsed)
                {
                    ids.Add(item.ModelId);
                    var smart = ResolveModelConfig(item.ModelId, apiType, baseUrl, providerName);
                    var contextWindow = smart.ContextWindow ?? item.ContextWindow;
                    var supportsVision = smart.Matched
                        ? smart.SupportsVision
                        : (item.SupportsVision ?? false);
                    var configSource = smart.ConfigSource
                        ?? (item.ContextWindow is > 0 || item.SupportsVision is not null ? "upstream" : null);
                    details.Add(new FetchedRemoteModel(
                        item.ModelId,
                        contextWindow,
                        supportsVision,
                        smart.Matched,
                        smart.MaxOutputTokens,
                        ConfigSource: configSource,
                        DisplayName: smart.DisplayName,
                        ReasoningLevels: smart.ReasoningLevels,
                        SupportsPdf: smart.SupportsPdf,
                        SupportsAudio: smart.SupportsAudio,
                        SupportsVideo: smart.SupportsVideo,
                        SupportsToolCall: smart.SupportsToolCall,
                        SupportsJsonSchemaOutput: smart.SupportsJsonSchemaOutput,
                        SupportsNativeWebSearch: smart.SupportsNativeWebSearch,
                        SupportsMidConversationSystem: smart.SupportsMidConversationSystem));
                }
                return (providerId, baseUrl, ids, details);
            }
        }
        finally
        {
            if (!warmTask.IsCompleted)
            {
                try { warmCts.Cancel(); } catch { }
                try { await warmTask.ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task WarmModelsDevAsync(CancellationToken ct)
    {
        try
        {
            await _modelsDevCatalog.EnsureFreshAsync(forceRefresh: false, ct).ConfigureAwait(false);
        }
        catch
        {
            // Ignored: models.dev is optional enrichment only.
        }
    }

    public static string BuildModelsUrl(string baseUrl)
    {
        var raw = baseUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(raw))
            throw ProviderError("provider.baseUrl is empty", "provider.baseUrl is empty");

        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw ProviderError("provider.baseUrl must be http(s)", "provider.baseUrl must be http(s)");
        }

        var suffixIndex = raw.IndexOfAny(['?', '#']);
        var pathPart = (suffixIndex >= 0 ? raw[..suffixIndex] : raw).TrimEnd('/');
        var queryAndFragment = suffixIndex >= 0 ? raw[suffixIndex..] : string.Empty;

        string[] suffixes = ["/chat/completions", "/completions", "/responses"];
        foreach (var sfx in suffixes)
        {
            if (pathPart.EndsWith(sfx, StringComparison.OrdinalIgnoreCase))
            {
                pathPart = pathPart[..^sfx.Length].TrimEnd('/');
                break;
            }
        }

        if (pathPart.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            return pathPart + queryAndFragment;

        // Any versioned path segment (/v1, /v2, /v3, /v4, /v1beta, /v1beta/openai, ...) already
        // pinpoints the API root: append /models to the versioned base instead of blindly adding /v1.
        if (HasVersionSegment(pathPart))
            return pathPart + "/models" + queryAndFragment;

        return pathPart + "/v1/models" + queryAndFragment;
    }

    private static bool HasVersionSegment(string url)
    {
        // Skip the "scheme://" part so a host like "example.com" is never matched as a segment.
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        var pathStart = schemeEnd >= 0 ? url.IndexOf('/', schemeEnd + 3) : url.IndexOf('/');
        if (pathStart < 0) return false;

        var path = url[pathStart..];
        var queryStart = path.IndexOfAny(['?', '#']);
        if (queryStart >= 0) path = path[..queryStart];

        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (VersionSegmentRegex().IsMatch(segment))
                return true;
        }
        return false;
    }

    [GeneratedRegex(@"^v\d+(?:alpha|beta)?\d*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex VersionSegmentRegex();

    public static List<string> ParseModelsResponse(string jsonBody) =>
        ParseModelsResponseWithMetadata(jsonBody).Select(m => m.ModelId).ToList();

    public sealed record ParsedRemoteModelMetadata(string ModelId, long? ContextWindow, bool? SupportsVision);

    public static List<ParsedRemoteModelMetadata> ParseModelsResponseWithMetadata(string jsonBody)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonBody);
        }
        catch (JsonException ex)
        {
            throw ProviderError("provider.failed", $"provider-models.parse: {ex.Message}");
        }

        using (doc)
        {
            JsonElement arr = default;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                arr = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "data", "models", "result", "items" })
                {
                    if (doc.RootElement.TryGetProperty(key, out var candidate) && candidate.ValueKind == JsonValueKind.Array)
                    {
                        arr = candidate;
                        break;
                    }
                }
            }

            var byId = new SortedDictionary<string, ParsedRemoteModelMetadata>(StringComparer.Ordinal);
            if (arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in arr.EnumerateArray())
                {
                    string? id = null;
                    long? contextWindow = null;
                    bool? supportsVision = null;
                    if (entry.ValueKind == JsonValueKind.String)
                    {
                        id = entry.GetString();
                    }
                    else if (entry.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var k in new[] { "id", "name", "model", "modelId" })
                        {
                            if (entry.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                            {
                                id = v.GetString();
                                break;
                            }
                        }

                        contextWindow = TryExtractRemoteContextWindow(entry);
                        supportsVision = TryExtractRemoteSupportsVision(entry);
                    }

                    var trimmed = id?.Trim();
                    if (!string.IsNullOrEmpty(trimmed) && !byId.ContainsKey(trimmed))
                    {
                        byId[trimmed] = new ParsedRemoteModelMetadata(trimmed, contextWindow, supportsVision);
                    }
                }
            }

            if (byId.Count == 0)
                throw ProviderError("provider.failed", "provider-models.empty: no model ids in the response");

            return [.. byId.Values];
        }
    }

    private static long? TryExtractRemoteContextWindow(JsonElement entry)
    {
        string[] directKeys =
        [
            "context_length",
            "context_window",
            "contextWindow",
            "max_model_len",
            "input_token_limit",
            "max_context_length",
        ];
        foreach (var k in directKeys)
        {
            if (entry.TryGetProperty(k, out var v) && TryReadPositiveLong(v) is { } cw)
                return cw;
        }

        if (entry.TryGetProperty("top_provider", out var tp) && tp.ValueKind == JsonValueKind.Object
            && tp.TryGetProperty("context_length", out var tpc) && TryReadPositiveLong(tpc) is { } tpCw)
        {
            return tpCw;
        }

        return null;
    }

    private static bool? TryExtractRemoteSupportsVision(JsonElement entry)
    {
        foreach (var k in new[] { "supports_vision", "supportsVision", "vision" })
        {
            if (entry.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return v.GetBoolean();
        }

        if (entry.TryGetProperty("architecture", out var arch) && arch.ValueKind == JsonValueKind.Object
            && arch.TryGetProperty("input_modalities", out var mods) && mods.ValueKind == JsonValueKind.Array)
        {
            bool sawAny = false;
            foreach (var m in mods.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.String) continue;
                sawAny = true;
                if (string.Equals(m.GetString(), "image", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            if (sawAny) return false;        }

        return null;
    }

    private const long MaxPlausibleContextWindow = 1_000_000_000L;

    private static long? TryReadPositiveLong(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Number) return null;
        if (el.TryGetInt64(out var l) && l is > 0 and <= MaxPlausibleContextWindow) return l;
        if (el.TryGetDouble(out var d)
            && !double.IsNaN(d)
            && !double.IsInfinity(d)
            && d >= 1.0
            && d <= MaxPlausibleContextWindow)
        {
            return (long)Math.Round(d);
        }
        return null;
    }

    // ── Model Display Humanization (Never leak provider-<uuid>) ─────────────────────────────────

    public static bool IsOpaqueProviderId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (!id.StartsWith("provider-", StringComparison.Ordinal)) return false;
        var rest = id["provider-".Length..];
        int hexCount = 0;
        foreach (char c in rest)
        {
            if (char.IsAsciiHexDigit(c)) hexCount++;
            else if (c != '-') return false;
        }
        return hexCount >= 16;
    }

    public static string FormatDisplayModel(string? providerId, string? providerName, string modelId)
    {
        var label = !string.IsNullOrWhiteSpace(providerName) && !IsOpaqueProviderId(providerName.Trim())
            ? providerName.Trim()
            : (!string.IsNullOrWhiteSpace(providerId) && !IsOpaqueProviderId(providerId.Trim())
                ? providerId.Trim()
                : null);

        return label is not null ? $"{label} · {modelId}" : modelId;
    }

    public static string NormalizeApiType(string? raw)
    {
        var lower = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        return lower switch
        {
            "anthropic" or "anthropic-messages" => "anthropic-messages",
            "openai-responses" or "responses" => "openai-responses",
            _ => "openai-chat-completions",
        };
    }

    // ── Internals ───────────────────────────────────────────────────────────────────────────────

    private ProviderSummaryRecord BuildSummary(
        string pid,
        JsonObject rule,
        Dictionary<(string, string), JsonObject> modelRules,
        Dictionary<string, Dictionary<string, string>> sidecarLabels)
    {
        var name = rule["providerName"]?.GetValue<string>() ?? pid;
        var enabled = rule["enabled"]?.GetValue<bool>() ?? true;
        var cfg = rule["config"] as JsonObject;
        var baseUrl = cfg?["api"]?["baseUrl"]?.GetValue<string>() ?? string.Empty;
        var apiType = cfg?["api"]?["type"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(apiType)) apiType = "openai-chat-completions";

        var plainKey = cfg?["access"]?["apiKey"]?.GetValue<string>();
        bool hasKey = !string.IsNullOrWhiteSpace(plainKey);
        if (!hasKey)
        {
            try { hasKey = !string.IsNullOrWhiteSpace(_credStore.Get($"provider:{pid}:apiKey")); }
            catch { }
        }

        var modelIds = new List<string>();
        var modelSource = (cfg?["modelOrder"] as JsonArray) ?? (cfg?["personalModelIds"] as JsonArray);
        if (modelSource is not null)
        {
            foreach (var item in modelSource)
            {
                var mid = item?.GetValue<string>()?.Trim();
                if (!string.IsNullOrEmpty(mid)) modelIds.Add(mid);
            }
        }

        var models = new List<ProviderModelSummary>(modelIds.Count);
        foreach (var mid in modelIds)
        {
            bool mEnabled = true;
            long cw = 0;
            bool supportsVision = false;
            string displayName = mid;
            string[]? reasoningLevels = null;
            JsonObject? modelCfg = null;
            var hasRule = modelRules.TryGetValue((pid, mid), out var mr);
            if (hasRule && mr is not null)
            {
                mEnabled = TryGetBool(mr["enabled"])
                    ?? TryGetBool(mr["config"]?["enabled"])
                    ?? true;
                cw = TryGetLong(mr["config"]?["properties"]?["contextWindow"]) ?? 0;
                supportsVision = TryGetBool(mr["config"]?["properties"]?["inputFormat"]?["supportsImage"]) ?? false;
                displayName = TryGetString(mr["config"]?["displayName"]) ?? mid;
                reasoningLevels = ExtractReasoningLevels(mr["config"] as JsonObject);
                modelCfg = mr["config"] as JsonObject;
            }
            if (sidecarLabels.TryGetValue(pid, out var providerLabels)
                && providerLabels.TryGetValue(mid, out var customLabel)
                && !string.IsNullOrWhiteSpace(customLabel))
            {
                displayName = customLabel;
            }
            var smart = ResolveModelConfig(mid, apiType, baseUrl, name);
            if (string.Equals(displayName, mid, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(smart.DisplayName))
            {
                displayName = smart.DisplayName;
            }
            reasoningLevels ??= ExtractReasoningLevels(smart.MergedConfig) ?? smart.ReasoningLevels;
            var props = modelCfg?["properties"] ?? smart.MergedConfig?["properties"];
            var inputFormat = props?["inputFormat"];

            models.Add(new ProviderModelSummary(
                mid,
                displayName,
                mEnabled,
                cw,
                supportsVision,
                smart.Matched,
                reasoningLevels,
                ConfigSource: smart.ConfigSource,
                MaxOutputTokens: TryGetLong(modelCfg?["optionSpecs"]?["maxOutputTokens"]?["max"])
                    ?? smart.MaxOutputTokens,
                SupportsPdf: TryGetBool(inputFormat?["supportsPdf"]) ?? smart.SupportsPdf,
                SupportsAudio: TryGetBool(inputFormat?["supportsAudio"]) ?? smart.SupportsAudio,
                SupportsVideo: TryGetBool(inputFormat?["supportsVideo"]) ?? smart.SupportsVideo,
                SupportsToolCall: TryGetBool(props?["supportsToolCall"]) ?? smart.SupportsToolCall,
                SupportsJsonSchemaOutput: TryGetBool(props?["supportsJsonSchemaOutput"]) ?? smart.SupportsJsonSchemaOutput,
                SupportsNativeWebSearch: TryGetBool(props?["supportsNativeWebSearch"]) ?? smart.SupportsNativeWebSearch,
                SupportsMidConversationSystem: TryGetBool(props?["supportsMidConversationSystem"]) ?? smart.SupportsMidConversationSystem));
        }

        return new ProviderSummaryRecord(pid, name, enabled, baseUrl, apiType, hasKey, models);
    }

    internal static string[]? ExtractReasoningLevels(JsonObject? cfg)
    {
        if (cfg?["optionSpecs"]?["reasoningLevel"]?["values"] is not JsonArray arr || arr.Count == 0)
            return null;

        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            var s = TryGetString(item)?.Trim();
            if (!string.IsNullOrEmpty(s))
                list.Add(s);
        }
        return list.Count > 0 ? list.ToArray() : null;
    }

    private static bool? TryGetBool(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static long? TryGetLong(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l) && l >= 0) return l;
        if (v.TryGetValue<double>(out var d) && !double.IsNaN(d) && !double.IsInfinity(d)
            && d >= 0 && d <= MaxPlausibleContextWindow)
            return (long)Math.Round(d);
        return null;
    }

    private static string? TryGetString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private JsonObject LoadCheckedOrEmpty()
    {
        var path = _paths.ProviderConfigPath;
        if (!File.Exists(path))
            return CreateEmptyConfig();

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            var node = JsonNode.Parse(text);
            if (node is not JsonObject obj)
                throw HostRpcException.StorageError("provider.parse: expected a JSON object");
            return obj;
        }
        catch (HostRpcException) { throw; }
        catch (Exception ex)
        {
            throw HostRpcException.StorageError($"provider.parse: {ex.Message}");
        }
    }

    private void WriteAtomicPrivate(JsonObject root)
    {
        var path = _paths.ProviderConfigPath;
        var parent = Path.GetDirectoryName(path) ?? ".";
        Directory.CreateDirectory(parent);

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var tmp = Path.Combine(parent, $".provider_config.json.{Environment.ProcessId}-{DateTimeOffset.UtcNow.Ticks}.tmp");
        try
        {
            File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch { }
            throw HostRpcException.StorageError($"provider.write: {ex.Message}");
        }
    }

    private static JsonObject CreateEmptyConfig() => new()
    {
        ["schemaVersion"] = 1,
        ["config"] = new JsonObject
        {
            ["providerOrder"] = new JsonArray(),
            ["providerConfigRules"] = new JsonObject { ["providerRules"] = new JsonArray() },
            ["modelConfigRules"] = new JsonObject
            {
                ["providerModelRules"] = new JsonArray(),
                ["manualProviderModelRules"] = new JsonArray(),
            },
        },
    };

    /// <summary>
    /// Auto-heals any existing <c>provider_config.json</c> that contains keys forbidden by
    /// official <c>@zcode/shared/model-config</c> <c>modelConfigDataSchema.strict()</c> (such as
    /// legacy <c>displayName</c> written by earlier builds) or omits <c>manualProviderModelRules</c>,
    /// migrating custom model labels into <see cref="ZCodePaths.ModelLabelsPath"/> before the agent reads it.
    /// </summary>
    public void EnsureSchemaCompliantOnDisk()
    {
        if (!File.Exists(_paths.ProviderConfigPath)) return;
        lock (_writeGate)
        {
            try
            {
                var root = LoadCheckedOrEmpty();
                var labels = LoadModelLabels();
                if (SanitizeProviderConfigForOfficialSchema(root, labels))
                {
                    WriteAtomicPrivate(root);
                    if (labels.Count > 0) SaveModelLabels(labels);
                    Interlocked.Increment(ref _revision);
                }
            }
            catch
            {
                // Never break startup if the file is temporarily locked or unreadable.
            }
        }
    }

    private static bool SanitizeProviderConfigForOfficialSchema(
        JsonObject root,
        Dictionary<string, Dictionary<string, string>> labels)
    {
        bool mutated = false;
        if (root["config"] is not JsonObject config) return false;
        if (config["modelConfigRules"] is not JsonObject mcr) return false;

        if (mcr["manualProviderModelRules"] is not JsonArray)
        {
            mcr["manualProviderModelRules"] = new JsonArray();
            mutated = true;
        }

        if (mcr["providerModelRules"] is JsonArray pmr)
        {
            foreach (var item in pmr)
            {
                if (item is not JsonObject rule) continue;
                var pid = TryGetString(rule["providerId"]);
                var mid = TryGetString(rule["modelId"]);
                if (rule["config"] is not JsonObject cfg) continue;

                // Migrate legacy displayName into the Z-Avalonia sidecar before stripping.
                var legacyDisplayName = TryGetString(cfg["displayName"]);
                if (!string.IsNullOrWhiteSpace(legacyDisplayName)
                    && !string.IsNullOrWhiteSpace(pid)
                    && !string.IsNullOrWhiteSpace(mid)
                    && !string.Equals(legacyDisplayName, mid, StringComparison.Ordinal))
                {
                    if (!labels.TryGetValue(pid, out var map))
                    {
                        map = new Dictionary<string, string>(StringComparer.Ordinal);
                        labels[pid] = map;
                    }
                    map.TryAdd(mid, legacyDisplayName);
                }

                // Official modelConfigDataSchema.strict() ONLY permits: enabled, properties, optionSpecs.
                List<string>? extraKeys = null;
                foreach (var kv in cfg)
                {
                    if (kv.Key is not ("enabled" or "properties" or "optionSpecs"))
                    {
                        extraKeys ??= [];
                        extraKeys.Add(kv.Key);
                    }
                }
                if (extraKeys is not null)
                {
                    foreach (var key in extraKeys) cfg.Remove(key);
                    mutated = true;
                }
            }
        }

        return mutated;
    }

    private Dictionary<string, Dictionary<string, string>> LoadModelLabels()
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(_paths.ModelLabelsPath)) return result;
            var node = JsonNode.Parse(File.ReadAllText(_paths.ModelLabelsPath)) as JsonObject;
            if (node is null) return result;
            foreach (var kv in node)
            {
                if (kv.Value is not JsonObject provObj) continue;
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var mkv in provObj)
                {
                    var label = TryGetString(mkv.Value);
                    if (!string.IsNullOrWhiteSpace(label))
                        map[mkv.Key] = label;
                }
                if (map.Count > 0) result[kv.Key] = map;
            }
        }
        catch
        {
            // Non-critical UI sidecar; ignore malformed/locked file.
        }
        return result;
    }

    private void SaveModelLabels(Dictionary<string, Dictionary<string, string>> labels)
    {
        try
        {
            var path = _paths.ModelLabelsPath;
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            var root = new JsonObject();
            foreach (var (pid, map) in labels)
            {
                if (map.Count == 0) continue;
                var provObj = new JsonObject();
                foreach (var (mid, label) in map)
                {
                    if (!string.IsNullOrWhiteSpace(label))
                        provObj[mid] = label;
                }
                if (provObj.Count > 0) root[pid] = provObj;
            }

            var tmp = Path.Combine(parent ?? ".", $".avalonia-model-labels.{Environment.ProcessId}-{DateTimeOffset.UtcNow.Ticks}.tmp");
            File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Non-critical UI sidecar; never fail provider persistence.
        }
    }

    private static JsonObject BuildPersonalModelConfig(
        ModelSaveInput model,
        long contextWindow,
        ResolvedModelSmartConfig smart,
        JsonObject? existingConfig = null)
    {
        JsonObject config;
        if (existingConfig is not null)
        {
            config = existingConfig.DeepClone().AsObject();
        }
        else if (smart.Matched && smart.MergedConfig is not null)
        {
            // Seed every capability the built-in catalog knows so the editor shows real values
            // instead of unchecked defaults; later patches below stay partial.
            config = smart.MergedConfig.DeepClone().AsObject();
            var seededProps = EnsureObject(config, "properties");
            var seededInput = EnsureObject(seededProps, "inputFormat");
            seededInput["supportsImage"] = model.SupportsVision ?? smart.SupportsVision;
            seededInput["supportsPdf"] ??= smart.SupportsPdf;
            seededInput["supportsAudio"] ??= smart.SupportsAudio;
            seededInput["supportsVideo"] ??= smart.SupportsVideo;
            seededProps["supportsToolCall"] ??= smart.SupportsToolCall;
            seededProps["supportsJsonSchemaOutput"] ??= smart.SupportsJsonSchemaOutput;
            seededProps["supportsNativeWebSearch"] ??= smart.SupportsNativeWebSearch;
            seededProps["supportsMidConversationSystem"] ??= smart.SupportsMidConversationSystem;
        }
        else
        {
            config = new JsonObject
            {
                ["properties"] = new JsonObject
                {
                    ["requiresMfjsToolSchema"] = false,
                    ["inputFormat"] = new JsonObject
                    {
                        ["supportsText"] = true,
                        ["supportsVideo"] = false,
                        ["supportsAudio"] = false,
                        ["supportsPdf"] = false,
                    },
                    ["outputFormat"] = new JsonObject { ["supportsText"] = true },
                    ["supportsToolCall"] = true,
                    ["supportsJsonSchemaOutput"] = false,
                    ["supportsNativeWebSearch"] = false,
                    ["supportsMidConversationSystem"] = true,
                },
                ["optionSpecs"] = new JsonObject
                {
                    ["reasoningLevel"] = new JsonObject
                    {
                        ["values"] = new JsonArray("low", "high", "max"),
                        ["map"] = "{\"reasoning_effort\": reasoningLevel}",
                    },
                    ["maxOutputTokens"] = new JsonObject { ["max"] = 8192 },
                },
            };
        }

        // Official @zcode/shared/model-config `modelConfigDataSchema` is `.strict()` and only
        // allows `enabled`, `properties`, and `optionSpecs`. Strip any stray/legacy keys (such
        // as `displayName`, which belongs in avalonia-model-labels.json) so zcode-agent never
        // rejects provider_config.json during decodeProviderConfigFile().
        List<string>? disallowedKeys = null;
        foreach (var kv in config)
        {
            if (kv.Key is not ("enabled" or "properties" or "optionSpecs"))
            {
                disallowedKeys ??= [];
                disallowedKeys.Add(kv.Key);
            }
        }
        if (disallowedKeys is not null)
        {
            foreach (var key in disallowedKeys) config.Remove(key);
        }

        config["enabled"] = model.Enabled;
        var props = EnsureObject(config, "properties");
        props["contextWindow"] = contextWindow;
        var inputFormat = EnsureObject(props, "inputFormat");

        // Partial patch: only an explicitly supplied field overwrites the saved rule.
        if (model.SupportsVision.HasValue) inputFormat["supportsImage"] = model.SupportsVision.Value;
        if (model.SupportsPdf.HasValue) inputFormat["supportsPdf"] = model.SupportsPdf.Value;
        if (model.SupportsAudio.HasValue) inputFormat["supportsAudio"] = model.SupportsAudio.Value;
        if (model.SupportsVideo.HasValue) inputFormat["supportsVideo"] = model.SupportsVideo.Value;
        if (model.SupportsToolCall.HasValue) props["supportsToolCall"] = model.SupportsToolCall.Value;
        if (model.SupportsJsonSchemaOutput.HasValue) props["supportsJsonSchemaOutput"] = model.SupportsJsonSchemaOutput.Value;
        if (model.SupportsNativeWebSearch.HasValue) props["supportsNativeWebSearch"] = model.SupportsNativeWebSearch.Value;
        if (model.SupportsMidConversationSystem.HasValue) props["supportsMidConversationSystem"] = model.SupportsMidConversationSystem.Value;

        // Never rewrite optionSpecs when nothing was supplied: the reasoningLevel.map expression and
        // any other provider-specific option spec belong to the user/built-in catalog.
        var optionSpecsTouched = model.MaxOutputTokens is > 0 || model.ReasoningLevels is { Length: > 0 };
        if (optionSpecsTouched)
        {
            var optionSpecs = EnsureObject(config, "optionSpecs");
            if (model.MaxOutputTokens is > 0)
            {
                EnsureObject(optionSpecs, "maxOutputTokens")["max"] = model.MaxOutputTokens.Value;
            }

            if (model.ReasoningLevels is { Length: > 0 } levels)
            {
                var reasoning = EnsureObject(optionSpecs, "reasoningLevel");
                var values = new JsonArray();
                foreach (var level in levels) values.Add((JsonNode)JsonValue.Create(level)!);
                reasoning["values"] = values;
            }
        }

        return config;
    }

    internal static string[]? ParseReasoningLevels(JsonElement model)
    {
        if (!model.TryGetProperty("reasoningLevels", out var el)) return null;
        var levels = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        switch (el.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    AddLevel(item.GetString(), levels, seen);
                }
                break;
            case JsonValueKind.String:
                foreach (var part in el.GetString()!.Split([',', ';', ' ', '\t', '\n', '\r'],
                             StringSplitOptions.RemoveEmptyEntries))
                {
                    AddLevel(part, levels, seen);
                }
                break;
        }
        return levels.Count > 0 ? levels.ToArray() : null;

        static void AddLevel(string? raw, List<string> target, HashSet<string> seen)
        {
            var token = raw?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(token) && seen.Add(token)) target.Add(token);
        }
    }

    private sealed record ModelSaveInput(
        string ModelId,
        bool Enabled,
        long? ContextWindow,
        bool? SupportsVision,
        string? DisplayName,
        long? MaxOutputTokens,
        string[]? ReasoningLevels,
        bool? SupportsPdf,
        bool? SupportsAudio,
        bool? SupportsVideo,
        bool? SupportsToolCall,
        bool? SupportsJsonSchemaOutput,
        bool? SupportsNativeWebSearch,
        bool? SupportsMidConversationSystem);

    private static JsonObject EnsureConfigObject(JsonObject root) => EnsureObject(root, "config");

    private static JsonObject EnsureObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing) return existing;
        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static JsonArray EnsureArray(JsonObject parent, string key)
    {
        if (parent[key] is JsonArray existing) return existing;
        var created = new JsonArray();
        parent[key] = created;
        return created;
    }

    private static void RemoveProviderModelRules(JsonArray arr, string providerId)
    {
        for (int i = arr.Count - 1; i >= 0; i--)
        {
            if (arr[i] is JsonObject m && m["providerId"]?.GetValue<string>() == providerId)
                arr.RemoveAt(i);
        }
    }

    private static HostRpcException ProviderError(string code, string message) =>
        new(HostErrorCodes.ProviderError, message, code, retryable: false);
}
