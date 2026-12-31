using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Handlers;
using ZCode.Host.Host;

namespace ZCode.Host.Agent;

public sealed class SubscriptionRecord
{
    public required string HostSubscriptionId { get; init; }
    public required string Topic { get; init; }
    public string? SessionId { get; init; }
    public required string WorkspacePath { get; init; }
    public string? AgentSubscriptionId { get; set; }
}

public sealed class PendingInteractionRecord
{
    public required string InteractionId { get; init; }
    public required string RequestId { get; init; }
    public required string Kind { get; init; }
    public string? SessionId { get; init; }
    public required string WorkspacePath { get; init; }

    /// <summary>The agent process that raised the prompt; cleared out when that process exits.</summary>
    public IAgentClient? Owner { get; init; }
}

public sealed class SessionProjection
{
    public JsonArray SlashCommands { get; set; } = new();
    public JsonNode? Plan { get; set; }
    public JsonArray BackgroundWorks { get; set; } = new();
    public JsonNode? HookAdmission { get; set; }
    public JsonNode? McpAdmission { get; set; }
    public JsonNode? HookReview { get; set; }
}

/// <summary>
/// Receives prompts that can only be answered by a human, for sessions owned by an unattended
/// caller (e.g. a scheduled automation). Implementations must return quickly and never block the
/// agent reader thread.
/// </summary>
public interface IUnattendedInteractionHandler
{
    bool Handles(IAgentClient agent, string? sessionId);

    void OnInteractivePrompt(IAgentClient agent, string? sessionId, string interactionId, string kind);
}

/// <summary>
/// Translates v4 NDJSON notifications and server requests from <see cref="IAgentClient"/> into
/// Domain RPC v1 <c>evt.*</c> notifications, maintains per-session runtime state (<c>session_models</c>,
/// <c>pending_titles</c>, subscriptions, projections, pending interactions, turn metrics), and
/// implements exact transcript row normalization (including strict <c>reasoning</c> <c>partId</c> separation).
/// Mirrors <c>zcode-hostd/src/host.rs</c> and <c>methods/session.rs::transcript_items</c>.
/// </summary>
public sealed class V4ProtocolTranslator
{
    /// <summary>Possible array payload keys of an <c>index</c> frame (static: no per-frame array).</summary>
    private static readonly string[] IndexArrayKeys = ["upserted", "updated", "sessions", "entries"];

    /// <summary>v4 delta op that reports live stream recovery progress.</summary>
    private const string StreamRecoveryOp = "streamRecovery.updated";

    private readonly AgentSupervisor _supervisor;
    private readonly IHostEventSink _events;
    private readonly NotificationHandlers _notifications;
    private readonly Lock _gate = new();

    private IUnattendedInteractionHandler? _unattendedHandler;

    private readonly Dictionary<string, SubscriptionRecord> _subscriptions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _sessionModels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pendingTitles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _titles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode?> _indexCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionProjection> _projections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingInteractionRecord> _pendingInteractions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TurnMetricsTracker> _activeTrackers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TurnMetricsSnapshot>> _turnHistory = new(StringComparer.Ordinal);
    private long _nextSubscriptionSeq;

    public V4ProtocolTranslator(
        AgentSupervisor supervisor,
        IHostEventSink events,
        NotificationHandlers notifications)
    {
        _supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
    }

    public void AttachAgent(IAgentClient agent)
    {
        agent.NotificationReceived += notif => HandleNotification(agent, notif);
        agent.ServerRequestReceived += req => HandleServerRequest(agent, req);
        agent.Exited += (_, status) => HandleAgentExited(agent, status);
    }

    public async Task OnAgentStartedAsync(IAgentClient agent, CancellationToken ct)
    {
        AttachAgent(agent);
        await ResubscribeAllAsync(agent, ct).ConfigureAwait(false);
    }

    // --- State accessors ---

    public string NextHostSubscriptionId() =>
        $"sub-{Interlocked.Increment(ref _nextSubscriptionSeq)}";

    public void AddSubscription(SubscriptionRecord record)
    {
        lock (_gate)
        {
            _subscriptions[record.HostSubscriptionId] = record;
        }
    }

    public SubscriptionRecord? FindSubscription(string? subscriptionId, string? sessionId)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(subscriptionId) && _subscriptions.TryGetValue(subscriptionId, out var byId))
                return byId;

            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                var bySession = _subscriptions.Values.FirstOrDefault(s =>
                    string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
                if (bySession is not null) return bySession;

                var convTopic = $"conversation/{sessionId}";
                return _subscriptions.Values.FirstOrDefault(s =>
                    string.Equals(s.Topic, convTopic, StringComparison.Ordinal));
            }

            return null;
        }
    }

    public SubscriptionRecord? RemoveSubscription(string? subscriptionId, string? sessionId)
    {
        lock (_gate)
        {
            var found = FindSubscription(subscriptionId, sessionId);
            if (found is not null)
                _subscriptions.Remove(found.HostSubscriptionId);
            return found;
        }
    }

    /// <summary>
    /// Drop every per-session dictionary entry: subscriptions, indexes, model selection, titles,
    /// projections, pending interactions (balancing <see cref="AgentSupervisor.BeginInteraction"/>),
    /// turn trackers and history. Without this, a closed session keeps holding memory and open
    /// interactions keep idle reaping disabled forever.
    /// </summary>
    public void RemoveSessionState(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return;

        var endedInteractions = 0;
        lock (_gate)
        {
            var toRemove = _subscriptions.Values
                .Where(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal) ||
                            s.Topic.Contains(sessionId, StringComparison.Ordinal))
                .Select(s => s.HostSubscriptionId)
                .ToList();
            foreach (var id in toRemove)
                _subscriptions.Remove(id);

            var idxRemove = _indexCache.Keys
                .Where(t => t.Contains(sessionId, StringComparison.Ordinal))
                .ToList();
            foreach (var k in idxRemove)
                _indexCache.Remove(k);

            _sessionModels.Remove(sessionId);
            _pendingTitles.Remove(sessionId);
            _titles.Remove(sessionId);
            _projections.Remove(sessionId);
            _activeTrackers.Remove(sessionId);
            _turnHistory.Remove(sessionId);

            var pendingRemove = _pendingInteractions
                .Where(kv => string.Equals(kv.Value.SessionId, sessionId, StringComparison.Ordinal))
                .Select(kv => kv.Key)
                .ToList();
            foreach (var interactionId in pendingRemove)
            {
                if (_pendingInteractions.Remove(interactionId)) endedInteractions++;
            }
        }

        for (var i = 0; i < endedInteractions; i++) _supervisor.EndInteraction();
    }

    public void SetSessionModel(string sessionId, JsonObject modelSelection)
    {
        lock (_gate)
        {
            _sessionModels[sessionId] = (JsonObject)modelSelection.DeepClone();
        }
    }

    public JsonObject? GetSessionModel(string sessionId)
    {
        lock (_gate)
        {
            return _sessionModels.TryGetValue(sessionId, out var sel) ? (JsonObject)sel.DeepClone() : null;
        }
    }

    public void SetPendingTitle(string sessionId, string title)
    {
        lock (_gate)
        {
            _pendingTitles[sessionId] = title;
        }
    }

    public string? TakePendingTitle(string sessionId)
    {
        lock (_gate)
        {
            if (_pendingTitles.Remove(sessionId, out var title))
                return title;
            return null;
        }
    }

    public void SetTitle(string sessionId, string title)
    {
        lock (_gate)
        {
            _titles[sessionId] = title;
        }
    }

    public string? GetTitle(string sessionId)
    {
        lock (_gate)
        {
            return _titles.TryGetValue(sessionId, out var t) ? t : null;
        }
    }

    public SessionProjection GetProjection(string sessionId)
    {
        lock (_gate)
        {
            if (!_projections.TryGetValue(sessionId, out var proj))
            {
                proj = new SessionProjection();
                _projections[sessionId] = proj;
            }
            return proj;
        }
    }

    public SessionProjection? GetLatestHookProjection()
    {
        lock (_gate)
        {
            return _projections.Values.FirstOrDefault(p => p.HookReview is not null || p.HookAdmission is not null);
        }
    }

    public void RecordSlashCommands(string sessionId, JsonNode? slashCommandsNode)
    {
        if (slashCommandsNode is not JsonArray arr || arr.Count == 0)
            return;
        lock (_gate)
        {
            if (!_projections.TryGetValue(sessionId, out var proj))
            {
                proj = new SessionProjection();
                _projections[sessionId] = proj;
            }
            proj.SlashCommands = (JsonArray)arr.DeepClone();
        }
    }

    public PendingInteractionRecord? RemovePendingInteraction(string interactionId)
    {
        lock (_gate)
        {
            if (_pendingInteractions.Remove(interactionId, out var rec))
                return rec;
            return null;
        }
    }

    public void ArmTurnTracker(string sessionId, string turnId, string? modelId)
    {
        lock (_gate)
        {
            _activeTrackers[sessionId] = new TurnMetricsTracker(sessionId, turnId, modelId);
        }
    }

    public (TurnMetricsSnapshot? Active, TurnMetricsSnapshot? Latest, List<TurnMetricsSnapshot> Turns) QueryTurnMetrics(
        string? sessionId,
        string? turnId)
    {
        lock (_gate)
        {
            TurnMetricsSnapshot? active = null;
            var turns = new List<TurnMetricsSnapshot>();

            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                if (_activeTrackers.TryGetValue(sessionId, out var tr) && !tr.IsCompleted)
                    active = tr.BuildSnapshot();
                if (_turnHistory.TryGetValue(sessionId, out var hist))
                    turns.AddRange(hist);
            }
            else
            {
                foreach (var tr in _activeTrackers.Values)
                {
                    if (!tr.IsCompleted && active is null)
                        active = tr.BuildSnapshot();
                }
                foreach (var hist in _turnHistory.Values)
                    turns.AddRange(hist);
            }

            if (!string.IsNullOrWhiteSpace(turnId))
            {
                turns = turns.Where(t => string.Equals(t.TurnId, turnId, StringComparison.Ordinal)).ToList();
                if (active is not null && !string.Equals(active.TurnId, turnId, StringComparison.Ordinal))
                    active = null;
            }

            turns.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
            if (turns.Count > TurnMetricsTracker.MaxHistoryPerSession)
                turns.RemoveRange(TurnMetricsTracker.MaxHistoryPerSession, turns.Count - TurnMetricsTracker.MaxHistoryPerSession);

            var latest = active ?? (turns.Count > 0 ? turns[0] : null);
            return (active, latest, turns);
        }
    }

    // --- Resubscribe replay after agent restart ---

    public async Task ResubscribeAllAsync(IAgentClient agent, CancellationToken ct)
    {
        List<SubscriptionRecord> subs;
        lock (_gate)
        {
            subs = _subscriptions.Values.ToList();
            foreach (var s in subs)
                s.AgentSubscriptionId = null;
        }

        foreach (var sub in subs)
        {
            try
            {
                var ack = await agent.SubscribeAsync(sub.Topic, null, ct).ConfigureAwait(false);
                var agentSubId = ack?["subscriptionId"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(agentSubId))
                {
                    lock (_gate) { sub.AgentSubscriptionId = agentSubId; }
                }

                var snap = ack?["snapshot"] ?? ack?["payload"]?["snapshot"];
                if (snap is not null)
                {
                    var payload = new JsonObject
                    {
                        ["kind"] = "snapshot",
                        ["snapshot"] = snap.DeepClone(),
                    };
                    EmitSessionFrame(sub.Topic, sub.HostSubscriptionId, 0, 0, "snapshot", payload);
                }
            }
            catch
            {
                // Individual resubscribe failures do not abort the rest.
            }
        }
    }

    // --- Notification & server request translation ---

    public void HandleNotification(IAgentClient agent, AgentNotification notif)
    {
        switch (notif.Method)
        {
            case "agent/exited":
            {
                var status = notif.Params?["status"]?.GetValue<string>();
                HandleAgentExited(agent, status);
                return;
            }

            case "v4/conversation/contextCompositionChanged":
            {
                var sessionId = notif.Params?["sessionId"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(sessionId))
                    return;
                var revision = CasCommandRunner.TryGetInt64(notif.Params?["revision"], out var rev) ? rev : 0;
                _events.Emit(DomainProtocol.Events.SessionContextComposition, w =>
                {
                    w.WriteString("sessionId", sessionId);
                    w.WriteNumber("revision", revision);
                });
                return;
            }

            case "session/event":
            {
                if (notif.Params is not JsonObject evtParams) return;
                if (!string.Equals(FindString(evtParams, "type"), StreamRecoveryOp, StringComparison.Ordinal))
                    return;
                var payload = evtParams["payload"] as JsonObject ?? evtParams;
                EmitStreamRecovery(FindString(evtParams, "sessionId") ?? FindString(payload, "sessionId"), payload);
                return;
            }

            case "v4/conversation/frame":
            {
                if (notif.Params is not JsonObject pObj)
                    return;
                var topic = pObj["topic"]?.GetValue<string>() ?? string.Empty;
                if (topic.StartsWith("sessions-index/", StringComparison.Ordinal))
                {
                    HandleSessionsIndexFrame(topic, pObj);
                }
                else
                {
                    HandleConversationFrame(topic, pObj);
                }
                return;
            }
        }
    }

    /// <summary>
    /// Registers (or clears with <c>null</c>) the handler that intercepts human-only prompts for
    /// unattended sessions. Decoupled from the automation scheduler so this translator has no
    /// dependency on it.
    /// </summary>
    public void SetUnattendedInteractionHandler(IUnattendedInteractionHandler? handler) =>
        _unattendedHandler = handler;

    /// <summary>Currently registered unattended-prompt handler, if any.</summary>
    public IUnattendedInteractionHandler? GetUnattendedInteractionHandler() => _unattendedHandler;

    public void HandleServerRequest(IAgentClient agent, AgentServerRequest req)
    {
        string kind;
        if (req.Method == "interaction/requestPermission")
            kind = "permission";
        else if (req.Method == "interaction/requestUserInput")
            kind = "userInput";
        else
            return;

        var pObj = req.Params as JsonObject;
        var reqId = FindString(pObj, "requestId")
            ?? req.Id?.ToJsonString().Trim('"')
            ?? Guid.NewGuid().ToString("N");
        var interactionId = FindString(pObj, "interactionId")
            ?? FindString(pObj, "requestId")
            ?? reqId;
        var sessionId = FindString(pObj, "sessionId");
        var toolName = FindString(pObj, "toolName");
        var riskLevel = FindString(pObj, "riskLevel");
        var questions = pObj?["questions"] as JsonArray;

        bool added;
        lock (_gate)
        {
            if (_pendingInteractions.ContainsKey(interactionId))
            {
                added = false;
            }
            else
            {
                _pendingInteractions[interactionId] = new PendingInteractionRecord
                {
                    InteractionId = interactionId,
                    RequestId = reqId,
                    Kind = kind,
                    SessionId = sessionId,
                    WorkspacePath = agent.WorkspacePath,
                    Owner = agent,
                };
                added = true;
            }
        }

        if (!added)
            return;

        var unattended = _unattendedHandler;
        if (unattended is not null)
        {
            try
            {
                if (unattended.Handles(agent, sessionId))
                {
                    // Remove from _pendingInteractions so it never leaks until agent exit, then fail fast.
                    lock (_gate) _pendingInteractions.Remove(interactionId);
                    unattended.OnInteractivePrompt(agent, sessionId, interactionId, kind);
                    return;
                }
            }
            catch
            {
                // A misbehaving handler must not swallow the prompt: fall through to normal routing.
            }
        }

        _supervisor.BeginInteraction();

        _events.Emit(DomainProtocol.Events.InteractionRequested, w =>
        {
            w.WriteString("interactionId", interactionId);
            w.WriteString("requestId", reqId);
            w.WriteString("kind", kind);
            if (!string.IsNullOrWhiteSpace(sessionId)) w.WriteString("sessionId", sessionId);
            if (!string.IsNullOrWhiteSpace(toolName)) w.WriteString("toolName", toolName);
            if (!string.IsNullOrWhiteSpace(riskLevel)) w.WriteString("riskLevel", riskLevel);
            if (questions is not null)
            {
                w.WritePropertyName("questions");
                questions.WriteTo(w);
            }
            w.WritePropertyName("payload");
            if (pObj is not null) pObj.WriteTo(w);
            else w.WriteStartObject();
        });

        var notifKind = kind == "permission" ? "permission_required" : "ask_user";
        var title = !string.IsNullOrWhiteSpace(sessionId) ? GetTitle(sessionId) ?? "ZCode" : "ZCode";
        var body = kind == "permission"
            ? $"需要权限确认{(toolName is not null ? $"：{toolName}" : string.Empty)}"
            : "Agent 等待你的回复";
        _notifications.EmitTaskNotification(notifKind, title, body, sessionId, sessionId, reqId);
    }

    private void HandleAgentExited(IAgentClient agent, string? statusText)
    {
        // The process crashed: every interaction it was waiting on is dead. Remove those pending
        // entries and release one interaction hold each, otherwise the supervisor keeps idling as
        // "busy" forever and the reaper never reclaims the workspace.
        var ended = 0;
        lock (_gate)
        {
            var dead = _pendingInteractions
                .Where(kv => ReferenceEquals(kv.Value.Owner, agent))
                .Select(kv => kv.Key)
                .ToList();
            foreach (var interactionId in dead)
            {
                if (_pendingInteractions.Remove(interactionId)) ended++;
            }
        }

        for (var i = 0; i < ended; i++) _supervisor.EndInteraction();

        if (_supervisor.Forget(agent, statusText))
        {
            _supervisor.EmitAgentExited(statusText);
        }
    }

    private void HandleSessionsIndexFrame(string topic, JsonObject pObj)
    {
        var upserted = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var titlesToEmit = new List<(string SessionId, string Title)>();

        lock (_gate)
        {
            _indexCache[topic] = pObj.DeepClone();
        }

        foreach (var key in IndexArrayKeys)
        {
            if (pObj[key] is not JsonArray arr)
                continue;
            foreach (var item in arr)
            {
                if (item is not JsonObject entry) continue;
                var sid = FindString(entry, "sessionId");
                if (string.IsNullOrWhiteSpace(sid) || !seen.Add(sid))
                    continue;

                var compact = new JsonObject { ["sessionId"] = sid };
                if (FindString(entry, "projectId") is { } pid) compact["projectId"] = pid;
                if (FindString(entry, "title") is { } title)
                {
                    compact["title"] = title;
                    SetTitle(sid, title);
                    titlesToEmit.Add((sid, title));
                }
                if (entry["updatedAt"] is { } ua) compact["updatedAt"] = ua.DeepClone();
                if (entry["pinned"] is { } pinned) compact["pinned"] = pinned.DeepClone();
                if (entry["archived"] is { } archived) compact["archived"] = archived.DeepClone();

                upserted.Add((JsonNode)compact);
            }
        }

        var removed = pObj["removed"] is JsonArray remArr ? (JsonArray)remArr.DeepClone() : new JsonArray();
        var revision = CasCommandRunner.TryGetInt64(pObj["revision"], out var rev) ? rev : 0;

        _events.Emit(DomainProtocol.Events.SessionIndex, w =>
        {
            w.WriteString("topic", topic);
            w.WritePropertyName("frame");
            pObj.WriteTo(w);
            w.WriteNumber("revision", revision);
            w.WritePropertyName("upserted");
            upserted.WriteTo(w);
            w.WritePropertyName("removed");
            removed.WriteTo(w);
        });

        foreach (var (sid, title) in titlesToEmit)
        {
            _events.Emit(DomainProtocol.Events.SessionTitle, w =>
            {
                w.WriteString("sessionId", sid);
                w.WriteString("title", title);
            });
        }
    }

    private void HandleConversationFrame(string topic, JsonObject pObj)
    {
        var sessionId = topic.StartsWith("conversation/", StringComparison.Ordinal)
            ? topic["conversation/".Length..]
            : FindString(pObj, "sessionId") ?? string.Empty;

        var source = pObj["frame"] as JsonObject ?? pObj;
        var payload = source["payload"] ?? source;

        // Null-safe fromSeq / toSeq (matching host.rs:671-681)
        long fromSeq = CasCommandRunner.TryGetInt64(source["fromSeq"], out var fs) ? fs : 0;
        long toSeq = CasCommandRunner.TryGetInt64(source["toSeq"], out var ts)
            ? ts
            : (CasCommandRunner.TryGetInt64(pObj["seq"], out var ps) ? ps : fromSeq);

        var subscriptionId = FindString(pObj, "subscriptionId") ?? FindString(source, "subscriptionId");
        var deliveryKind = FindString(pObj, "deliveryKind");

        // Record projection on snapshot
        if (!string.IsNullOrEmpty(sessionId) &&
            string.Equals(payload?["kind"]?.GetValue<string>(), "snapshot", StringComparison.Ordinal))
        {
            RecordProjection(sessionId, payload?["snapshot"]);
        }

        // Scan deltas for control.phase transitions and live turn activity
        bool turnStarted = false;
        bool turnCompleted = false;
        bool turnCompletedSuccess = false;
        if (payload?["deltas"] is JsonArray deltas)
        {
            foreach (var d in deltas)
            {
                if (d is not JsonObject dObj) continue;
                var op = dObj["op"]?.GetValue<string>();
                if (string.Equals(op, StreamRecoveryOp, StringComparison.Ordinal))
                {
                    EmitStreamRecovery(sessionId, dObj["payload"] as JsonObject ?? dObj);
                    continue;
                }
                if (op is "row.appended" or "row.upserted" && dObj["row"] is JsonObject row)
                {
                    var rowKind = row["kind"]?.GetValue<string>();
                    if (rowKind is "assistantText" or "reasoning" or "toolCall" or "subagent")
                        turnStarted = true;
                    continue;
                }
                if (string.Equals(op, "row.delta", StringComparison.Ordinal))
                {
                    turnStarted = true;
                    continue;
                }
                if (!string.Equals(op, "state.updated", StringComparison.Ordinal))
                    continue;
                if (dObj["patch"]?["control"] is not JsonObject control)
                    continue;

                var phase = control["phase"]?.GetValue<string>();
                var stopState = control["stopState"]?.GetValue<string>();
                var canStop = control["canStop"] is JsonValue csVal && csVal.TryGetValue<bool>(out var cs) ? cs : (bool?)null;
                var sessionEnded = control["sessionEnded"] is JsonValue seVal && seVal.TryGetValue<bool>(out var se) && se;

                if (phase is "running" or "prewarming" or "streaming" or "starting"
                    || canStop == true
                    || string.Equals(stopState, "stoppable", StringComparison.Ordinal))
                {
                    turnStarted = true;
                    _supervisor.MarkBusy();
                }
                else if (phase is "" or "draft")
                {
                    // Unchanged
                }
                else if (phase == "completedSuccess")
                {
                    turnCompleted = true;
                    turnCompletedSuccess = true;
                    _supervisor.MarkIdle();
                }
                else if (phase is "completedError" or "stopped" or "cancelled" or "failed" or "idle"
                    || canStop == false
                    || string.Equals(stopState, "idle", StringComparison.Ordinal)
                    || sessionEnded)
                {
                    turnCompleted = true;
                    _supervisor.MarkIdle();
                }
            }
        }

        // Observe turn metrics
        if (!string.IsNullOrEmpty(sessionId))
        {
            ObserveTurnMetrics(sessionId, payload, turnStarted, turnCompleted);
        }

        EmitSessionFrame(topic, subscriptionId, fromSeq, toSeq, deliveryKind, payload);

        if (turnCompletedSuccess && !string.IsNullOrEmpty(sessionId))
        {
            var title = GetTitle(sessionId) ?? "ZCode";
            _notifications.EmitTaskNotification(
                "turn_completed",
                title,
                "回复已完成",
                sessionId,
                sessionId,
                sessionId);
        }
    }

    /// <summary>
    /// Emit <c>evt.session.streamRecovery</c> for a real retry only: the payload must carry a
    /// positive <c>retryNumber</c>/<c>attempt</c>. A non-retry <c>streamRecovery.updated</c> payload
    /// (e.g. <c>{ "kind": "tool_result" }</c>) is ignored so the banner never shows spuriously.
    /// </summary>
    private void EmitStreamRecovery(string? sessionId, JsonObject payload)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        if (!TryGetPositiveInt(payload["retryNumber"] ?? payload["attempt"], out var attempt)) return;

        var maxRetries = TryGetNonNegativeInt(payload["maxRetries"] ?? payload["maxRetry"], out var max) ? max : 0;
        if (maxRetries < attempt) maxRetries = attempt;
        var message = FindString(payload, "message") ?? FindString(payload, "reason");

        _events.Emit(DomainProtocol.Events.SessionStreamRecovery, w =>
        {
            w.WriteString("sessionId", sessionId);
            w.WriteNumber("attempt", attempt);
            w.WriteNumber("maxRetries", maxRetries);
            if (message is not null) w.WriteString("message", message);
        });
    }

    private static bool TryGetPositiveInt(JsonNode? node, out int value) =>
        TryGetNonNegativeInt(node, out value) && value > 0;

    private static bool TryGetNonNegativeInt(JsonNode? node, out int value)
    {
        value = 0;
        return node is JsonValue jv && jv.TryGetValue(out value) && value >= 0;
    }

    private void ObserveTurnMetrics(string sessionId, JsonNode? payload, bool turnStarted, bool forceComplete)
    {
        TurnMetricsSnapshot? toEmit = null;
        lock (_gate)
        {
            if (!_activeTrackers.TryGetValue(sessionId, out var tracker) && turnStarted)
            {
                var turnId = $"turn_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
                tracker = new TurnMetricsTracker(sessionId, turnId, modelId: null);
                _activeTrackers[sessionId] = tracker;
            }

            if (tracker is not null)
            {
                toEmit = tracker.ObservePayload(payload, forceComplete);
                if (tracker.IsCompleted)
                {
                    _activeTrackers.Remove(sessionId);
                    if (!_turnHistory.TryGetValue(sessionId, out var hist))
                    {
                        hist = [];
                        _turnHistory[sessionId] = hist;
                    }
                    var finalSnap = toEmit ?? tracker.BuildSnapshot();
                    hist.Insert(0, finalSnap);
                    if (hist.Count > TurnMetricsTracker.MaxHistoryPerSession)
                        hist.RemoveRange(TurnMetricsTracker.MaxHistoryPerSession, hist.Count - TurnMetricsTracker.MaxHistoryPerSession);
                    toEmit = finalSnap;
                }
            }
        }

        if (toEmit is not null)
        {
            // Emit flattened TurnMetricsDto properties inside the HostEventBus params envelope.
            _events.Emit(DomainProtocol.Events.SessionTurnMetrics, w => toEmit.WriteJsonProperties(w));
        }
    }

    private void RecordProjection(string sessionId, JsonNode? snapshot)
    {
        if (snapshot is not JsonObject sObj)
            return;

        lock (_gate)
        {
            if (!_projections.TryGetValue(sessionId, out var proj))
            {
                proj = new SessionProjection();
                _projections[sessionId] = proj;
            }

            if (sObj["slashCommands"] is JsonArray sc && sc.Count > 0)
                proj.SlashCommands = (JsonArray)sc.DeepClone();
            if (sObj["plan"] is { } plan)
                proj.Plan = plan.DeepClone();
            if (sObj["backgroundWorks"] is JsonArray bw)
                proj.BackgroundWorks = (JsonArray)bw.DeepClone();
            if (sObj["hookAdmission"] is { } ha)
                proj.HookAdmission = ha.DeepClone();
            if (sObj["mcpAdmission"] is { } ma)
                proj.McpAdmission = ma.DeepClone();
            if (sObj["workspaceHookReview"] is { } hr)
                proj.HookReview = hr.DeepClone();
            else if (sObj["hookReview"] is { } hr2)
                proj.HookReview = hr2.DeepClone();
        }
    }

    private void EmitSessionFrame(
        string topic,
        string? subscriptionId,
        long fromSeq,
        long toSeq,
        string? deliveryKind,
        JsonNode? payload)
    {
        _events.EmitSessionFrame(topic, subscriptionId, fromSeq, toSeq, deliveryKind, payload);
    }

    // --- Exact Transcript Row Normalization (session.rs:1308-1443) ---

    /// <summary>
    /// Transforms raw v4 <c>rowsRange</c> rows into normalized transcript items, enforcing:
    /// <list type="bullet">
    /// <item>Separator rows (<c>turnHeader</c>, <c>timelineMarker</c>, <c>hookInvocation</c>) are dropped.</item>
    /// <item><c>reasoning</c> rows strictly get <c>partId = "{entityId}:reasoning:{rowId}"</c> when <c>entityId</c> is non-empty and <c>rowId &gt; 0</c>, preventing body text from merging into reasoning cards.</item>
    /// <item>Accurate <c>start</c>, <c>count</c>, <c>totalRows</c> calculation.</item>
    /// </list>
    /// </summary>
    public static (JsonArray Items, long Start, long Count, long TotalRows) TransformTranscriptItems(JsonArray? rows)
    {
        var items = new JsonArray();
        long? firstNonSeparatorRowId = null;
        long lastRowId = -1;

        if (rows is not null)
        {
            foreach (var rowNode in rows)
            {
                if (rowNode is not JsonObject row) continue;

                long rowId = CasCommandRunner.TryGetInt64(row["rowId"], out var r) ? r : 0;
                if (rowId > lastRowId) lastRowId = rowId;

                var kind = row["kind"]?.GetValue<string>() ?? string.Empty;
                if (kind is "turnHeader" or "timelineMarker" or "hookInvocation")
                    continue;

                if (!firstNonSeparatorRowId.HasValue)
                    firstNonSeparatorRowId = rowId;

                var rawEntityId = FindString(row, "entityId");
                var entityId = !string.IsNullOrEmpty(rawEntityId) ? rawEntityId : $"row-{rowId}";
                var createdAt = row["createdAt"]?.DeepClone();
                var turnId = FindString(row, "turnId");

                JsonObject? item = kind switch
                {
                    "userInput" => MakeItem(entityId, "user", "text", row["text"]?.GetValue<string>() ?? string.Empty, "complete", createdAt, turnId),
                    "assistantText" => MakeItem(entityId, "assistant", "text", row["text"]?.GetValue<string>() ?? string.Empty, FindString(row, "state") ?? "complete", createdAt, turnId),
                    "reasoning" => MakeReasoningItem(rawEntityId, rowId, row["text"]?.GetValue<string>() ?? string.Empty, FindString(row, "state") ?? "complete", createdAt, turnId),
                    "toolCall" => MakeToolCallItem(
                        FindString(row, "toolCallId") ?? entityId,
                        FindString(row, "inputText") ?? row["text"]?.GetValue<string>() ?? string.Empty,
                        FindString(row, "toolName") ?? string.Empty,
                        FindString(row, "status") ?? "success",
                        createdAt,
                        turnId),
                    "systemNote" => MakeItem(entityId, "system", "system", row["text"]?.GetValue<string>() ?? string.Empty, "complete", createdAt, turnId),
                    "artifact" => MakeItem(entityId, "assistant", "artifact", FindString(row, "displayName") ?? string.Empty, "complete", createdAt, turnId),
                    "subagent" => MakeToolCallItem(
                        entityId,
                        FindString(row, "summaryText") ?? FindString(row, "prompt") ?? string.Empty,
                        FindString(row, "agentName") ?? "subagent",
                        "complete",
                        createdAt,
                        turnId,
                        kindOverride: "subagent"),
                    _ => MaybeMakeErrorItem(entityId, kind, row, createdAt, turnId),
                };

                if (item is not null)
                {
                    items.Add((JsonNode)item);
                }
            }
        }

        long start = firstNonSeparatorRowId ?? 0;
        long count = items.Count;
        long totalRows = Math.Max(lastRowId >= 0 ? lastRowId + 1 : 0, start + count);
        return (items, start, count, totalRows);
    }

    private static JsonObject MakeReasoningItem(
        string? rawEntityId,
        long rowId,
        string text,
        string status,
        JsonNode? createdAt,
        string? turnId)
    {
        string partId;
        if (!string.IsNullOrEmpty(rawEntityId) && rowId > 0)
            partId = $"{rawEntityId}:reasoning:{rowId}";
        else if (!string.IsNullOrEmpty(rawEntityId))
            partId = $"{rawEntityId}:reasoning";
        else
            partId = $"row-{rowId}";

        return MakeItem(partId, "assistant", "reasoning", text, status, createdAt, turnId);
    }

    private static JsonObject MakeItem(
        string partId,
        string role,
        string kind,
        string text,
        string status,
        JsonNode? createdAt,
        string? turnId)
    {
        var obj = new JsonObject
        {
            ["partId"] = partId,
            ["role"] = role,
            ["kind"] = kind,
            ["text"] = text,
            ["status"] = status,
        };
        if (createdAt is not null) obj["createdAt"] = createdAt;
        if (!string.IsNullOrEmpty(turnId)) obj["turnId"] = turnId;
        return obj;
    }

    private static JsonObject MakeToolCallItem(
        string partId,
        string text,
        string toolName,
        string status,
        JsonNode? createdAt,
        string? turnId,
        string kindOverride = "toolCall")
    {
        var obj = MakeItem(partId, "tool", kindOverride, text, status, createdAt, turnId);
        obj["toolName"] = toolName;
        return obj;
    }

    private static JsonObject? MaybeMakeErrorItem(
        string entityId,
        string kind,
        JsonObject row,
        JsonNode? createdAt,
        string? turnId)
    {
        var status = FindString(row, "status");
        bool isError = kind.Contains("error", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "error", StringComparison.OrdinalIgnoreCase);
        if (!isError)
            return null;

        var text = FindString(row, "text")
            ?? FindString(row, "summaryText")
            ?? FindString(row, "displayName")
            ?? FindString(row, "inputText")
            ?? string.Empty;
        return MakeItem(entityId, "system", "error", text, "error", createdAt, turnId);
    }

    internal static string? FindString(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv)
            return null;
        if (!jv.TryGetValue<string>(out var s))
            return null;
        var trimmed = s.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
