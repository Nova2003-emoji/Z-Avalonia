using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// SSH remote workspaces over Domain RPC v1 (<c>remote.*</c>, M6.2).
/// <para>
/// hostd owns the SSH lifecycle: it validates targets, persists devices in
/// <c>&lt;profile&gt;/remote-state.json</c>, reuses one tunnel per host and closes this process's
/// tunnels on <c>host.shutdown</c>. The client only edits the registry and asks to connect.
/// </para>
/// </summary>
public interface IRemoteService : IDisposable
{
    /// <summary><c>evt.remote.status</c>: a device transitioned online/offline.</summary>
    event Action<RemoteStatusEvent>? StatusChanged;

    /// <summary><c>evt.remote.closed</c>: this process released a tunnel.</summary>
    event Action<RemoteClosedEvent>? Closed;

    Task<RemoteListHostsResult> ListHostsAsync(CancellationToken ct = default);

    Task<RemoteHostDto> SaveHostAsync(RemoteSaveHostParams request, CancellationToken ct = default);

    Task<RemoteRemoveHostResult> RemoveHostAsync(string hostId, CancellationToken ct = default);

    Task<RemoteHostDto> ConnectAsync(string hostId, CancellationToken ct = default);

    Task<RemoteDisconnectResult> DisconnectAsync(string hostId, CancellationToken ct = default);

    Task<RemoteListHostsResult> StatusAsync(CancellationToken ct = default);

    Task<RemoteListHostsResult> ReadDirectoryAsync(CancellationToken ct = default);

    Task<RemoteProjectEntryDto> AddProjectAsync(RemoteAddProjectParams request,
        CancellationToken ct = default);

    Task<RemoteRemoveProjectResult> RemoveProjectAsync(string entryId,
        CancellationToken ct = default);

    Task<RemoteAutoReconnectResult> SetAutoReconnectAsync(bool enabled,
        CancellationToken ct = default);
}

public sealed class RpcRemoteService : IRemoteService
{
    private readonly RpcClient _rpc;
    private readonly IDisposable _statusSubscription;
    private readonly IDisposable _closedSubscription;

    public RpcRemoteService(RpcClient rpc)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _statusSubscription = _rpc.On(DomainProtocol.Events.RemoteStatus, OnStatus);
        _closedSubscription = _rpc.On(DomainProtocol.Events.RemoteClosed, OnClosed);
    }

    public event Action<RemoteStatusEvent>? StatusChanged;
    public event Action<RemoteClosedEvent>? Closed;

    private void OnStatus(JsonElement? payload)
    {
        if (payload is not { } element) return;
        try
        {
            var value = element.Deserialize(ZCodeJson.Info<RemoteStatusEvent>());
            if (value is not null) StatusChanged?.Invoke(value);
        }
        catch (JsonException)
        {
            // Malformed event payloads are dropped rather than crashing the UI thread.
        }
    }

    private void OnClosed(JsonElement? payload)
    {
        if (payload is not { } element) return;
        try
        {
            var value = element.Deserialize(ZCodeJson.Info<RemoteClosedEvent>());
            if (value is not null) Closed?.Invoke(value);
        }
        catch (JsonException)
        {
        }
    }

    public Task<RemoteListHostsResult> ListHostsAsync(CancellationToken ct = default) =>
        Request<RemoteListHostsResult, RemoteEmptyParams>(
            DomainProtocol.Methods.RemoteListHosts, new RemoteEmptyParams(), ct);

    public Task<RemoteHostDto> SaveHostAsync(RemoteSaveHostParams request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.Id);
        return Request<RemoteHostDto, RemoteSaveHostParams>(
            DomainProtocol.Methods.RemoteSaveHost, request, ct);
    }

    public Task<RemoteRemoveHostResult> RemoveHostAsync(string hostId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(hostId);
        return Request<RemoteRemoveHostResult, RemoteHostIdParams>(
            DomainProtocol.Methods.RemoteRemoveHost,
            new RemoteHostIdParams { HostId = hostId }, ct);
    }

    public Task<RemoteHostDto> ConnectAsync(string hostId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(hostId);
        return Request<RemoteHostDto, RemoteHostIdParams>(
            DomainProtocol.Methods.RemoteConnect,
            new RemoteHostIdParams { HostId = hostId }, ct);
    }

    public Task<RemoteDisconnectResult> DisconnectAsync(string hostId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(hostId);
        return Request<RemoteDisconnectResult, RemoteHostIdParams>(
            DomainProtocol.Methods.RemoteDisconnect,
            new RemoteHostIdParams { HostId = hostId }, ct);
    }

    public Task<RemoteListHostsResult> StatusAsync(CancellationToken ct = default) =>
        Request<RemoteListHostsResult, RemoteEmptyParams>(
            DomainProtocol.Methods.RemoteStatus, new RemoteEmptyParams(), ct);

    public Task<RemoteListHostsResult> ReadDirectoryAsync(CancellationToken ct = default) =>
        Request<RemoteListHostsResult, RemoteEmptyParams>(
            DomainProtocol.Methods.RemoteReadDirectory, new RemoteEmptyParams(), ct);

    public Task<RemoteProjectEntryDto> AddProjectAsync(RemoteAddProjectParams request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.HostId);
        return Request<RemoteProjectEntryDto, RemoteAddProjectParams>(
            DomainProtocol.Methods.RemoteAddProject, request, ct);
    }

    public Task<RemoteRemoveProjectResult> RemoveProjectAsync(string entryId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryId);
        return Request<RemoteRemoveProjectResult, RemoteEntryIdParams>(
            DomainProtocol.Methods.RemoteRemoveProject,
            new RemoteEntryIdParams { EntryId = entryId }, ct);
    }

    public Task<RemoteAutoReconnectResult> SetAutoReconnectAsync(bool enabled,
        CancellationToken ct = default) =>
        Request<RemoteAutoReconnectResult, RemoteAutoReconnectParams>(
            DomainProtocol.Methods.RemoteSetAutoReconnect,
            new RemoteAutoReconnectParams { Enabled = enabled }, ct);

    private Task<TResult> Request<TResult, TParams>(string method, TParams parameters,
        CancellationToken ct) where TParams : notnull =>
        _rpc.RequestAsync(method, ZCodeJson.SerializeToElement(parameters),
            ZCodeJson.Info<TResult>(), ct: ct);

    public void Dispose()
    {
        _statusSubscription.Dispose();
        _closedSubscription.Dispose();
    }
}
