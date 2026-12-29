using System.Text.Json.Nodes;
using Xunit;
using ZCode.Host.Agent;
using ZCode.Host.Handlers;
using ZCode.Host.Host;

namespace ZCode.Host.Tests;

/// <summary>
/// Adversarial hardening batch A — <see cref="V4ProtocolTranslator"/> must release interaction
/// holds on agent crash and forget every per-session dictionary when a session is closed.
/// </summary>
public sealed class HardeningBatchATranslatorTests
{
    private static (AgentSupervisor Supervisor, V4ProtocolTranslator Translator) Build()
    {
        var eventBus = new HostEventBus("translator-harden");
        var supervisor = new AgentSupervisor(new ThrowingAgentFactory(), eventBus,
            new AgentSupervisorOptions { EnableReaper = false });
        var translator = new V4ProtocolTranslator(supervisor, eventBus, new NotificationHandlers(eventBus));
        return (supervisor, translator);
    }

    [Fact]
    public async Task Agent_exit_removes_pending_interactions_for_that_agent()
    {
        var (supervisor, translator) = Build();
        await using var lifetime = supervisor;
        var agent = new NullAgentClient { WorkspacePath = "/ws-a" };
        translator.AttachAgent(agent);

        translator.HandleServerRequest(agent, new AgentServerRequest(JsonValue.Create(1),
            "interaction/requestPermission",
            new JsonObject { ["requestId"] = "r1", ["interactionId"] = "i1", ["sessionId"] = "s1" }));
        translator.HandleServerRequest(agent, new AgentServerRequest(JsonValue.Create(2),
            "interaction/requestUserInput",
            new JsonObject { ["requestId"] = "r2", ["interactionId"] = "i2", ["sessionId"] = "s1" }));

        // Owner tracking: both are pending for this agent.
        agent.EmitExited();

        // Both were dropped and EndInteraction() was called once per entry (a stale hold would keep
        // the supervisor "busy" forever and disable idle reaping). Re-removing returns null.
        Assert.Null(translator.RemovePendingInteraction("i1"));
        Assert.Null(translator.RemovePendingInteraction("i2"));
        Assert.Equal("cold", supervisor.GetStatus().State);
    }

    [Fact]
    public async Task Remove_session_state_clears_every_session_dictionary()
    {
        var (supervisor, translator) = Build();
        await using var lifetime = supervisor;
        var agent = new NullAgentClient { WorkspacePath = "/ws-b" };
        translator.AttachAgent(agent);

        translator.AddSubscription(new SubscriptionRecord
        {
            HostSubscriptionId = "sub-1",
            Topic = "conversation/s-clean",
            SessionId = "s-clean",
            WorkspacePath = "/ws-b",
        });
        translator.SetSessionModel("s-clean", new JsonObject { ["modelId"] = "m" });
        translator.SetPendingTitle("s-clean", "pending");
        translator.SetTitle("s-clean", "title");
        _ = translator.GetProjection("s-clean");
        translator.ArmTurnTracker("s-clean", "turn-1", "m");
        translator.HandleServerRequest(agent, new AgentServerRequest(JsonValue.Create(9),
            "interaction/requestPermission",
            new JsonObject { ["requestId"] = "r9", ["interactionId"] = "i9", ["sessionId"] = "s-clean" }));

        translator.RemoveSessionState("s-clean");

        Assert.Null(translator.FindSubscription("sub-1", "s-clean"));
        Assert.Null(translator.GetSessionModel("s-clean"));
        Assert.Null(translator.TakePendingTitle("s-clean"));
        Assert.Null(translator.GetTitle("s-clean"));
        Assert.Null(translator.GetLatestHookProjection());
        Assert.Null(translator.QueryTurnMetrics("s-clean", null).Active);
        Assert.Null(translator.RemovePendingInteraction("i9"));
    }

    private sealed class ThrowingAgentFactory : IAgentFactory
    {
        public Task<IAgentClient> SpawnAsync(string workspacePath, CancellationToken ct = default) =>
            throw new InvalidOperationException("no agent expected");
    }

    /// <summary>Minimal agent used only to raise the exit signal the translator observes.</summary>
    private sealed class NullAgentClient : IAgentClient
    {
        public string ClientId => "null-agent";
        public string ConnectionId => "null-conn";
        public string WorkspacePath { get; init; } = "/ws";
        public int? ProcessId => null;
        public bool IsAlive { get; private set; } = true;
        public JsonNode? ModelSettings => null;

#pragma warning disable CS0067 // the translator only needs the event subscriptions
        public event Action<AgentNotification>? NotificationReceived;
        public event Action<AgentServerRequest>? ServerRequestReceived;
#pragma warning restore CS0067
        public event Action<int?, string>? Exited;

        public void EmitExited()
        {
            IsAlive = false;
            Exited?.Invoke(1, "exit code 1");
        }

        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters, TimeSpan? timeout = null,
            CancellationToken ct = default) => Task.FromResult<JsonNode?>(new JsonObject());

        public Task<JsonNode?> SendCommandAsync(JsonObject envelope, TimeSpan? timeout = null,
            CancellationToken ct = default) => Task.FromResult<JsonNode?>(new JsonObject());

        public Task<JsonNode?> SubscribeAsync(string topic, JsonObject? extra = null, CancellationToken ct = default) =>
            Task.FromResult<JsonNode?>(new JsonObject());

        public Task UnsubscribeAsync(string topic, string subscriptionId, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task ShutdownAsync(TimeSpan grace, CancellationToken ct = default)
        {
            IsAlive = false;
            return Task.CompletedTask;
        }

        public double? SampleRssMb() => null;

        public ValueTask DisposeAsync() => new(ShutdownAsync(TimeSpan.Zero));
    }
}
