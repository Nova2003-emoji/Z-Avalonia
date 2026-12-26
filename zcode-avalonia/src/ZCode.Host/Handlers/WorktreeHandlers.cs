using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.SystemIo;

namespace ZCode.Host.Handlers;

/// <summary>
/// Handles <c>worktree.list</c>, <c>worktree.create</c>, and <c>worktree.remove</c>.
/// </summary>
public sealed class WorktreeHandlers
{
    private readonly WorktreeEngine _worktree;
    private readonly WorkspaceResolver _workspace;
    private readonly Func<string, bool>? _hasTerminalUnderPath;
    private readonly Func<string, bool>? _hasRunningSessionUnderPath;

    public WorktreeHandlers(
        WorktreeEngine worktree,
        WorkspaceResolver workspace,
        Func<string, bool>? hasTerminalUnderPath = null,
        Func<string, bool>? hasRunningSessionUnderPath = null)
    {
        _worktree = worktree;
        _workspace = workspace;
        _hasTerminalUnderPath = hasTerminalUnderPath;
        _hasRunningSessionUnderPath = hasRunningSessionUnderPath;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.WorktreeList, HandleListAsync);
        dispatcher.Register(DomainProtocol.Methods.WorktreeCreate, HandleCreateAsync);
        dispatcher.Register(DomainProtocol.Methods.WorktreeRemove, HandleRemoveAsync);
    }

    private async ValueTask<byte[]> HandleListAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var res = await _worktree.ListAsync(ws, ct).ConfigureAwait(false);

        var arr = new JsonArray();
        foreach (var wt in res.Worktrees)
            arr.Add((JsonNode)ToEntryJson(wt));

        var obj = new JsonObject
        {
            ["worktrees"] = arr,
        };
        if (res.SourceRoot is not null)
            obj["sourceRoot"] = res.SourceRoot;

        return ModelHandlers.SerializeNode(obj);
    }

    private async ValueTask<byte[]> HandleCreateAsync(JsonElement? parameters, CancellationToken ct)
    {
        var sourcePath = ReadString(parameters, "sourcePath") ?? _workspace.Resolve(parameters);
        var startRef = ReadString(parameters, "startRef");
        bool carryChanges = ReadBool(parameters, "carryChanges", defaultValue: false);

        var res = await _worktree.CreateAsync(sourcePath, startRef, carryChanges, ct).ConfigureAwait(false);

        var obj = new JsonObject
        {
            ["ok"] = res.Ok,
        };
        if (res.Worktree is not null)
            obj["worktree"] = ToEntryJson(res.Worktree);
        if (res.Cwd is not null)
            obj["cwd"] = res.Cwd;
        if (res.Error is not null)
            obj["error"] = ToErrorJson(res.Error);

        return ModelHandlers.SerializeNode(obj);
    }

    private async ValueTask<byte[]> HandleRemoveAsync(JsonElement? parameters, CancellationToken ct)
    {
        var path = ReadString(parameters, "path");
        if (string.IsNullOrEmpty(path))
            throw HostRpcException.InvalidParams("path is required");
        bool force = ReadBool(parameters, "force", defaultValue: false);

        var res = await _worktree.RemoveAsync(path, force, _hasTerminalUnderPath, _hasRunningSessionUnderPath, ct).ConfigureAwait(false);

        var obj = new JsonObject
        {
            ["ok"] = res.Ok,
        };
        if (res.Error is not null)
            obj["error"] = ToErrorJson(res.Error);

        return ModelHandlers.SerializeNode(obj);
    }

    private static JsonObject ToEntryJson(WorktreeEntryInfo e)
    {
        var obj = new JsonObject
        {
            ["path"] = e.Path,
            ["bucket"] = e.Bucket,
            ["sourceRoot"] = e.SourceRoot,
            ["state"] = e.State,
        };
        if (e.Head is not null)
            obj["head"] = e.Head;
        if (e.BranchName is not null)
            obj["branchName"] = e.BranchName;
        if (e.Dirty.HasValue)
            obj["dirty"] = e.Dirty.Value;
        if (e.OnlyIgnored.HasValue)
            obj["onlyIgnored"] = e.OnlyIgnored.Value;
        return obj;
    }

    private static JsonObject ToErrorJson(WorktreeErrorInfo err)
    {
        var obj = new JsonObject
        {
            ["code"] = err.Code,
        };
        if (err.Detail is not null)
            obj["detail"] = err.Detail;
        return obj;
    }

    private static string? ReadString(JsonElement? parameters, string name)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString()?.Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }
        return null;
    }

    private static bool ReadBool(JsonElement? parameters, string name, bool defaultValue)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty(name, out var prop)
            && prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return prop.GetBoolean();
        }
        return defaultValue;
    }
}
