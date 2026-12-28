using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// One process-wide host connection (architecture §6.4: never create an RpcClient per window;
/// event ordering and <c>epoch/seq</c> depend on a single subscription).
/// </summary>
public interface IHostConnection : IAsyncDisposable
{
    /// <summary>Handshake result. Throws if <see cref="ConnectAsync"/> has not completed.</summary>
    HostInfo Info { get; }

    bool IsConnected { get; }

    bool IsMock { get; }

    /// <summary>Short transport description for the status bar, e.g. <c>inproc:zcode-host</c>.</summary>
    string TransportName { get; }

    AgentStatus Agent { get; }

    event Action<AgentStatus>? AgentStatusChanged;

    event Action<HostShutdownNotice>? ShutdownRequested;

    event Action<TransportClosedInfo>? ConnectionClosed;

    /// <summary>host.hello + capability negotiation. Idempotent.</summary>
    Task ConnectAsync(CancellationToken ct = default);

    /// <summary><c>host.metrics</c>: hostd process + agent snapshot (settings window).</summary>
    Task<HostMetrics> GetMetricsAsync(CancellationToken ct = default);

    Task ShutdownAsync(string reason = "ui-exit", CancellationToken ct = default);
}

public sealed record HostShutdownNotice(string Reason, int DeadlineMs);
