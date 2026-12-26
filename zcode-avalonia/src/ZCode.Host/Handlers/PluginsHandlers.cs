using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 4 <c>plugins.*</c> RPC handlers (15 methods; <c>plugins.workspaceTrust</c>
/// is registered by <see cref="TrustHandlers"/>).
/// Mirrors <c>zcode-hostd/src/methods/plugins.rs</c>.
/// </summary>
public sealed class PluginsHandlers
{
    private static readonly TimeSpan MutationTimeout = TimeSpan.FromSeconds(300);

    private readonly AgentSupervisor _supervisor;
    private readonly WorkspaceResolver _workspace;

    public PluginsHandlers(AgentSupervisor supervisor, WorkspaceResolver workspace)
    {
        _supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.PluginsList, HandleList);
        dispatcher.Register(DomainProtocol.Methods.PluginsOverview, HandleOverview);
        dispatcher.Register(DomainProtocol.Methods.PluginsReferenceCatalog, HandleReferenceCatalog);
        dispatcher.Register(DomainProtocol.Methods.PluginsDescribe, HandleDescribe);
        dispatcher.Register(DomainProtocol.Methods.PluginsInstall, HandleInstall);
        dispatcher.Register(DomainProtocol.Methods.PluginsUninstall, HandleUninstall);
        dispatcher.Register(DomainProtocol.Methods.PluginsUpdate, HandleUpdate);
        dispatcher.Register(DomainProtocol.Methods.PluginsSetEnabled, HandleSetEnabled);
        dispatcher.Register(DomainProtocol.Methods.PluginsConfigure, HandleConfigure);
        dispatcher.Register(DomainProtocol.Methods.PluginsResetConfig, HandleResetConfig);
        dispatcher.Register(DomainProtocol.Methods.PluginsValidate, HandleValidate);
        dispatcher.Register(DomainProtocol.Methods.PluginsRestoreBuiltin, HandleRestoreBuiltin);
        dispatcher.Register(DomainProtocol.Methods.PluginsCancelOperation, HandleCancelOperation);
        dispatcher.Register(DomainProtocol.Methods.PluginsMarketplaceAdd, HandleMarketplaceAdd);
        dispatcher.Register(DomainProtocol.Methods.PluginsMarketplaceRemove, HandleMarketplaceRemove);
        dispatcher.Register(DomainProtocol.Methods.PluginsMarketplaceUpdate, HandleMarketplaceUpdate);
    }

    private ValueTask<byte[]> HandleList(JsonElement? p, CancellationToken ct) =>
        ForwardAsync(p, "plugins/list", ["configScope"], mutation: false, ct);

    private async ValueTask<byte[]> HandleOverview(JsonElement? p, CancellationToken ct)
    {
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = BuildPayload(p, ws, ["configScope", "includeExtensionSummary"]);
        var res = await agent.RequestAsync("plugins/overview", req, ct: ct).ConfigureAwait(false);

        var copy = res?.DeepClone() ?? new JsonObject();
        if (copy is JsonObject obj)
        {
            if (obj["capability"] is null)
                obj["capability"] = new JsonObject { ["supported"] = true };
            if (obj["capability"] is JsonObject cap)
                cap["uiSandboxSupported"] = false;
        }
        return ModelHandlers.SerializeNode(copy);
    }

    private ValueTask<byte[]> HandleReferenceCatalog(JsonElement? p, CancellationToken ct) =>
        ForwardAsync(p, "plugins/referenceCatalog", ["sessionId"], mutation: false, ct);

    private ValueTask<byte[]> HandleDescribe(JsonElement? p, CancellationToken ct)
    {
        RequireString(p, "pluginName");
        RequireString(p, "marketplace");
        return ForwardAsync(p, "plugins/describe", ["pluginName", "marketplace"], mutation: false, ct);
    }

    private ValueTask<byte[]> HandleInstall(JsonElement? p, CancellationToken ct)
    {
        RequireString(p, "pluginName");
        RequireString(p, "marketplace");
        return ForwardAsync(p, "plugins/install", ["pluginName", "marketplace", "scope", "dryRun", "operationId"], mutation: true, ct);
    }

    private ValueTask<byte[]> HandleUninstall(JsonElement? p, CancellationToken ct)
    {
        if (HostDatabase.GetTrimmedString(p, "pluginId") is null &&
            HostDatabase.GetTrimmedString(p, "pluginName") is null)
            throw HostRpcException.InvalidParams("plugins.uninstall requires pluginId or pluginName");
        return ForwardAsync(p, "plugins/uninstall", ["pluginId", "pluginName", "marketplace", "removeCache"], mutation: true, ct);
    }

    private ValueTask<byte[]> HandleUpdate(JsonElement? p, CancellationToken ct) =>
        ForwardAsync(p, "plugins/update", ["pluginId", "marketplace"], mutation: true, ct);

    private ValueTask<byte[]> HandleSetEnabled(JsonElement? p, CancellationToken ct)
    {
        RequireString(p, "pluginId");
        if (!HostDatabase.GetBool(p, "enabled").HasValue)
            throw HostRpcException.InvalidParams("plugins.setEnabled requires enabled");
        return ForwardAsync(p, "plugins/setEnabled", ["pluginId", "enabled", "scope", "operationId"], mutation: false, ct);
    }

    private ValueTask<byte[]> HandleConfigure(JsonElement? p, CancellationToken ct)
    {
        RequireString(p, "pluginId");
        if (!p.HasValue || p.Value.ValueKind != JsonValueKind.Object ||
            !p.Value.TryGetProperty("options", out var optProp) || optProp.ValueKind != JsonValueKind.Object)
            throw HostRpcException.InvalidParams("plugins.configure requires options (a JSON object)");
        return ForwardAsync(p, "plugins/configure", ["pluginId", "options", "clearOptionKeys", "scope", "dryRun"], mutation: false, ct);
    }

    private ValueTask<byte[]> HandleResetConfig(JsonElement? p, CancellationToken ct)
    {
        RequireString(p, "pluginId");
        return ForwardAsync(p, "plugins/resetConfig", ["pluginId", "scope"], mutation: false, ct);
    }

    private ValueTask<byte[]> HandleValidate(JsonElement? p, CancellationToken ct) =>
        ForwardAsync(p, "plugins/validate", ["pluginName", "marketplace", "source"], mutation: false, ct);

    private ValueTask<byte[]> HandleRestoreBuiltin(JsonElement? p, CancellationToken ct)
    {
        RequireString(p, "pluginId");
        return ForwardAsync(p, "plugins/restoreBuiltin", ["pluginId"], mutation: false, ct);
    }

    private async ValueTask<byte[]> HandleCancelOperation(JsonElement? p, CancellationToken ct)
    {
        var opId = RequireString(p, "operationId");
        var agent = await _supervisor.EnsureAsync(_workspace.LaunchWorkspace, ct).ConfigureAwait(false);
        var res = await agent.RequestAsync("plugins/cancelOperation", new JsonObject
        {
            ["operationId"] = opId,
        }, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private ValueTask<byte[]> HandleMarketplaceAdd(JsonElement? p, CancellationToken ct)
    {
        RequireString(p, "source");
        return ForwardAsync(p, "plugins/marketplace/add", ["source", "dryRun", "operationId"], mutation: true, ct);
    }

    private ValueTask<byte[]> HandleMarketplaceRemove(JsonElement? p, CancellationToken ct)
    {
        RequireString(p, "marketplace");
        return ForwardAsync(p, "plugins/marketplace/remove", ["marketplace"], mutation: true, ct);
    }

    private ValueTask<byte[]> HandleMarketplaceUpdate(JsonElement? p, CancellationToken ct) =>
        ForwardAsync(p, "plugins/marketplace/update", ["marketplace", "operationId"], mutation: true, ct);

    private async ValueTask<byte[]> ForwardAsync(
        JsonElement? p,
        string agentMethod,
        string[] fields,
        bool mutation,
        CancellationToken ct)
    {
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = BuildPayload(p, ws, fields);
        var res = await agent.RequestAsync(agentMethod, req, mutation ? MutationTimeout : null, ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private static JsonObject BuildPayload(JsonElement? p, string ws, string[] fields)
    {
        var req = new JsonObject { ["workspace"] = CasCommandRunner.WorkspaceShape(ws) };
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object)
        {
            foreach (var f in fields)
            {
                if (p.Value.TryGetProperty(f, out var prop))
                {
                    req[f] = JsonNode.Parse(prop.GetRawText());
                }
            }
        }
        return req;
    }

    private static string RequireString(JsonElement? p, string key) =>
        HostDatabase.GetTrimmedString(p, key)
        ?? throw HostRpcException.InvalidParams($"{key} is required");
}
