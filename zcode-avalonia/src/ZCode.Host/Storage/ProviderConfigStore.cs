using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Host;
using ZCode.Host.Security;

namespace ZCode.Host.Storage;

public sealed record ProviderModelSummary(string ModelId, string DisplayName, bool Enabled, long ContextWindow);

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
public sealed class ProviderConfigStore
{
    public const int ListModelsTimeoutSeconds = 10;

    /// <summary>Hard cap on a <c>/v1/models</c> response body (a catalog of model IDs is small; 2 MiB is generous).</summary>
    public const int MaxModelsResponseBytes = 2 * 1024 * 1024;

    private readonly ZCodePaths _paths;
    private readonly CredentialStore _credStore;
    private readonly HttpClient _http;
    private readonly Lock _writeGate = new();
    private long _revision;

    public ProviderConfigStore(ZCodePaths paths, CredentialStore credStore, HttpClient? httpClient = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _credStore = credStore ?? throw new ArgumentNullException(nameof(credStore));
        // Only the default client gets the hardened handler: an injected client (tests, callers that
        // need a specific policy) keeps full control over its own transport.
        _http = httpClient ?? new HttpClient(BoundedHttp.CreateDefaultHandler())
        {
            Timeout = TimeSpan.FromSeconds(ListModelsTimeoutSeconds),
        };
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

        var summaries = new List<ProviderSummaryRecord>(orderedIds.Count);
        foreach (var pid in orderedIds)
        {
            summaries.Add(BuildSummary(pid, rulesById[pid], modelRules));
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

        var models = new List<(string ModelId, bool Enabled, long ContextWindow)>();
        if (obj.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in modelsEl.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object)
                    throw HostRpcException.InvalidParams("models[].modelId is required");
                var mid = HostDatabase.GetTrimmedString(m, "modelId")
                    ?? throw HostRpcException.InvalidParams("models[].modelId is required");
                var mEnabled = HostDatabase.GetBool(m, "enabled") ?? true;
                var cw = HostDatabase.GetInt64(m, "contextWindow") ?? 128000;
                if (cw <= 0) cw = 128000;
                models.Add((mid, mEnabled, cw));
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

            // Replace model rules for this provider
            RemoveProviderModelRules(providerModelRules, providerId);
            RemoveProviderModelRules(manualModelRules, providerId);

            foreach (var (mid, mEnabled, cw) in models)
            {
                providerModelRules.Add((JsonNode)new JsonObject
                {
                    ["providerId"] = providerId,
                    ["modelId"] = mid,
                    ["config"] = BuildPersonalModelConfig(mEnabled, cw),
                });
            }

            WriteAtomicPrivate(root);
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

            WriteAtomicPrivate(root);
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
            Interlocked.Increment(ref _revision);
        }

        var (all, _) = ListProviders();
        return all.FirstOrDefault(p => p.ProviderId == providerId)
            ?? throw ProviderError("provider.not-found", $"provider.not-found: {providerId}");
    }

    // ── Direct /v1/models Probing (Exact port of provider_models.rs) ────────────────────────────

    public async Task<(string? ProviderId, string BaseUrl, List<string> Models)> ListRemoteModelsAsync(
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
            resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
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

            var models = ParseModelsResponse(body);
            return (providerId, baseUrl, models);
        }
    }

    public static string BuildModelsUrl(string baseUrl)
    {
        var trimmed = baseUrl?.Trim().TrimEnd('/') ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
            throw ProviderError("provider.baseUrl is empty", "provider.baseUrl is empty");

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw ProviderError("provider.baseUrl must be http(s)", "provider.baseUrl must be http(s)");
        }

        string[] suffixes = ["/chat/completions", "/completions", "/responses"];
        foreach (var sfx in suffixes)
        {
            if (trimmed.EndsWith(sfx, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^sfx.Length].TrimEnd('/');
                break;
            }
        }

        if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("/v1/", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + "/models";
        }

        return trimmed + "/v1/models";
    }

    public static List<string> ParseModelsResponse(string jsonBody)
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

            var set = new SortedSet<string>(StringComparer.Ordinal);
            if (arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in arr.EnumerateArray())
                {
                    string? id = null;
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
                    }

                    var trimmed = id?.Trim();
                    if (!string.IsNullOrEmpty(trimmed))
                        set.Add(trimmed);
                }
            }

            if (set.Count == 0)
                throw ProviderError("provider.failed", "provider-models.empty: no model ids in the response");

            return [.. set];
        }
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
        Dictionary<(string, string), JsonObject> modelRules)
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
            string displayName = mid;
            if (modelRules.TryGetValue((pid, mid), out var mr))
            {
                mEnabled = mr["enabled"]?.GetValue<bool>()
                    ?? mr["config"]?["enabled"]?.GetValue<bool>()
                    ?? true;
                cw = mr["config"]?["properties"]?["contextWindow"]?.GetValue<long>() ?? 0;
                displayName = mr["config"]?["displayName"]?.GetValue<string>() ?? mid;
            }
            models.Add(new ProviderModelSummary(mid, displayName, mEnabled, cw));
        }

        return new ProviderSummaryRecord(pid, name, enabled, baseUrl, apiType, hasKey, models);
    }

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
            ["modelConfigRules"] = new JsonObject { ["providerModelRules"] = new JsonArray() },
        },
    };

    private static JsonObject BuildPersonalModelConfig(bool enabled, long contextWindow) => new()
    {
        ["enabled"] = enabled,
        ["properties"] = new JsonObject
        {
            ["requiresMfjsToolSchema"] = false,
            ["contextWindow"] = contextWindow,
            ["inputFormat"] = new JsonObject
            {
                ["supportsText"] = true,
                ["supportsImage"] = true,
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
