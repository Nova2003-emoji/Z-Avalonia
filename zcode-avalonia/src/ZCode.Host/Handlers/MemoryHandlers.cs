using System.Text.Json;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 4 <c>memory.*</c> RPC handlers:
/// <c>memory.list</c>, <c>memory.read</c>, <c>memory.save</c>, <c>memory.delete</c>, <c>memory.clear</c>.
/// Mirrors <c>zcode-hostd/src/methods/memory.rs</c>.
/// </summary>
public sealed class MemoryHandlers
{
    private readonly MemoryStore _store;
    private readonly WorkspaceResolver _workspace;

    public MemoryHandlers(MemoryStore store, WorkspaceResolver workspace)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.MemoryList, HandleList);
        dispatcher.Register(DomainProtocol.Methods.MemoryRead, HandleRead);
        dispatcher.Register(DomainProtocol.Methods.MemorySave, HandleSave);
        dispatcher.Register(DomainProtocol.Methods.MemoryDelete, HandleDelete);
        dispatcher.Register(DomainProtocol.Methods.MemoryClear, HandleClear);
    }

    private ValueTask<byte[]> HandleList(JsonElement? p, CancellationToken ct)
    {
        var ws = _workspace.Resolve(p);
        var scope = HostDatabase.GetTrimmedString(p, "scope");
        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.List(ws, scope)));
    }

    private ValueTask<byte[]> HandleRead(JsonElement? p, CancellationToken ct)
    {
        var ws = _workspace.Resolve(p);
        var scope = HostDatabase.GetTrimmedString(p, "scope")
            ?? throw HostRpcException.InvalidParams("scope is required");
        var name = HostDatabase.GetTrimmedString(p, "name")
            ?? throw HostRpcException.InvalidParams("name is required");
        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.Read(ws, scope, name)));
    }

    private ValueTask<byte[]> HandleSave(JsonElement? p, CancellationToken ct)
    {
        var ws = _workspace.Resolve(p);
        var scope = HostDatabase.GetTrimmedString(p, "scope")
            ?? throw HostRpcException.InvalidParams("scope is required");
        var name = HostDatabase.GetTrimmedString(p, "name")
            ?? throw HostRpcException.InvalidParams("name is required");
        if (!p.HasValue || p.Value.ValueKind != JsonValueKind.Object ||
            !p.Value.TryGetProperty("content", out var contentProp) || contentProp.ValueKind != JsonValueKind.String)
            throw HostRpcException.InvalidParams("content (string) is required");

        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.Save(ws, scope, name, contentProp.GetString()!)));
    }

    private ValueTask<byte[]> HandleDelete(JsonElement? p, CancellationToken ct)
    {
        var ws = _workspace.Resolve(p);
        var scope = HostDatabase.GetTrimmedString(p, "scope")
            ?? throw HostRpcException.InvalidParams("scope is required");
        var name = HostDatabase.GetTrimmedString(p, "name")
            ?? throw HostRpcException.InvalidParams("name is required");
        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.Delete(ws, scope, name)));
    }

    private ValueTask<byte[]> HandleClear(JsonElement? p, CancellationToken ct)
    {
        var ws = _workspace.Resolve(p);
        var scope = HostDatabase.GetTrimmedString(p, "scope")
            ?? throw HostRpcException.InvalidParams("scope is required");
        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.Clear(ws, scope)));
    }
}
