using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.SystemIo;

namespace ZCode.Host.Handlers;

/// <summary>
/// Handles all 10 <c>remote.*</c> Domain RPC v1 methods:
/// <c>remote.listHosts</c>, <c>remote.saveHost</c>, <c>remote.removeHost</c>,
/// <c>remote.connect</c>, <c>remote.disconnect</c>, <c>remote.status</c>,
/// <c>remote.readDirectory</c>, <c>remote.addProject</c>, <c>remote.removeProject</c>,
/// and <c>remote.setAutoReconnect</c>.
/// </summary>
public sealed class RemoteHandlers
{
    private readonly RemoteSshService _remote;

    public RemoteHandlers(RemoteSshService remote)
    {
        _remote = remote;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.RemoteListHosts, HandleListHostsAsync);
        dispatcher.Register(DomainProtocol.Methods.RemoteSaveHost, HandleSaveHostAsync);
        dispatcher.Register(DomainProtocol.Methods.RemoteRemoveHost, HandleRemoveHostAsync);
        dispatcher.Register(DomainProtocol.Methods.RemoteConnect, HandleConnectAsync);
        dispatcher.Register(DomainProtocol.Methods.RemoteDisconnect, HandleDisconnectAsync);
        dispatcher.Register(DomainProtocol.Methods.RemoteStatus, HandleStatusAsync);
        dispatcher.Register(DomainProtocol.Methods.RemoteReadDirectory, HandleReadDirectoryAsync);
        dispatcher.Register(DomainProtocol.Methods.RemoteAddProject, HandleAddProjectAsync);
        dispatcher.Register(DomainProtocol.Methods.RemoteRemoveProject, HandleRemoveProjectAsync);
        dispatcher.Register(DomainProtocol.Methods.RemoteSetAutoReconnect, HandleSetAutoReconnectAsync);
    }

    private ValueTask<byte[]> HandleListHostsAsync(JsonElement? parameters, CancellationToken ct) =>
        ValueTask.FromResult(ModelHandlers.SerializeNode(_remote.GetStatusSnapshot(includeAutoReconnect: true)));

    private ValueTask<byte[]> HandleStatusAsync(JsonElement? parameters, CancellationToken ct) =>
        ValueTask.FromResult(ModelHandlers.SerializeNode(_remote.GetStatusSnapshot(includeAutoReconnect: true)));

    private ValueTask<byte[]> HandleReadDirectoryAsync(JsonElement? parameters, CancellationToken ct) =>
        ValueTask.FromResult(ModelHandlers.SerializeNode(_remote.GetStatusSnapshot(includeAutoReconnect: false)));

    private ValueTask<byte[]> HandleSaveHostAsync(JsonElement? parameters, CancellationToken ct)
    {
        var id = ReadString(parameters, "id");
        if (string.IsNullOrEmpty(id))
            throw HostRpcException.InvalidParams("id is required");

        var displayName = ReadString(parameters, "displayName");
        var target = ReadObject(parameters, "target")
            ?? throw HostRpcException.InvalidParams("target is required");

        var saved = _remote.SaveHost(id, displayName, target);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(saved));
    }

    private ValueTask<byte[]> HandleRemoveHostAsync(JsonElement? parameters, CancellationToken ct)
    {
        var hostId = ReadString(parameters, "hostId") ?? ReadString(parameters, "id");
        if (string.IsNullOrEmpty(hostId))
            throw HostRpcException.InvalidParams("hostId is required");

        var res = _remote.RemoveHost(hostId);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(res));
    }

    private async ValueTask<byte[]> HandleConnectAsync(JsonElement? parameters, CancellationToken ct)
    {
        var hostId = ReadString(parameters, "hostId") ?? ReadString(parameters, "id");
        if (string.IsNullOrEmpty(hostId))
            throw HostRpcException.InvalidParams("hostId is required");

        var res = await _remote.ConnectAsync(hostId, ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res);
    }

    private ValueTask<byte[]> HandleDisconnectAsync(JsonElement? parameters, CancellationToken ct)
    {
        var hostId = ReadString(parameters, "hostId") ?? ReadString(parameters, "id");
        if (string.IsNullOrEmpty(hostId))
            throw HostRpcException.InvalidParams("hostId is required");

        var res = _remote.Disconnect(hostId);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(res));
    }

    private ValueTask<byte[]> HandleAddProjectAsync(JsonElement? parameters, CancellationToken ct)
    {
        var hostId = ReadString(parameters, "hostId") ?? ReadString(parameters, "id");
        if (string.IsNullOrEmpty(hostId))
            throw HostRpcException.InvalidParams("hostId is required");

        var project = ReadObject(parameters, "project")
            ?? throw HostRpcException.InvalidParams("project is required");

        var res = _remote.AddProject(hostId, project);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(res));
    }

    private ValueTask<byte[]> HandleRemoveProjectAsync(JsonElement? parameters, CancellationToken ct)
    {
        var entryId = ReadString(parameters, "entryId") ?? ReadString(parameters, "id");
        if (string.IsNullOrEmpty(entryId))
            throw HostRpcException.InvalidParams("entryId is required");

        var res = _remote.RemoveProject(entryId);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(res));
    }

    private ValueTask<byte[]> HandleSetAutoReconnectAsync(JsonElement? parameters, CancellationToken ct)
    {
        bool? enabled = ReadNullableBool(parameters, "enabled") ?? ReadNullableBool(parameters, "autoReconnect");
        if (!enabled.HasValue)
            throw HostRpcException.InvalidParams("enabled is required");

        var res = _remote.SetAutoReconnect(enabled.Value);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(res));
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

    private static JsonObject? ReadObject(JsonElement? parameters, string name)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.Object)
        {
            return JsonNode.Parse(prop.GetRawText()) as JsonObject;
        }
        return null;
    }

    private static bool? ReadNullableBool(JsonElement? parameters, string name)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty(name, out var prop)
            && prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return prop.GetBoolean();
        }
        return null;
    }
}
