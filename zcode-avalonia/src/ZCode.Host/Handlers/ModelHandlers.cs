using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 3 <c>model.*</c> RPC handlers (<c>model.list</c>, <c>model.view</c>,
/// <c>model.select</c>) and provides shared <see cref="SwitchSessionModelAsync"/> +
/// <see cref="DefaultModelSelection"/> used by <see cref="SessionHandlers"/>.
/// Mirrors <c>zcode-hostd/src/methods/model.rs</c>.
/// </summary>
public sealed class ModelHandlers
{
    private static readonly TimeSpan RefreshRegistryTimeout = TimeSpan.FromSeconds(10);
    private readonly ConditionalWeakTable<IAgentClient, long[]> _syncedRevisions = new();
    private readonly AgentSupervisor _supervisor;
    private readonly V4ProtocolTranslator _translator;
    private readonly ProviderConfigStore _providers;
    private readonly WorkspaceResolver _workspace;

    public ModelHandlers(
        AgentSupervisor supervisor,
        V4ProtocolTranslator translator,
        ProviderConfigStore providers,
        WorkspaceResolver workspace)
    {
        _supervisor = supervisor;
        _translator = translator;
        _providers = providers;
        _workspace = workspace;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.ModelList, HandleList);
        dispatcher.Register(DomainProtocol.Methods.ModelView, HandleView);
        dispatcher.Register(DomainProtocol.Methods.ModelSelect, HandleSelect);
    }

    private async ValueTask<byte[]> HandleList(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId");
        var ws = sessionId is not null ? _workspace.ResolveForSession(sessionId, p) : _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var modelSettings = agent.ModelSettings;

        var view = BuildModelView(modelSettings, requested: null, includeDisabled: false);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var sessionSel = _translator.GetSessionModel(sessionId);
            if (sessionSel is not null)
            {
                view["effectiveSelection"] = sessionSel.DeepClone();
                view.Remove("selectionIssue");
            }
        }

        var providerSettings = BuildModelView(modelSettings, requested: null, includeDisabled: true);
        var flatModels = BuildFlatModels(view);
        var defaultModelId = FormatDefaultModelId(view);

        var result = new JsonObject
        {
            ["view"] = view,
            ["providerSettings"] = providerSettings,
            ["revision"] = _providers.Revision,
            ["models"] = flatModels,
            ["defaultModelId"] = defaultModelId is null ? null : JsonValue.Create(defaultModelId),
        };

        return SerializeNode(result);
    }

    private async ValueTask<byte[]> HandleView(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId");
        var ws = sessionId is not null ? _workspace.ResolveForSession(sessionId, p) : _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        JsonObject? requested = null;
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object)
        {
            if (p.Value.TryGetProperty("selection", out var sel) && sel.ValueKind == JsonValueKind.Object)
                requested = JsonNode.Parse(sel.GetRawText()) as JsonObject;
            else if (p.Value.TryGetProperty("requested", out var req) && req.ValueKind == JsonValueKind.Object)
                requested = JsonNode.Parse(req.GetRawText()) as JsonObject;
        }

        var view = BuildModelView(agent.ModelSettings, requested, includeDisabled: false);
        return SerializeNode(view);
    }

    private async ValueTask<byte[]> HandleSelect(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var providerId = HostDatabase.GetTrimmedString(p, "providerId")
            ?? HostDatabase.GetTrimmedString(p, "provider")
            ?? throw HostRpcException.InvalidParams("providerId is required");
        var modelId = HostDatabase.GetTrimmedString(p, "modelId")
            ?? HostDatabase.GetTrimmedString(p, "model")
            ?? throw HostRpcException.InvalidParams("modelId is required");
        var thought = HostDatabase.GetTrimmedString(p, "thoughtLevel")
            ?? HostDatabase.GetTrimmedString(p, "thought");
        long baseRevision = HostDatabase.GetInt64(p, "baseRevision") ?? 0;
        var ws = _workspace.ResolveForSession(sessionId, p);

        var result = await SwitchSessionModelAsync(sessionId, providerId, modelId, thought, baseRevision, ws, ct)
            .ConfigureAwait(false);
        return SerializeNode(result);
    }

    /// <summary>
    /// Ensures <paramref name="agent"/> has refreshed its in-memory provider registry whenever
    /// <see cref="ProviderConfigStore.Revision"/> advanced since the last sync (or when forced).
    /// Zero-cost no-op on steady state.
    /// </summary>
    public async Task EnsureAgentRegistryFreshAsync(
        IAgentClient agent,
        string reason,
        CancellationToken ct,
        bool force = false)
    {
        var currentRev = _providers.Revision;
        var box = _syncedRevisions.GetValue(agent, static _ => [0L]);
        if (!force && Volatile.Read(ref box[0]) >= currentRev)
            return;

        try
        {
            await agent.RequestAsync(
                "provider/refreshRegistry",
                new JsonObject { ["reason"] = reason },
                RefreshRegistryTimeout,
                ct).ConfigureAwait(false);
            Volatile.Write(ref box[0], currentRev);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Best-effort: older/stub agents may not implement provider/refreshRegistry.
        }
    }

    public async Task<JsonObject> SwitchSessionModelAsync(
        string sessionId,
        string providerId,
        string modelId,
        string? thoughtLevel,
        long baseRevision,
        string workspacePath,
        CancellationToken ct)
    {
        var agent = await _supervisor.EnsureAsync(workspacePath, ct).ConfigureAwait(false);
        await EnsureAgentRegistryFreshAsync(agent, "switch-model-config", ct).ConfigureAwait(false);
        var view = BuildModelView(agent.ModelSettings, requested: null, includeDisabled: false);

        var resolvedThought = string.IsNullOrWhiteSpace(thoughtLevel) ||
                              string.Equals(thoughtLevel, "default", StringComparison.OrdinalIgnoreCase)
            ? ResolveReasoningLevel(view, providerId, modelId)
            : thoughtLevel;

        var payload = new JsonObject
        {
            ["provider"] = providerId,
            ["model"] = modelId,
            ["thought"] = resolvedThought,
        };

        var envelope = CasCommandRunner.BuildEnvelope(agent, sessionId, "switchModelConfig", payload, workspacePath);
        JsonNode? ack;
        try
        {
            ack = await CasCommandRunner.SendCasAsync(agent, envelope, baseRevision, ct).ConfigureAwait(false);
        }
        catch (HostRpcException ex) when (IsProviderNotInRegistryError(ex))
        {
            await EnsureAgentRegistryFreshAsync(agent, "switch-model-config-retry", ct, force: true)
                .ConfigureAwait(false);
            var retryEnvelope = CasCommandRunner.BuildEnvelope(agent, sessionId, "switchModelConfig", (JsonObject)payload.DeepClone(), workspacePath);
            ack = await CasCommandRunner.SendCasAsync(agent, retryEnvelope, baseRevision, ct).ConfigureAwait(false);
        }

        var selection = new JsonObject
        {
            ["providerId"] = providerId,
            ["modelId"] = modelId,
            ["options"] = new JsonObject
            {
                ["reasoningLevel"] = resolvedThought,
            },
        };

        _translator.SetSessionModel(sessionId, selection);

        return new JsonObject
        {
            ["sessionId"] = sessionId,
            ["providerId"] = providerId,
            ["modelId"] = modelId,
            ["thoughtLevel"] = resolvedThought,
            ["selection"] = selection,
            ["ack"] = ack?.DeepClone(),
        };
    }

    private static bool IsProviderNotInRegistryError(HostRpcException ex) =>
        ex.Message.Contains("not in the workspace model registry", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("provider.notInRegistry", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("Provider Registry", StringComparison.OrdinalIgnoreCase);

    public JsonObject? DefaultModelSelection(IAgentClient agent)
    {
        var view = BuildModelView(agent.ModelSettings, requested: null, includeDisabled: false);
        var eff = view["effectiveSelection"] as JsonObject ?? view["preferredSelection"] as JsonObject;
        return eff is not null ? (JsonObject)eff.DeepClone() : null;
    }

    public JsonObject BuildModelView(JsonNode? agentModelSettings, JsonObject? requested, bool includeDisabled)
    {
        var (configuredProviders, defaultProviderId) = _providers.ListProviders();
        var providersArr = new JsonArray();
        var seenProviderIds = new HashSet<string>(StringComparer.Ordinal);

        // 1. Add configured personal providers from provider_config.json
        foreach (var prov in configuredProviders)
        {
            if (!includeDisabled && !prov.Enabled)
                continue;

            seenProviderIds.Add(prov.ProviderId);
            var modelsArr = new JsonArray();
            foreach (var m in prov.Models)
            {
                if (!includeDisabled && !m.Enabled)
                    continue;
                var modelObj = new JsonObject
                {
                    ["modelId"] = m.ModelId,
                    ["displayName"] = m.DisplayName,
                    ["enabled"] = m.Enabled,
                    ["selectable"] = prov.Enabled && m.Enabled,
                    ["contextWindow"] = m.ContextWindow,
                };
                if (m.ReasoningLevels is { Length: > 0 })
                {
                    var vals = new JsonArray();
                    foreach (var lv in m.ReasoningLevels)
                        vals.Add((JsonNode)JsonValue.Create(lv)!);
                    modelObj["optionSpecs"] = new JsonObject
                    {
                        ["reasoningLevel"] = new JsonObject
                        {
                            ["values"] = vals,
                        },
                    };
                }
                modelsArr.Add((JsonNode)modelObj);
            }

            providersArr.Add((JsonNode)new JsonObject
            {
                ["providerId"] = prov.ProviderId,
                ["providerName"] = prov.ProviderName,
                ["templateId"] = null,
                ["enabled"] = prov.Enabled,
                ["executable"] = prov.Enabled && modelsArr.Count > 0,
                ["issues"] = new JsonArray(),
                ["mode"] = "personal",
                ["models"] = modelsArr,
            });
        }

        // 2. Merge agent-advertised available providers (builtin / oauth)
        if (agentModelSettings?["available"] is JsonArray available)
        {
            foreach (var item in available)
            {
                if (item is not JsonObject pObj) continue;
                var pid = V4ProtocolTranslator.FindString(pObj, "providerId")
                    ?? V4ProtocolTranslator.FindString(pObj, "id");
                if (string.IsNullOrWhiteSpace(pid) || seenProviderIds.Contains(pid))
                    continue;

                bool enabled = pObj["enabled"]?.GetValue<bool>() ?? true;
                if (!includeDisabled && !enabled)
                    continue;

                seenProviderIds.Add(pid);
                var copy = (JsonObject)pObj.DeepClone();
                copy["providerId"] ??= pid;
                copy["providerName"] ??= pid;
                copy["enabled"] ??= enabled;
                copy["executable"] ??= enabled;
                copy["issues"] ??= new JsonArray();
                copy["mode"] ??= "builtin";
                providersArr.Add((JsonNode)copy);
            }
        }

        // 3. Determine preferred & effective selections
        JsonObject? preferred = requested is not null
            ? (JsonObject)requested.DeepClone()
            : (agentModelSettings?["current"] as JsonObject ?? agentModelSettings?["defaultSelection"] as JsonObject) is { } cur
                ? (JsonObject)cur.DeepClone()
                : PickFirstSelection(providersArr, defaultProviderId);

        JsonObject? effective = IsSelectionAvailable(providersArr, preferred)
            ? (JsonObject?)preferred?.DeepClone()
            : PickFirstSelection(providersArr, defaultProviderId);

        var view = new JsonObject
        {
            ["revision"] = Math.Max(1, _providers.Revision),
            ["providers"] = providersArr,
        };
        EnsureSelectionReasoningLevel(view, preferred);
        EnsureSelectionReasoningLevel(view, effective);
        view["preferredSelection"] = preferred?.DeepClone();
        view["effectiveSelection"] = effective?.DeepClone();

        if (effective is null)
            view["selectionIssue"] = "selection-missing";

        return view;
    }

    public static string ResolveReasoningLevel(JsonObject view, string providerId, string modelId)
    {
        if (view["providers"] is JsonArray providers)
        {
            foreach (var pNode in providers)
            {
                if (pNode is not JsonObject pObj) continue;
                var pid = V4ProtocolTranslator.FindString(pObj, "providerId");
                if (!string.Equals(pid, providerId, StringComparison.Ordinal))
                    continue;

                string? found = ExtractMaxReasoning(pObj, modelId)
                    ?? ExtractMaxReasoning(pObj["config"] as JsonObject, modelId)
                    ?? ExtractMaxReasoning(pObj["effectiveConfig"] as JsonObject, modelId)
                    ?? ExtractMaxReasoning(pObj["personalConfig"] as JsonObject, modelId);
                if (!string.IsNullOrWhiteSpace(found))
                    return found;
            }
        }

        return "max";
    }

    private static string? ExtractMaxReasoning(JsonObject? container, string modelId)
    {
        if (container is null) return null;
        if (container["models"] is JsonArray models)
        {
            foreach (var mNode in models)
            {
                if (mNode is not JsonObject mObj) continue;
                var mid = V4ProtocolTranslator.FindString(mObj, "modelId") ?? V4ProtocolTranslator.FindString(mObj, "id");
                if (!string.Equals(mid, modelId, StringComparison.Ordinal))
                    continue;
                if (mObj["optionSpecs"]?["reasoningLevel"]?["values"] is JsonArray vals && vals.Count > 0)
                {
                    var last = vals[^1]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(last))
                        return last;
                }
            }
        }
        return null;
    }

    private static JsonObject? PickFirstSelection(JsonArray providers, string? preferredProviderId)
    {
        JsonObject? fallback = null;
        foreach (var pNode in providers)
        {
            if (pNode is not JsonObject pObj) continue;
            bool enabled = pObj["enabled"]?.GetValue<bool>() ?? true;
            if (!enabled) continue;
            var pid = V4ProtocolTranslator.FindString(pObj, "providerId");
            if (string.IsNullOrWhiteSpace(pid)) continue;
            if (pObj["models"] is not JsonArray models) continue;

            foreach (var mNode in models)
            {
                if (mNode is not JsonObject mObj) continue;
                bool selectable = mObj["selectable"]?.GetValue<bool>() ?? (mObj["enabled"]?.GetValue<bool>() ?? true);
                if (!selectable) continue;
                var mid = V4ProtocolTranslator.FindString(mObj, "modelId") ?? V4ProtocolTranslator.FindString(mObj, "id");
                if (string.IsNullOrWhiteSpace(mid)) continue;

                var sel = new JsonObject
                {
                    ["providerId"] = pid,
                    ["modelId"] = mid,
                };
                if (string.Equals(pid, preferredProviderId, StringComparison.Ordinal))
                    return sel;
                fallback ??= sel;
            }
        }
        return fallback;
    }

    private static bool IsSelectionAvailable(JsonArray providers, JsonObject? selection)
    {
        if (selection is null) return false;
        var pid = V4ProtocolTranslator.FindString(selection, "providerId");
        var mid = V4ProtocolTranslator.FindString(selection, "modelId");
        if (string.IsNullOrWhiteSpace(pid) || string.IsNullOrWhiteSpace(mid))
            return false;

        foreach (var pNode in providers)
        {
            if (pNode is not JsonObject pObj) continue;
            if (!string.Equals(V4ProtocolTranslator.FindString(pObj, "providerId"), pid, StringComparison.Ordinal))
                continue;
            if (!(pObj["enabled"]?.GetValue<bool>() ?? true))
                return false;
            if (pObj["models"] is not JsonArray models)
                return false;

            foreach (var mNode in models)
            {
                if (mNode is not JsonObject mObj) continue;
                var candidate = V4ProtocolTranslator.FindString(mObj, "modelId") ?? V4ProtocolTranslator.FindString(mObj, "id");
                if (string.Equals(candidate, mid, StringComparison.Ordinal))
                    return mObj["selectable"]?.GetValue<bool>() ?? (mObj["enabled"]?.GetValue<bool>() ?? true);
            }
        }

        return false;
    }

    public static void EnsureSelectionReasoningLevel(JsonObject view, JsonObject? selection)
    {
        if (selection is null) return;
        var pid = V4ProtocolTranslator.FindString(selection, "providerId");
        var mid = V4ProtocolTranslator.FindString(selection, "modelId");
        if (string.IsNullOrWhiteSpace(pid) || string.IsNullOrWhiteSpace(mid)) return;

        var existing = V4ProtocolTranslator.FindString(selection["options"] as JsonObject, "reasoningLevel");
        if (!string.IsNullOrWhiteSpace(existing)) return;

        var resolved = ResolveReasoningLevel(view, pid, mid);
        var opts = selection["options"] as JsonObject ?? new JsonObject();
        opts["reasoningLevel"] = resolved;
        selection["options"] = opts;
    }

    private static string[]? ExtractReasoningLevels(JsonObject? mObj)
    {
        if (mObj?["optionSpecs"]?["reasoningLevel"]?["values"] is not JsonArray vals || vals.Count == 0)
            return null;
        var list = new List<string>(vals.Count);
        foreach (var v in vals)
        {
            if (v is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                list.Add(s.Trim());
        }
        return list.Count > 0 ? list.ToArray() : null;
    }

    private static JsonArray BuildFlatModels(JsonObject view)
    {
        var result = new JsonArray();
        var active = view["effectiveSelection"] as JsonObject ?? view["preferredSelection"] as JsonObject;
        var activePid = V4ProtocolTranslator.FindString(active, "providerId");
        var activeMid = V4ProtocolTranslator.FindString(active, "modelId");
        var activeReasoning = V4ProtocolTranslator.FindString(active?["options"] as JsonObject, "reasoningLevel");

        if (view["providers"] is JsonArray providers)
        {
            foreach (var pNode in providers)
            {
                if (pNode is not JsonObject pObj) continue;
                var pid = V4ProtocolTranslator.FindString(pObj, "providerId") ?? string.Empty;
                var pname = V4ProtocolTranslator.FindString(pObj, "providerName") ?? pid;
                bool pEnabled = pObj["enabled"]?.GetValue<bool>() ?? true;

                if (pObj["models"] is not JsonArray models) continue;
                foreach (var mNode in models)
                {
                    if (mNode is not JsonObject mObj) continue;
                    var mid = V4ProtocolTranslator.FindString(mObj, "modelId") ?? V4ProtocolTranslator.FindString(mObj, "id");
                    if (string.IsNullOrWhiteSpace(mid)) continue;
                    var display = V4ProtocolTranslator.FindString(mObj, "displayName") ?? mid;
                    bool selectable = mObj["selectable"]?.GetValue<bool>() ?? (mObj["enabled"]?.GetValue<bool>() ?? true);
                    bool selected = string.Equals(pid, activePid, StringComparison.Ordinal)
                        && string.Equals(mid, activeMid, StringComparison.Ordinal);
                    var levels = ExtractReasoningLevels(mObj);
                    var currentLevel = selected && !string.IsNullOrWhiteSpace(activeReasoning)
                        ? activeReasoning
                        : (levels is { Length: > 0 } ? levels[^1] : null);

                    var flat = new JsonObject
                    {
                        ["providerId"] = pid,
                        ["providerName"] = pname,
                        ["modelId"] = mid,
                        ["displayName"] = display,
                        ["description"] = null,
                        ["selected"] = selected,
                        ["available"] = pEnabled && selectable,
                    };
                    if (levels is { Length: > 0 })
                    {
                        var arr = new JsonArray();
                        foreach (var lv in levels) arr.Add((JsonNode)JsonValue.Create(lv)!);
                        flat["reasoningLevels"] = arr;
                    }
                    if (!string.IsNullOrWhiteSpace(currentLevel))
                    {
                        flat["reasoningLevel"] = currentLevel;
                    }
                    result.Add((JsonNode)flat);
                }
            }
        }

        return result;
    }

    private static string? FormatDefaultModelId(JsonObject view)
    {
        var active = view["effectiveSelection"] as JsonObject ?? view["preferredSelection"] as JsonObject;
        var pid = V4ProtocolTranslator.FindString(active, "providerId");
        var mid = V4ProtocolTranslator.FindString(active, "modelId");
        return !string.IsNullOrWhiteSpace(pid) && !string.IsNullOrWhiteSpace(mid)
            ? $"{pid}/{mid}"
            : null;
    }

    internal static byte[] SerializeNode(JsonNode node) =>
        System.Text.Encoding.UTF8.GetBytes(node.ToJsonString());
}
