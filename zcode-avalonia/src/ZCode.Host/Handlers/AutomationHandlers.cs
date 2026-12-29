using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 4 <c>automation.*</c> RPC handlers and runs the optional 15s local
/// automation scheduler. Mirrors <c>zcode-hostd/src/methods/automation.rs</c> and <c>host.rs</c>.
/// </summary>
public sealed class AutomationHandlers : IAsyncDisposable, IUnattendedInteractionHandler
{
    private static readonly TimeSpan SchedulerTickInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxRunDuration = TimeSpan.FromMinutes(AutomationStore.MaxRunDurationMinutes);

    internal const string UnattendedPromptError = "unattended automation cannot answer interactive prompt";

    private readonly AutomationStore _store;
    private readonly AgentSupervisor _supervisor;
    private readonly ModelHandlers _models;
    private readonly WorkspaceResolver _workspace;
    private readonly IHostEventSink _events;
    private readonly NotificationHandlers _notifications;
    private readonly V4ProtocolTranslator? _translator;
    private readonly CancellationTokenSource _schedulerCts = new();
    private readonly Task? _schedulerTask;
    private int _disposed;

    /// <summary>
    /// Active unattended automation sessions: sessionId → (owning agent, run that started it). A
    /// prompt from one of these fails the run instead of parking for up to two hours.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ActiveRun> _activeRuns = new(StringComparer.Ordinal);

    private readonly record struct ActiveRun(
        IAgentClient Agent,
        ClaimedAutomationRun Run,
        TaskCompletionSource<string> SettledTcs);

    public AutomationHandlers(
        AutomationStore store,
        AgentSupervisor supervisor,
        ModelHandlers models,
        WorkspaceResolver workspace,
        IHostEventSink events,
        NotificationHandlers notifications,
        bool enableScheduler = false,
        V4ProtocolTranslator? translator = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));
        _models = models ?? throw new ArgumentNullException(nameof(models));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _translator = translator;

        // Register before the scheduler can claim anything so no prompt can slip through unhandled.
        _translator?.SetUnattendedInteractionHandler(this);

        if (enableScheduler)
        {
            try { _store.RecoverStaleRuns(); } catch { }
            _schedulerTask = Task.Run(SchedulerLoopAsync);
        }
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.AutomationList, HandleList);
        dispatcher.Register(DomainProtocol.Methods.AutomationCreate, HandleCreate);
        dispatcher.Register(DomainProtocol.Methods.AutomationUpdate, HandleUpdate);
        dispatcher.Register(DomainProtocol.Methods.AutomationDelete, HandleDelete);
        dispatcher.Register(DomainProtocol.Methods.AutomationPause, HandlePause);
        dispatcher.Register(DomainProtocol.Methods.AutomationResume, HandleResume);
        dispatcher.Register(DomainProtocol.Methods.AutomationRestart, HandleRestart);
        dispatcher.Register(DomainProtocol.Methods.AutomationRunNow, HandleRunNow);
        dispatcher.Register(DomainProtocol.Methods.AutomationRuns, HandleRuns);
        dispatcher.Register(DomainProtocol.Methods.AutomationDeleteRun, HandleDeleteRun);
    }

    private ValueTask<byte[]> HandleList(JsonElement? p, CancellationToken ct)
    {
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath");
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject
        {
            ["automations"] = _store.List(ws),
        }));
    }

    private ValueTask<byte[]> HandleCreate(JsonElement? p, CancellationToken ct)
    {
        var created = _store.Create(p, _workspace.LaunchWorkspace);
        var id = created["automationId"]!.GetValue<string>();
        EmitUpdated(id, "created");
        _events.EmitTaskIndex();
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["automation"] = created }));
    }

    private ValueTask<byte[]> HandleUpdate(JsonElement? p, CancellationToken ct)
    {
        var updated = _store.Update(p);
        var id = updated["automationId"]!.GetValue<string>();
        EmitUpdated(id, "updated");
        _events.EmitTaskIndex();
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["automation"] = updated }));
    }

    private ValueTask<byte[]> HandleDelete(JsonElement? p, CancellationToken ct)
    {
        var id = HostDatabase.GetTrimmedString(p, "automationId")
            ?? throw HostRpcException.InvalidParams("automationId is required");
        bool deleted = _store.Delete(id);
        if (deleted)
        {
            EmitUpdated(id, "deleted");
            _events.EmitTaskIndex();
        }
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject
        {
            ["automationId"] = id,
            ["deleted"] = deleted,
        }));
    }

    private ValueTask<byte[]> HandlePause(JsonElement? p, CancellationToken ct)
    {
        var id = HostDatabase.GetTrimmedString(p, "automationId")
            ?? throw HostRpcException.InvalidParams("automationId is required");
        var updated = _store.Pause(id);
        EmitUpdated(id, "paused");
        _events.EmitTaskIndex();
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["automation"] = updated }));
    }

    private ValueTask<byte[]> HandleResume(JsonElement? p, CancellationToken ct)
    {
        var id = HostDatabase.GetTrimmedString(p, "automationId")
            ?? throw HostRpcException.InvalidParams("automationId is required");
        var updated = _store.Resume(id);
        EmitUpdated(id, "resumed");
        _events.EmitTaskIndex();
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["automation"] = updated }));
    }

    private ValueTask<byte[]> HandleRestart(JsonElement? p, CancellationToken ct)
    {
        var id = HostDatabase.GetTrimmedString(p, "automationId")
            ?? throw HostRpcException.InvalidParams("automationId is required");
        var updated = _store.Restart(id);
        EmitUpdated(id, "restarted");
        _events.EmitTaskIndex();
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject { ["automation"] = updated }));
    }

    private async ValueTask<byte[]> HandleRunNow(JsonElement? p, CancellationToken ct)
    {
        var id = HostDatabase.GetTrimmedString(p, "automationId")
            ?? throw HostRpcException.InvalidParams("automationId is required");
        var claimed = _store.ClaimManualRun(id);
        if (claimed is null)
        {
            return ModelHandlers.SerializeNode(new JsonObject
            {
                ["status"] = "duplicate",
                ["automationId"] = id,
            });
        }

        var ws = !string.IsNullOrWhiteSpace(claimed.WorkspacePath) ? claimed.WorkspacePath : _workspace.LaunchWorkspace;
        IAgentClient agent;
        try
        {
            agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _store.AbandonRun(claimed, ex.Message);
            EmitUpdated(id, "dispatch_failed");
            throw new HostRpcException(HostErrorCodes.AutomationError, ex.Message, "automation.agent-unavailable");
        }

        EmitUpdated(id, "run");
        _ = Task.Run(() => DispatchRunAsync(agent, claimed));

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["status"] = "queued",
            ["automationId"] = id,
            ["runId"] = claimed.RunId,
        });
    }

    private ValueTask<byte[]> HandleRuns(JsonElement? p, CancellationToken ct)
    {
        var id = HostDatabase.GetTrimmedString(p, "automationId")
            ?? throw HostRpcException.InvalidParams("automationId is required");
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject
        {
            ["automationId"] = id,
            ["runs"] = _store.ListRuns(id),
        }));
    }

    private ValueTask<byte[]> HandleDeleteRun(JsonElement? p, CancellationToken ct)
    {
        var runId = HostDatabase.GetTrimmedString(p, "runId")
            ?? throw HostRpcException.InvalidParams("runId is required");
        _store.DeleteRun(runId);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject
        {
            ["runId"] = runId,
            ["deleted"] = true,
        }));
    }

    private async Task DispatchRunAsync(IAgentClient agent, ClaimedAutomationRun run)
    {
        string? sessionId = null;
        string outcome = "failed";
        string? error = null;

        // Settled by whichever comes first: the terminal control phase, agent exit, a human-only
        // prompt we cannot answer, or the max-run timeout.
        var settledTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotif(AgentNotification notif)
        {
            if (notif.Method == "agent/exited")
            {
                settledTcs.TrySetResult("stopped");
                return;
            }
            if (notif.Method != "v4/conversation/frame" || notif.Params is not JsonObject pObj)
                return;

            var topic = pObj["topic"]?.GetValue<string>();
            if (!string.Equals(topic, $"conversation/{sessionId}", StringComparison.Ordinal))
                return;
            var source = pObj["frame"] as JsonObject ?? pObj;
            var payload = source["payload"] ?? source;
            if (payload?["deltas"] is not JsonArray deltas)
                return;

            foreach (var d in deltas)
            {
                if (d is not JsonObject dObj) continue;
                if (!string.Equals(dObj["op"]?.GetValue<string>(), "state.updated", StringComparison.Ordinal))
                    continue;
                var phase = dObj["patch"]?["control"]?["phase"]?.GetValue<string>();
                if (phase is null or "" or "draft" or "running") continue;
                settledTcs.TrySetResult(phase == "completedSuccess" ? "succeeded" : "failed");
            }
        }

        try
        {
            var ws = !string.IsNullOrWhiteSpace(run.WorkspacePath) ? run.WorkspacePath : _workspace.LaunchWorkspace;
            var modelSel = run.ModelSelection is not null
                ? (JsonObject)run.ModelSelection.DeepClone()
                : _models.DefaultModelSelection(agent);

            var config = new JsonObject();
            if (!string.IsNullOrWhiteSpace(run.Mode)) config["mode"] = run.Mode;
            if (modelSel is not null) config["modelSelection"] = modelSel.DeepClone();

            var createEnv = CasCommandRunner.BuildEnvelope(agent, null, "createSession", new JsonObject
            {
                ["workspaceId"] = ws,
                ["config"] = config,
            }, ws);
            var createAck = await CasCommandRunner.SendWithRetryAsync(agent, createEnv, _schedulerCts.Token).ConfigureAwait(false);
            sessionId = V4ProtocolTranslator.FindString(createAck?["result"] as JsonObject, "sessionId");
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new InvalidOperationException("createSession ACK missing sessionId");

            // Register the session as unattended before any prompt can be raised for it.
            _activeRuns[sessionId] = new ActiveRun(agent, run, settledTcs);

            agent.NotificationReceived += OnNotif;
            try
            {
                await agent.SubscribeAsync($"conversation/{sessionId}", null, _schedulerCts.Token).ConfigureAwait(false);

                var sendPayload = new JsonObject { ["text"] = run.Prompt };
                if (modelSel is not null) sendPayload["modelSelection"] = modelSel.DeepClone();
                var sendEnv = CasCommandRunner.BuildEnvelope(agent, sessionId, "sendText", sendPayload, ws);
                await CasCommandRunner.SendWithRetryAsync(agent, sendEnv, _schedulerCts.Token).ConfigureAwait(false);

                _store.MarkRunDispatched(run, sessionId);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_schedulerCts.Token);
                timeoutCts.CancelAfter(MaxRunDuration);
                outcome = await settledTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            finally
            {
                agent.NotificationReceived -= OnNotif;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            if (sessionId is null)
            {
                _store.AbandonRun(run, ex.Message);
                EmitUpdated(run.AutomationId, "dispatch_failed");
                return;
            }
            outcome = "failed";
        }
        finally
        {
            if (sessionId is not null)
                _activeRuns.TryRemove(sessionId, out _);
        }

        // A run stopped by an interactive prompt already failed through FailRun; avoid overwriting it.
        if (string.Equals(outcome, "unattended_prompt", StringComparison.Ordinal))
        {
            EmitUpdated(run.AutomationId, "finished");
            return;
        }

        _store.CompleteRun(run.AutomationId, run.RunId, outcome, error);
        EmitUpdated(run.AutomationId, "finished");
        if (!string.IsNullOrWhiteSpace(sessionId))
            _events.EmitTaskIndex(sessionId);
        if (outcome == "succeeded")
        {
            _notifications.EmitTaskNotification(
                "automation_completed",
                run.Title,
                "定时自动化任务已完成",
                sessionId,
                sessionId,
                run.RunId);
        }
    }

    // ── Unattended interaction guard (IUnattendedInteractionHandler) ────────────────────────────

    /// <inheritdoc />
    public bool Handles(IAgentClient agent, string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId)
        && _activeRuns.TryGetValue(sessionId, out var active)
        && ReferenceEquals(active.Agent, agent);

    /// <inheritdoc />
    public void OnInteractivePrompt(IAgentClient agent, string? sessionId, string interactionId, string kind)
    {
        if (!Handles(agent, sessionId))
            return;

        // Handles() proved the key exists; a concurrent removal between the two lookups simply means
        // the run is already finishing, so there is nothing to fail.
        if (!_activeRuns.TryGetValue(sessionId!, out var active))
            return;

        // Fail the run (release the claim + bounded history) immediately so the scheduler can retry
        // on its own cadence instead of holding the automation "running" until the 2h timeout.
        try
        {
            _store.FailRun(active.Run.AutomationId, active.Run.RunId,
                $"{UnattendedPromptError} (kind={kind})");
        }
        catch
        {
            // Best-effort: the timeout path still bounds the run.
        }

        _activeRuns.TryRemove(sessionId!, out _);
        // Unblock RunAutomationAsync immediately so it never hangs up to MaxRunDuration (2h).
        active.SettledTcs.TrySetResult("unattended_prompt");

        // Cancel the pending interaction so the agent stops waiting on it, then tell the run to stop.
        _ = Task.Run(async () =>
        {
            try
            {
                var payload = new JsonObject { ["interactionId"] = interactionId };
                var ws = active.Run.WorkspacePath;
                if (string.IsNullOrWhiteSpace(ws)) ws = _workspace.LaunchWorkspace;
                var env = CasCommandRunner.BuildEnvelope(agent, sessionId, "resolveInteraction", payload, ws);
                await CasCommandRunner.SendWithRetryAsync(agent, env, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // The agent may already have exited; nothing else to do.
            }
        });

        EmitUpdated(active.Run.AutomationId, "unattended_prompt");
    }

    private async Task SchedulerLoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(SchedulerTickInterval);
            while (await timer.WaitForNextTickAsync(_schedulerCts.Token).ConfigureAwait(false))
            {
                List<ClaimedAutomationRun> due;
                try { due = _store.ClaimDueRuns(); }
                catch { continue; }

                foreach (var run in due)
                {
                    var ws = !string.IsNullOrWhiteSpace(run.WorkspacePath) ? run.WorkspacePath : _workspace.LaunchWorkspace;
                    try
                    {
                        var agent = await _supervisor.EnsureAsync(ws, _schedulerCts.Token).ConfigureAwait(false);
                        EmitUpdated(run.AutomationId, "run");
                        _ = Task.Run(() => DispatchRunAsync(agent, run));
                    }
                    catch (Exception ex)
                    {
                        _store.AbandonRun(run, ex.Message);
                        EmitUpdated(run.AutomationId, "dispatch_failed");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private void EmitUpdated(string automationId, string reason) =>
        _events.Emit(DomainProtocol.Events.AutomationUpdated, w =>
        {
            w.WriteString("automationId", automationId);
            w.WriteString("reason", reason);
        });

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _schedulerCts.Cancel();
        if (_schedulerTask is not null)
        {
            try { await _schedulerTask.ConfigureAwait(false); } catch { }
        }
        _schedulerCts.Dispose();
    }
}
