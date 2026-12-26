using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 4 <c>workflows.*</c> RPC handlers:
/// <c>list</c>, <c>get</c>, <c>save</c>, <c>delete</c>, <c>move</c>, <c>updateMeta</c>,
/// <c>runs</c>, <c>forRun</c>. Mirrors <c>zcode-hostd/src/methods/workflows.rs</c>.
/// </summary>
public sealed class WorkflowsHandlers
{
    private const long MaxRunsLimit = 50;

    private readonly AgentSupervisor _supervisor;
    private readonly WorkspaceResolver _workspace;

    public WorkflowsHandlers(AgentSupervisor supervisor, WorkspaceResolver workspace)
    {
        _supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.WorkflowsList, HandleList);
        dispatcher.Register(DomainProtocol.Methods.WorkflowsGet, HandleGet);
        dispatcher.Register(DomainProtocol.Methods.WorkflowsSave, HandleSave);
        dispatcher.Register(DomainProtocol.Methods.WorkflowsDelete, HandleDelete);
        dispatcher.Register(DomainProtocol.Methods.WorkflowsMove, HandleMove);
        dispatcher.Register(DomainProtocol.Methods.WorkflowsUpdateMeta, HandleUpdateMeta);
        dispatcher.Register(DomainProtocol.Methods.WorkflowsRuns, HandleRuns);
        dispatcher.Register(DomainProtocol.Methods.WorkflowsForRun, HandleForRun);
    }

    private async ValueTask<byte[]> HandleList(JsonElement? p, CancellationToken ct)
    {
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = new JsonObject { ["workspace"] = CasCommandRunner.WorkspaceShape(ws) };
        CopyRawString(p, req, "scope");
        var res = await agent.RequestAsync("workflows/list", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleGet(JsonElement? p, CancellationToken ct)
    {
        var name = RequireName(p, "workflows.get");
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["name"] = name,
        };
        CopyRawString(p, req, "scope");
        var res = await agent.RequestAsync("workflows/get", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleSave(JsonElement? p, CancellationToken ct)
    {
        var name = RequireName(p, "workflows.save");
        var runId = HostDatabase.GetTrimmedString(p, "runId")
            ?? throw HostRpcException.InvalidParams("workflows.save: runId is required");
        if (!p.HasValue || p.Value.ValueKind != JsonValueKind.Object ||
            !p.Value.TryGetProperty("meta", out var metaProp) || metaProp.ValueKind != JsonValueKind.Object)
            throw HostRpcException.InvalidParams("workflows.save: meta must be an object {description, whenToUse?, args?}");

        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["runId"] = runId,
            ["name"] = name,
            ["meta"] = JsonNode.Parse(metaProp.GetRawText()),
        };
        CopyRawString(p, req, "scope");
        if (HostDatabase.GetBool(p, "overwrite") is { } ov) req["overwrite"] = ov;
        var res = await agent.RequestAsync("workflows/save", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleDelete(JsonElement? p, CancellationToken ct)
    {
        var name = RequireName(p, "workflows.delete");
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["name"] = name,
        };
        CopyRawString(p, req, "scope");
        var res = await agent.RequestAsync("workflows/delete", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleMove(JsonElement? p, CancellationToken ct)
    {
        var name = RequireName(p, "workflows.move");
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["name"] = name,
        };
        var res = await agent.RequestAsync("workflows/move", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleUpdateMeta(JsonElement? p, CancellationToken ct)
    {
        var name = RequireName(p, "workflows.updateMeta");
        if (!p.HasValue || p.Value.ValueKind != JsonValueKind.Object ||
            !p.Value.TryGetProperty("meta", out var metaProp) || metaProp.ValueKind != JsonValueKind.Object)
            throw HostRpcException.InvalidParams("workflows.updateMeta: meta must be an object");

        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["name"] = name,
            ["meta"] = JsonNode.Parse(metaProp.GetRawText()),
        };
        CopyRawString(p, req, "scope");
        var res = await agent.RequestAsync("workflows/updateMeta", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleRuns(JsonElement? p, CancellationToken ct)
    {
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        long limit = Math.Clamp(HostDatabase.GetInt64(p, "limit") ?? MaxRunsLimit, 1, MaxRunsLimit);
        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["limit"] = limit,
        };
        CopyRawString(p, req, "name");
        CopyRawString(p, req, "scope");
        var res = await agent.RequestAsync("workflows/runs", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleForRun(JsonElement? p, CancellationToken ct)
    {
        var runId = HostDatabase.GetTrimmedString(p, "runId")
            ?? throw HostRpcException.InvalidParams("workflows.forRun: runId is required");
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["runId"] = runId,
        };
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("candidates", out var cand) && cand.ValueKind == JsonValueKind.Array)
        {
            req["candidates"] = JsonNode.Parse(cand.GetRawText());
        }
        var res = await agent.RequestAsync("workflows/forRun", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private static string RequireName(JsonElement? p, string method) =>
        HostDatabase.GetTrimmedString(p, "name")
        ?? throw HostRpcException.InvalidParams($"{method}: name is required");

    private static void CopyRawString(JsonElement? p, JsonObject target, string key)
    {
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            target[key] = prop.GetString();
        }
    }
}
