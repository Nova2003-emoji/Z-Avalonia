using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 3 trust review RPC handlers: <c>workspace.hooksTrustGrant</c>,
/// <c>workspace.mcpTrust</c>, and <c>plugins.workspaceTrust</c>.
/// Mirrors <c>zcode-hostd/src/methods/trust.rs</c> and <c>plugins.rs::workspace_trust</c>.
/// </summary>
public sealed class TrustHandlers
{
    private readonly AgentSupervisor _supervisor;
    private readonly V4ProtocolTranslator _translator;
    private readonly WorkspaceResolver _workspace;

    public TrustHandlers(
        AgentSupervisor supervisor,
        V4ProtocolTranslator translator,
        WorkspaceResolver workspace)
    {
        _supervisor = supervisor;
        _translator = translator;
        _workspace = workspace;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.WorkspaceHooksTrustGrant, HandleHooksTrustGrant);
        dispatcher.Register(DomainProtocol.Methods.WorkspaceMcpTrust, HandleMcpTrust);
        dispatcher.Register(DomainProtocol.Methods.PluginsWorkspaceTrust, HandlePluginsWorkspaceTrust);
    }

    private async ValueTask<byte[]> HandleHooksTrustGrant(JsonElement? p, CancellationToken ct)
    {
        var hookDeclDigest = HostDatabase.GetTrimmedString(p, "hookDeclarationDigest");
        var action = HostDatabase.GetTrimmedString(p, "action")
            ?? (hookDeclDigest is not null ? "grant" : "list");

        switch (action)
        {
            case "list":
            {
                var sessionId = HostDatabase.GetTrimmedString(p, "sessionId");
                var proj = !string.IsNullOrWhiteSpace(sessionId)
                    ? _translator.GetProjection(sessionId)
                    : _translator.GetLatestHookProjection();

                var result = new JsonObject
                {
                    ["admission"] = proj?.HookAdmission?.DeepClone(),
                    ["review"] = proj?.HookReview?.DeepClone(),
                    ["mcpAdmission"] = proj?.McpAdmission?.DeepClone(),
                };
                return ModelHandlers.SerializeNode(result);
            }

            case "approve":
            {
                var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
                    ?? throw HostRpcException.InvalidParams("sessionId is required for approve");
                var reviewItemIds = ReadStringArray(p, "reviewItemIds");
                if (reviewItemIds.Count == 0)
                    throw HostRpcException.InvalidParams("reviewItemIds must be a non-empty array");

                var ws = _workspace.ResolveForSession(sessionId, p);
                var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
                var projReview = _translator.GetProjection(sessionId).HookReview as JsonObject;

                var itemArr = new JsonArray();
                foreach (var id in reviewItemIds)
                    itemArr.Add((JsonNode)JsonValue.Create(id)!);

                var payload = new JsonObject
                {
                    ["decision"] = new JsonObject
                    {
                        ["action"] = "trust_selected",
                        ["reviewItemIds"] = itemArr,
                    },
                };

                CopyStringOrFallback(p, projReview, payload, "reviewFlowId");
                CopyStringOrFallback(p, projReview, payload, "interactionId");
                CopyStringOrFallback(p, projReview, payload, "bundleDigest");
                CopyStringOrFallback(p, projReview, payload, "workspaceIdentity");
                CopyStringOrFallback(p, projReview, payload, "taskId");
                CopyStringOrFallback(p, projReview, payload, "runId");
                var gen = HostDatabase.GetInt64(p, "generation");
                if (gen.HasValue)
                    payload["generation"] = gen.Value;
                else if (projReview?["generation"] is { } gNode)
                    payload["generation"] = gNode.DeepClone();

                var env = CasCommandRunner.BuildEnvelope(agent, sessionId, "respondWorkspaceHookReview", payload, ws);
                var ack = await CasCommandRunner.SendWithRetryAsync(agent, env, ct).ConfigureAwait(false);
                var accepted = string.Equals(ack?["status"]?.GetValue<string>(), "accepted", StringComparison.Ordinal);

                var result = new JsonObject
                {
                    ["path"] = "review-command",
                    ["accepted"] = accepted,
                    ["reasonCode"] = ack?["reasonCode"]?.DeepClone(),
                    ["ack"] = ack?.DeepClone(),
                };
                return ModelHandlers.SerializeNode(result);
            }

            case "grant":
            {
                var bundleDigest = RequireDigest(HostDatabase.GetTrimmedString(p, "bundleDigest"), "bundleDigest");
                var declDigest = RequireDigest(hookDeclDigest, "hookDeclarationDigest");
                var ws = _workspace.Resolve(p);
                var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

                var res = await agent.RequestAsync("workspace/hooks/trustGrant", new JsonObject
                {
                    ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
                    ["bundleDigest"] = bundleDigest,
                    ["hookDeclarationDigest"] = declDigest,
                }, ct: ct).ConfigureAwait(false);

                var result = new JsonObject
                {
                    ["path"] = "digest-grant",
                    ["accepted"] = res?["accepted"]?.GetValue<bool>() ?? false,
                    ["reasonCode"] = res?["reasonCode"]?.DeepClone(),
                };
                return ModelHandlers.SerializeNode(result);
            }

            default:
                throw HostRpcException.InvalidParams($"unknown workspace.hooksTrustGrant action: {action}");
        }
    }

    private async ValueTask<byte[]> HandleMcpTrust(JsonElement? p, CancellationToken ct)
    {
        var serverName = HostDatabase.GetTrimmedString(p, "serverName");
        var action = HostDatabase.GetTrimmedString(p, "action")
            ?? (serverName is not null ? "set" : "list");
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        if (action == "list")
        {
            var res = await agent.RequestAsync("mcp/list", new JsonObject
            {
                ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
                ["mode"] = "status",
                ["mcpServers"] = new JsonArray(),
            }, ct: ct).ConfigureAwait(false);

            var servers = res?["servers"] as JsonArray ?? new JsonArray();
            var result = new JsonObject
            {
                ["servers"] = servers.DeepClone(),
                ["warnings"] = new JsonArray(),
            };
            return ModelHandlers.SerializeNode(result);
        }

        if (action is "set" or "trust" or "revoke")
        {
            var name = serverName ?? throw HostRpcException.InvalidParams("serverName is required");
            var digest = RequireDigest(HostDatabase.GetTrimmedString(p, "declarationDigest"), "declarationDigest");
            var trusted = HostDatabase.GetBool(p, "trusted")
                ?? (action == "trust" ? true : action == "revoke" ? false
                    : throw HostRpcException.InvalidParams("trusted (bool) is required"));

            var res = await agent.RequestAsync("workspace/mcp/trust", new JsonObject
            {
                ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
                ["serverName"] = name,
                ["declarationDigest"] = digest,
                ["trusted"] = trusted,
            }, ct: ct).ConfigureAwait(false);

            var result = new JsonObject
            {
                ["accepted"] = res?["accepted"]?.GetValue<bool>() ?? false,
                ["reasonCode"] = res?["reasonCode"]?.DeepClone(),
            };
            return ModelHandlers.SerializeNode(result);
        }

        throw HostRpcException.InvalidParams($"unknown workspace.mcpTrust action: {action}");
    }

    private async ValueTask<byte[]> HandlePluginsWorkspaceTrust(JsonElement? p, CancellationToken ct)
    {
        var pluginRoot = HostDatabase.GetTrimmedString(p, "pluginRoot")
            ?? throw HostRpcException.InvalidParams("pluginRoot is required");
        var digest = RequireDigest(HostDatabase.GetTrimmedString(p, "declarationDigest"), "declarationDigest");
        var trusted = HostDatabase.GetBool(p, "trusted")
            ?? throw HostRpcException.InvalidParams("trusted (bool) is required");
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var res = await agent.RequestAsync("plugins/workspaceTrust", new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["pluginRoot"] = pluginRoot,
            ["declarationDigest"] = digest,
            ["trusted"] = trusted,
        }, ct: ct).ConfigureAwait(false);

        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    public static string RequireDigest(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length != 64)
            throw HostRpcException.InvalidParams($"{fieldName} must be a 64-char sha256 hex string");

        foreach (char c in value)
        {
            if (!Uri.IsHexDigit(c))
                throw HostRpcException.InvalidParams($"{fieldName} must be a 64-char sha256 hex string");
        }

        return value.ToLowerInvariant();
    }

    private static List<string> ReadStringArray(JsonElement? p, string key)
    {
        var list = new List<string>();
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prop.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s)) list.Add(s);
                }
            }
        }
        return list;
    }

    private static void CopyStringOrFallback(JsonElement? p, JsonObject? fallback, JsonObject target, string key)
    {
        var val = HostDatabase.GetTrimmedString(p, key) ?? V4ProtocolTranslator.FindString(fallback, key);
        if (val is not null)
            target[key] = val;
    }
}
