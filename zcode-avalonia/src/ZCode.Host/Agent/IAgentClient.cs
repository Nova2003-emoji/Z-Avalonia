using System.Text.Json.Nodes;

namespace ZCode.Host.Agent;

public sealed record AgentNotification(string Method, JsonNode? Params);

public sealed record AgentServerRequest(JsonNode? Id, string Method, JsonNode? Params);

/// <summary>
/// Abstraction over a running Node <c>zcode.cjs</c> / <c>zcode-agent</c> stdio v4 NDJSON process.
/// Allows deterministic in-process fakes for unit tests alongside real OS process hosting.
/// </summary>
public interface IAgentClient : IAsyncDisposable
{
    string ClientId { get; }
    string ConnectionId { get; }
    string WorkspacePath { get; }
    int? ProcessId { get; }
    bool IsAlive { get; }
    JsonNode? ModelSettings { get; }

    event Action<AgentNotification>? NotificationReceived;
    event Action<AgentServerRequest>? ServerRequestReceived;
    event Action<int?, string>? Exited;

    Task<JsonNode?> RequestAsync(
        string method,
        JsonObject? parameters,
        TimeSpan? timeout = null,
        CancellationToken ct = default);

    Task<JsonNode?> SendCommandAsync(
        JsonObject envelope,
        TimeSpan? timeout = null,
        CancellationToken ct = default);

    Task<JsonNode?> SubscribeAsync(
        string topic,
        JsonObject? extra = null,
        CancellationToken ct = default);

    Task UnsubscribeAsync(
        string topic,
        string subscriptionId,
        CancellationToken ct = default);

    Task ShutdownAsync(TimeSpan grace, CancellationToken ct = default);

    double? SampleRssMb();
}

/// <summary>
/// Factory used by <see cref="AgentSupervisor"/> to spawn a new <see cref="IAgentClient"/>.
/// </summary>
public interface IAgentFactory
{
    Task<IAgentClient> SpawnAsync(string workspacePath, CancellationToken ct = default);
}
