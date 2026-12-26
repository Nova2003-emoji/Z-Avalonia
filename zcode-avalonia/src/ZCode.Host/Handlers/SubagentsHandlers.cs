using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 4 <c>subagents.*</c> RPC handlers:
/// <c>subagents.list</c>, <c>subagents.save</c>, <c>subagents.delete</c>,
/// <c>subagents.setEnabled</c>, <c>subagents.setBuiltInModelOverride</c>.
/// Mirrors <c>zcode-hostd/src/methods/subagents.rs</c>.
/// </summary>
public sealed class SubagentsHandlers
{
    private readonly SubagentsStore _store;
    private readonly WorkspaceResolver _workspace;

    public SubagentsHandlers(SubagentsStore store, WorkspaceResolver workspace)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.SubagentsList, HandleList);
        dispatcher.Register(DomainProtocol.Methods.SubagentsSave, HandleSave);
        dispatcher.Register(DomainProtocol.Methods.SubagentsDelete, HandleDelete);
        dispatcher.Register(DomainProtocol.Methods.SubagentsSetEnabled, HandleSetEnabled);
        dispatcher.Register(DomainProtocol.Methods.SubagentsSetBuiltInModelOverride, HandleSetBuiltInModelOverride);
    }

    private ValueTask<byte[]> HandleList(JsonElement? p, CancellationToken ct)
    {
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;
        var mode = HostDatabase.GetTrimmedString(p, "mode");
        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.ListAgents(ws, mode)));
    }

    private ValueTask<byte[]> HandleSave(JsonElement? p, CancellationToken ct)
    {
        if (!p.HasValue || p.Value.ValueKind != JsonValueKind.Object ||
            !p.Value.TryGetProperty("config", out var cfgProp) || cfgProp.ValueKind != JsonValueKind.Object)
            throw HostRpcException.InvalidParams("config (JSON object) is required");

        var config = JsonNode.Parse(cfgProp.GetRawText()) as JsonObject
            ?? throw HostRpcException.InvalidParams("config (JSON object) is required");
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;
        var scope = HostDatabase.GetTrimmedString(p, "scope");
        var oldFilePath = HostDatabase.GetTrimmedString(p, "oldFilePath")
            ?? HostDatabase.GetTrimmedString(p, "filePath");
        var agentId = HostDatabase.GetTrimmedString(p, "agentId");

        return ValueTask.FromResult(ModelHandlers.SerializeNode(
            _store.SaveAgent(ws, config, scope, oldFilePath, agentId)));
    }

    private ValueTask<byte[]> HandleDelete(JsonElement? p, CancellationToken ct)
    {
        var filePath = HostDatabase.GetTrimmedString(p, "filePath")
            ?? throw HostRpcException.InvalidParams("filePath is required");
        var agentId = HostDatabase.GetTrimmedString(p, "agentId");
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;

        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.DeleteAgent(ws, filePath, agentId)));
    }

    private ValueTask<byte[]> HandleSetEnabled(JsonElement? p, CancellationToken ct)
    {
        var agentId = HostDatabase.GetTrimmedString(p, "agentId")
            ?? throw HostRpcException.InvalidParams("agentId is required");
        var enabled = HostDatabase.GetBool(p, "enabled")
            ?? throw HostRpcException.InvalidParams("enabled (bool) is required");
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;

        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.SetAgentEnabled(ws, agentId, enabled)));
    }

    private ValueTask<byte[]> HandleSetBuiltInModelOverride(JsonElement? p, CancellationToken ct)
    {
        var agentName = HostDatabase.GetTrimmedString(p, "agentName")
            ?? throw HostRpcException.InvalidParams("agentName is required");
        JsonObject? modelSel = null;
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("modelSelection", out var msProp) && msProp.ValueKind == JsonValueKind.Object)
        {
            modelSel = JsonNode.Parse(msProp.GetRawText()) as JsonObject;
        }
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;

        return ValueTask.FromResult(ModelHandlers.SerializeNode(
            _store.SetBuiltInModelOverride(ws, agentName, modelSel)));
    }
}
