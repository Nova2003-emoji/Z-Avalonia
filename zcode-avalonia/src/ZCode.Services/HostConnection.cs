using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>Owns the transport + RpcClient and performs the Domain RPC v1 handshake.</summary>
public sealed class HostConnection : IHostConnection
{
    private readonly RpcClient _rpc;
    private readonly IRpcLogger _log;
    private readonly string _clientVersion;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly List<IDisposable> _subscriptions = [];

    private HostInfo? _info;
    private AgentStatus _agent = AgentStatus.Unknown;
    private int _connected;
    private int _agentStatusSeen;

    public HostConnection(RpcClient rpc, bool isMock, string? clientVersion = null, IRpcLogger? logger = null)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _log = logger ?? NullRpcLogger.Instance;
        _clientVersion = string.IsNullOrWhiteSpace(clientVersion) ? DomainProtocol.ProductVersion : clientVersion;
        IsMock = isMock;

        _subscriptions.Add(_rpc.On(DomainProtocol.Events.AgentStatus, OnAgentStatus));
        _subscriptions.Add(_rpc.On(DomainProtocol.Events.HostShutdown, OnHostShutdown));
        _rpc.Closed += OnTransportClosed;
    }

    public string TransportName => _rpc.TransportName;

    public bool IsMock { get; }

    public bool IsConnected => Volatile.Read(ref _connected) != 0;

    public HostInfo Info => _info ?? throw new InvalidOperationException("Handshake has not completed.");

    public AgentStatus Agent => _agent;

    public event Action<AgentStatus>? AgentStatusChanged;
    public event Action<HostShutdownNotice>? ShutdownRequested;
    public event Action<TransportClosedInfo>? ConnectionClosed;

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsConnected) return;

            var hello = new HelloParams
            {
                Client = new ClientInfo { Name = "ZCode.Avalonia", Version = _clientVersion },
                Capabilities =
                [
                    DomainProtocol.Capabilities.SessionFrames,
                    DomainProtocol.Capabilities.InteractionResolve,
                ],
            };

            var result = await _rpc.RequestAsync(
                DomainProtocol.Methods.Hello,
                ZCodeJson.SerializeToElement(hello),
                ZCodeJson.Info<HelloResult>(),
                TimeSpan.FromSeconds(10),
                ct).ConfigureAwait(false);

            if (!string.Equals(result.Protocol, DomainProtocol.Name, StringComparison.Ordinal))
            {
                throw new RpcException(RpcErrorCodes.Unsupported, DomainErrorCodes.ProtocolMismatch,
                    $"hostd speaks '{result.Protocol}', client requires '{DomainProtocol.Name}'");
            }

            _info = new HostInfo(
                result.Protocol,
                result.Hostd,
                result.Pid,
                result.Capabilities,
                result.Limits.MaxFrameBytes,
                result.Limits.PtyChunkBytes,
                result.Limits.EventBuffer);

            // The host may already have pushed evt.agent.status while the hello response was in
            // flight (mock host does); do not clobber the fresher state with the handshake snapshot.
            if (Volatile.Read(ref _agentStatusSeen) == 0)
            {
                _agent = new AgentStatus(
                    DtoMapping.ParseAgentState(result.Agent.State),
                    result.Agent.Pid,
                    result.Agent.RssMb,
                    result.Agent.Workspaces,
                    result.Agent.LastError);
            }

            Volatile.Write(ref _connected, 1);
            _log.Log(RpcLogLevel.Info,
                $"handshake ok: hostd={result.Hostd} pid={result.Pid} caps=[{string.Join(',', result.Capabilities)}]");

            AgentStatusChanged?.Invoke(_agent);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private void OnAgentStatus(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        var dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<AgentStatusParams>());
        if (dto is null) return;

        Volatile.Write(ref _agentStatusSeen, 1);
        _agent = new AgentStatus(
            DtoMapping.ParseAgentState(dto.State),
            dto.Pid,
            dto.RssMb,
            dto.Workspaces,
            dto.LastError);

        AgentStatusChanged?.Invoke(_agent);
    }

    private void OnHostShutdown(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        var dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<HostShutdownParams>());
        if (dto is null) return;
        ShutdownRequested?.Invoke(new HostShutdownNotice(dto.Reason, dto.DeadlineMs));
    }

    private void OnTransportClosed(TransportClosedInfo info)
    {
        Volatile.Write(ref _connected, 0);
        ConnectionClosed?.Invoke(info);
    }

    public async Task<HostMetrics> GetMetricsAsync(CancellationToken ct = default)
    {
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.Metrics,
            null,
            ZCodeJson.Info<MetricsResult>(),
            ct: ct).ConfigureAwait(false);

        return new HostMetrics(
            result.Hostd.RssMb,
            result.Hostd.PrivateMb,
            result.Hostd.Threads,
            result.Hostd.UptimeMs,
            new AgentStatus(
                DtoMapping.ParseAgentState(result.Agent.State),
                result.Agent.Pid,
                result.Agent.RssMb,
                result.Agent.Workspaces,
                result.Agent.LastError));
    }

    public async Task ShutdownAsync(string reason = "ui-exit", CancellationToken ct = default)
    {
        if (!IsConnected) return;

        try
        {
            var parameters = ZCodeJson.SerializeToElement(new ShutdownParams { Reason = reason, DeadlineMs = 3000 });
            await _rpc.RequestAsync(
                DomainProtocol.Methods.Shutdown,
                parameters,
                ZCodeJson.Info<AckResult>(),
                TimeSpan.FromSeconds(3),
                ct).ConfigureAwait(false);
        }
        catch (RpcException ex)
        {
            _log.Log(RpcLogLevel.Warning, "host.shutdown failed: " + ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _rpc.Closed -= OnTransportClosed;
        foreach (var subscription in _subscriptions) subscription.Dispose();
        await _rpc.DisposeAsync().ConfigureAwait(false);
        _connectGate.Dispose();
    }
}
