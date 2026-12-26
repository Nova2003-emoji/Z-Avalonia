using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 4 <c>offpeak.*</c> RPC handlers:
/// <c>offpeak.list</c>, <c>offpeak.support</c>, <c>offpeak.update</c>,
/// <c>offpeak.pause</c>, <c>offpeak.resume</c>, <c>offpeak.delete</c>.
/// Mirrors <c>zcode-hostd/src/methods/offpeak.rs</c>.
/// </summary>
public sealed class OffPeakHandlers
{
    private readonly OffPeakStore _store;
    private readonly IHostEventSink _events;

    public OffPeakHandlers(OffPeakStore store, IHostEventSink events)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _events = events ?? throw new ArgumentNullException(nameof(events));
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.OffPeakList, HandleList);
        dispatcher.Register(DomainProtocol.Methods.OffPeakSupport, HandleSupport);
        dispatcher.Register(DomainProtocol.Methods.OffPeakUpdate, HandleUpdate);
        dispatcher.Register(DomainProtocol.Methods.OffPeakPause, HandlePause);
        dispatcher.Register(DomainProtocol.Methods.OffPeakResume, HandleResume);
        dispatcher.Register(DomainProtocol.Methods.OffPeakDelete, HandleDelete);
    }

    private ValueTask<byte[]> HandleList(JsonElement? p, CancellationToken ct) =>
        ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject
        {
            ["tasks"] = _store.List(),
            ["support"] = OffPeakStore.BuildSupport(),
        }));

    private ValueTask<byte[]> HandleSupport(JsonElement? p, CancellationToken ct) =>
        ValueTask.FromResult(ModelHandlers.SerializeNode(OffPeakStore.BuildSupport()));

    private ValueTask<byte[]> HandleUpdate(JsonElement? p, CancellationToken ct)
    {
        var id = HostDatabase.GetTrimmedString(p, "offPeakTaskId")
            ?? throw HostRpcException.InvalidParams("offPeakTaskId is required");
        var title = HostDatabase.GetTrimmedString(p, "title");
        var prompt = HostDatabase.GetTrimmedString(p, "prompt");
        var permissionMode = HostDatabase.GetTrimmedString(p, "permissionMode");
        JsonObject? modelSel = null;
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("modelSelection", out var msProp) && msProp.ValueKind == JsonValueKind.Object)
        {
            modelSel = JsonNode.Parse(msProp.GetRawText()) as JsonObject;
        }

        var task = _store.Update(id, title, prompt, permissionMode, modelSel);
        EmitUpdated(id, "updated");
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["task"] = task }));
    }

    private ValueTask<byte[]> HandlePause(JsonElement? p, CancellationToken ct)
    {
        var id = HostDatabase.GetTrimmedString(p, "offPeakTaskId")
            ?? throw HostRpcException.InvalidParams("offPeakTaskId is required");
        var task = _store.Pause(id);
        EmitUpdated(id, "paused");
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["task"] = task }));
    }

    private ValueTask<byte[]> HandleResume(JsonElement? p, CancellationToken ct)
    {
        var id = HostDatabase.GetTrimmedString(p, "offPeakTaskId")
            ?? throw HostRpcException.InvalidParams("offPeakTaskId is required");
        var task = _store.Resume(id);
        EmitUpdated(id, "resumed");
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["task"] = task }));
    }

    private ValueTask<byte[]> HandleDelete(JsonElement? p, CancellationToken ct)
    {
        var id = HostDatabase.GetTrimmedString(p, "offPeakTaskId")
            ?? throw HostRpcException.InvalidParams("offPeakTaskId is required");
        _store.Delete(id);
        EmitUpdated(id, "deleted");
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject
        {
            ["offPeakTaskId"] = id,
            ["deleted"] = true,
        }));
    }

    private void EmitUpdated(string id, string reason) =>
        _events.Emit(DomainProtocol.Events.OffPeakUpdated, w =>
        {
            w.WriteString("offPeakTaskId", id);
            w.WriteString("reason", reason);
        });
}
