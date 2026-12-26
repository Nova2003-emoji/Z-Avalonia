using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 4 <c>mcp.*</c> RPC handlers:
/// <c>mcp.list</c>, <c>mcp.save</c>, <c>mcp.delete</c>, <c>mcp.setEnabled</c>.
/// Mirrors <c>zcode-hostd/src/methods/mcp.rs</c>.
/// </summary>
public sealed class McpHandlers
{
    private readonly McpConfigStore _store;
    private readonly HostDatabase _db;
    private readonly WorkspaceResolver _workspace;

    public McpHandlers(McpConfigStore store, HostDatabase db, WorkspaceResolver workspace)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.McpList, HandleList);
        dispatcher.Register(DomainProtocol.Methods.McpSave, HandleSave);
        dispatcher.Register(DomainProtocol.Methods.McpDelete, HandleDelete);
        dispatcher.Register(DomainProtocol.Methods.McpSetEnabled, HandleSetEnabled);
    }

    private ValueTask<byte[]> HandleList(JsonElement? p, CancellationToken ct)
    {
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;
        var servers = _store.ListServers(ws);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["servers"] = servers }));
    }

    private ValueTask<byte[]> HandleSave(JsonElement? p, CancellationToken ct)
    {
        var name = HostDatabase.GetTrimmedString(p, "name")
            ?? throw HostRpcException.InvalidParams("name is required");
        if (!p.HasValue || p.Value.ValueKind != JsonValueKind.Object ||
            !p.Value.TryGetProperty("config", out var cfgProp))
            throw HostRpcException.InvalidParams("config is required");
        if (cfgProp.ValueKind != JsonValueKind.Object)
            throw new HostRpcException(HostErrorCodes.McpError, "config must be a JSON object", "mcp.error");

        var configObj = JsonNode.Parse(cfgProp.GetRawText()) as JsonObject
            ?? throw new HostRpcException(HostErrorCodes.McpError, "config must be a JSON object", "mcp.error");
        var source = HostDatabase.GetTrimmedString(p, "source") ?? "zcode";
        var projectPath = ValidateProjectPath(HostDatabase.GetTrimmedString(p, "projectPath"));
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;

        var servers = _store.UpsertServer(name, configObj, source, projectPath, ws);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["servers"] = servers }));
    }

    private ValueTask<byte[]> HandleDelete(JsonElement? p, CancellationToken ct)
    {
        var name = HostDatabase.GetTrimmedString(p, "name")
            ?? throw HostRpcException.InvalidParams("name is required");
        var source = HostDatabase.GetTrimmedString(p, "source") ?? "zcode";
        var projectPath = ValidateProjectPath(HostDatabase.GetTrimmedString(p, "projectPath"));
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;

        var servers = _store.DeleteServer(name, source, projectPath, ws);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["servers"] = servers }));
    }

    private ValueTask<byte[]> HandleSetEnabled(JsonElement? p, CancellationToken ct)
    {
        var name = HostDatabase.GetTrimmedString(p, "name")
            ?? throw HostRpcException.InvalidParams("name is required");
        var enabled = HostDatabase.GetBool(p, "enabled")
            ?? throw HostRpcException.InvalidParams("enabled (bool) is required");
        var source = HostDatabase.GetTrimmedString(p, "source") ?? "zcode";
        var projectPath = ValidateProjectPath(HostDatabase.GetTrimmedString(p, "projectPath"));
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;

        var servers = _store.SetServerEnabled(name, enabled, source, projectPath, ws);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["servers"] = servers }));
    }

    private string? ValidateProjectPath(string? projectPath)
    {
        if (projectPath is null) return null;
        if (!Path.IsPathRooted(projectPath))
            throw new HostRpcException(HostErrorCodes.McpError, "projectPath must be an absolute path", "mcp.error");

        if (ZCodePaths.SamePath(projectPath, _workspace.LaunchWorkspace))
            return projectPath;

        var projects = _db.ReadProjects(includeDeleted: true);
        foreach (var proj in projects)
        {
            if (proj.Roots.Any(r => ZCodePaths.SamePath(r.RootPath, projectPath)))
                return projectPath;
        }

        throw new HostRpcException(HostErrorCodes.McpError, $"projectPath is not a known project root: {projectPath}", "mcp.error");
    }
}
