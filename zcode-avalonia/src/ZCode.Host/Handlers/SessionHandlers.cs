using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers all Phase 3 <c>session.*</c> and <c>interaction.*</c> RPC handlers.
/// Mirrors <c>zcode-hostd/src/methods/session.rs</c> and <c>workflows.rs::session_workflow_*</c>.
/// </summary>
public sealed class SessionHandlers
{
    private static readonly TimeSpan CompactTimeout = TimeSpan.FromSeconds(330);

    private readonly AgentSupervisor _supervisor;
    private readonly V4ProtocolTranslator _translator;
    private readonly ModelHandlers _models;
    private readonly HostDatabase _db;
    private readonly WorkspaceResolver _workspace;
    private readonly IHostEventSink _events;

    public SessionHandlers(
        AgentSupervisor supervisor,
        V4ProtocolTranslator translator,
        ModelHandlers models,
        HostDatabase db,
        WorkspaceResolver workspace,
        IHostEventSink events)
    {
        _supervisor = supervisor;
        _translator = translator;
        _models = models;
        _db = db;
        _workspace = workspace;
        _events = events;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.SessionCreate, HandleCreate);
        dispatcher.Register(DomainProtocol.Methods.SessionList, HandleList);
        dispatcher.Register(DomainProtocol.Methods.SessionSubscribe, HandleSubscribe);
        dispatcher.Register(DomainProtocol.Methods.SessionUnsubscribe, HandleUnsubscribe);
        dispatcher.Register(DomainProtocol.Methods.SessionRowsRange, HandleRowsRange);
        dispatcher.Register(DomainProtocol.Methods.SessionTurnMetrics, HandleTurnMetrics);
        dispatcher.Register(DomainProtocol.Methods.SessionSend, HandleSend);
        dispatcher.Register(DomainProtocol.Methods.SessionInterrupt, HandleInterrupt);
        dispatcher.Register(DomainProtocol.Methods.SessionClose, HandleClose);
        dispatcher.Register(DomainProtocol.Methods.SessionSet, HandleSet);
        dispatcher.Register(DomainProtocol.Methods.SessionResync, HandleResync);
        dispatcher.Register(DomainProtocol.Methods.SessionContextComposition, HandleContextComposition);
        dispatcher.Register(DomainProtocol.Methods.SessionCompact, HandleCompact);
        dispatcher.Register(DomainProtocol.Methods.SessionPlans, HandlePlans);
        dispatcher.Register(DomainProtocol.Methods.SessionBackgroundBashOutput, HandleBackgroundBashOutput);
        dispatcher.Register(DomainProtocol.Methods.SessionCancelBackgroundTask, HandleCancelBackgroundTask);
        dispatcher.Register(DomainProtocol.Methods.SessionFileChanges, HandleFileChanges);
        dispatcher.Register(DomainProtocol.Methods.SessionRewindPreview, HandleRewindPreview);
        dispatcher.Register(DomainProtocol.Methods.SessionRewind, HandleRewind);
        dispatcher.Register(DomainProtocol.Methods.SessionFork, HandleFork);
        dispatcher.Register(DomainProtocol.Methods.SessionWorkflowRuns, HandleWorkflowRuns);
        dispatcher.Register(DomainProtocol.Methods.SessionWorkflowRunEvents, HandleWorkflowRunEvents);
        dispatcher.Register(DomainProtocol.Methods.SessionWorkflowRunArtifacts, HandleWorkflowRunArtifacts);
        dispatcher.Register(DomainProtocol.Methods.SessionWorkflowRunArtifactRead, HandleWorkflowRunArtifactRead);
        dispatcher.Register(DomainProtocol.Methods.SessionWorkflowRunNodeResult, HandleWorkflowRunNodeResult);
        dispatcher.Register(DomainProtocol.Methods.InteractionResolve, HandleInteractionResolve);
        dispatcher.Register(DomainProtocol.Methods.InteractionCancel, HandleInteractionCancel);
    }

    private async ValueTask<byte[]> HandleCreate(JsonElement? p, CancellationToken ct)
    {
        var draftId = HostDatabase.GetTrimmedString(p, "draftSessionId")
            ?? HostDatabase.GetTrimmedString(p, "sessionId");
        var title = HostDatabase.GetTrimmedString(p, "title") ?? string.Empty;
        var mode = HostDatabase.GetTrimmedString(p, "mode") ?? "build";
        var projectId = HostDatabase.GetTrimmedString(p, "projectId");

        string ws;
        if (draftId is not null && _workspace.TryGetBoundSession(draftId, out var existingBinding) && existingBinding is not null)
        {
            ws = _workspace.ResolveForSession(draftId, p, bindIfUnbound: false);
            projectId ??= existingBinding.ProjectId;
        }
        else
        {
            ws = _workspace.Resolve(p);
        }

        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        await _models.EnsureAgentRegistryFreshAsync(agent, "create-session", ct).ConfigureAwait(false);

        JsonObject config = ParseObjectProperty(p, "config") ?? new JsonObject();
        var explicitModelSel = ParseObjectProperty(p, "modelSelection");
        if (explicitModelSel is not null)
        {
            config["modelSelection"] = explicitModelSel;
        }
        else if (config["modelSelection"] is null)
        {
            var defSel = _models.DefaultModelSelection(agent);
            if (defSel is not null)
                config["modelSelection"] = defSel;
        }

        if (HostDatabase.GetTrimmedString(p, "mode") is { } reqMode)
            config["mode"] = reqMode;

        var payload = new JsonObject
        {
            ["workspaceId"] = ws,
            ["config"] = config,
        };
        if (draftId is not null)
            payload["sessionId"] = draftId;
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("firstInput", out var firstInput) && firstInput.ValueKind != JsonValueKind.Null)
        {
            payload["firstInput"] = JsonNode.Parse(firstInput.GetRawText());
        }

        var env = CasCommandRunner.BuildEnvelope(agent, null, "createSession", payload, ws);
        var ack = await CasCommandRunner.SendWithRetryAsync(agent, env, ct).ConfigureAwait(false);

        var sessionId = V4ProtocolTranslator.FindString(ack?["result"] as JsonObject, "sessionId") ?? draftId;
        if (string.IsNullOrWhiteSpace(sessionId))
            throw HostRpcException.InternalError("createSession ACK missing result.sessionId");

        string modelDisplay = string.Empty;
        if (config["modelSelection"] is JsonObject selObj)
        {
            _translator.SetSessionModel(sessionId, selObj);
            var pid = V4ProtocolTranslator.FindString(selObj, "providerId");
            var mid = V4ProtocolTranslator.FindString(selObj, "modelId");
            if (!string.IsNullOrWhiteSpace(pid) && !string.IsNullOrWhiteSpace(mid))
                modelDisplay = $"{pid}/{mid}";
        }

        var upsertObj = new JsonObject
        {
            ["taskId"] = sessionId,
            ["title"] = title,
            ["workspacePath"] = ws,
            ["mode"] = mode,
        };
        if (projectId is not null)
            upsertObj["projectId"] = projectId;
        using (var upsertDoc = JsonDocument.Parse(upsertObj.ToJsonString()))
        {
            _db.UpsertTask(upsertDoc.RootElement);
        }

        _workspace.BindSession(sessionId, ws, projectId);
        _workspace.BindSession(sessionId, ws, projectId);
        _events.EmitTaskIndex(sessionId);

        var result = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["workspacePath"] = ws,
            ["model"] = modelDisplay,
            ["mode"] = mode,
            ["title"] = title,
            ["ack"] = ack?.DeepClone(),
        };
        return ModelHandlers.SerializeNode(result);
    }

    private async ValueTask<byte[]> HandleList(JsonElement? p, CancellationToken ct)
    {
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var res = await agent.RequestAsync("session/list", new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
        }, ct: ct).ConfigureAwait(false);

        JsonNode sessions = res is JsonArray
            ? res.DeepClone()
            : (res?["sessions"] ?? res?["result"]?["sessions"])?.DeepClone() ?? new JsonArray();

        var result = new JsonObject
        {
            ["sessions"] = sessions,
            ["workspacePath"] = ws,
        };
        return ModelHandlers.SerializeNode(result);
    }

    private async ValueTask<byte[]> HandleSubscribe(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId");
        var topic = HostDatabase.GetTrimmedString(p, "topic")
            ?? (sessionId is not null ? $"conversation/{sessionId}" : null)
            ?? throw HostRpcException.InvalidParams("sessionId or topic is required");

        var ws = sessionId is not null
            ? _workspace.ResolveForSession(sessionId, p)
            : _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var extra = new JsonObject();
        var sinceObj = ParseObjectProperty(p, "since");
        if (sinceObj is not null)
            extra["base"] = sinceObj;

        var visibility = HostDatabase.GetTrimmedString(p, "visibility");
        if (visibility is not null)
        {
            extra["visibility"] = visibility is "background" or "bg" ? "background" : "foreground";
        }

        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("additionalDirectories", out var addDirs) && addDirs.ValueKind == JsonValueKind.Array)
        {
            extra["additionalDirectories"] = JsonNode.Parse(addDirs.GetRawText());
        }

        var ack = await agent.SubscribeAsync(topic, extra, ct).ConfigureAwait(false);
        var agentSubId = V4ProtocolTranslator.FindString(ack as JsonObject, "subscriptionId");
        var hostSubId = agentSubId ?? _translator.NextHostSubscriptionId();

        _translator.AddSubscription(new SubscriptionRecord
        {
            HostSubscriptionId = hostSubId,
            Topic = topic,
            SessionId = sessionId,
            WorkspacePath = ws,
            AgentSubscriptionId = agentSubId,
        });

        var result = new JsonObject
        {
            ["subscriptionId"] = hostSubId,
            ["mode"] = V4ProtocolTranslator.FindString(ack as JsonObject, "mode") ?? "snapshot",
            ["logEpoch"] = ack?["logEpoch"]?.DeepClone(),
            ["topic"] = topic,
            ["ack"] = ack?.DeepClone(),
        };
        return ModelHandlers.SerializeNode(result);
    }

    private async ValueTask<byte[]> HandleUnsubscribe(JsonElement? p, CancellationToken ct)
    {
        var subId = HostDatabase.GetTrimmedString(p, "subscriptionId");
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId");
        var removed = _translator.RemoveSubscription(subId, sessionId);
        if (removed is null)
        {
            return ModelHandlers.SerializeNode(new JsonObject
            {
                ["unsubscribed"] = false,
                ["reason"] = "not-found",
            });
        }

        var agent = _supervisor.Current(removed.WorkspacePath);
        if (agent is not null && !string.IsNullOrWhiteSpace(removed.AgentSubscriptionId))
        {
            await agent.UnsubscribeAsync(removed.Topic, removed.AgentSubscriptionId, ct).ConfigureAwait(false);
        }

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["unsubscribed"] = true,
            ["topic"] = removed.Topic,
        });
    }

    private async ValueTask<byte[]> HandleRowsRange(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        long limit = Math.Clamp(HostDatabase.GetInt64(p, "limit") ?? 200, 1, 300);
        long? beforeRowId = HostDatabase.GetInt64(p, "beforeRowId");
        if (!beforeRowId.HasValue && p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("rowsRange", out var rr) && rr.ValueKind == JsonValueKind.Object)
        {
            beforeRowId = HostDatabase.GetInt64(rr, "start") ?? HostDatabase.GetInt64(rr, "end");
        }

        var req = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["limit"] = limit,
            ["clientMode"] = "desktop-continuous",
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
        };
        if (beforeRowId.HasValue && beforeRowId.Value >= 0)
            req["beforeRowId"] = beforeRowId.Value;

        var res = await agent.RequestAsync("v4/conversation/rowsRange", req, ct: ct).ConfigureAwait(false);
        var rows = res?["rows"] as JsonArray;
        var (items, start, count, totalRows) = V4ProtocolTranslator.TransformTranscriptItems(rows);

        // Strictly honor agent's hasMore flag (never guess locally)
        bool hasMoreBefore = res?["hasMore"] is JsonValue hm && hm.TryGetValue<bool>(out var b) && b;

        var result = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["items"] = items,
            ["rowsRange"] = new JsonObject
            {
                ["start"] = start,
                ["count"] = count,
            },
            ["totalRows"] = totalRows,
            ["hasMoreBefore"] = hasMoreBefore,
            ["atSeq"] = res?["atSeq"]?.DeepClone(),
            ["atRevision"] = res?["atRevision"]?.DeepClone(),
            ["atLogEpoch"] = res?["atLogEpoch"]?.DeepClone(),
        };
        return ModelHandlers.SerializeNode(result);
    }

    private ValueTask<byte[]> HandleTurnMetrics(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId");
        var turnId = HostDatabase.GetTrimmedString(p, "turnId");
        var (active, latest, turns) = _translator.QueryTurnMetrics(sessionId, turnId);

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            if (sessionId is not null) w.WriteString("sessionId", sessionId);
            else w.WriteNull("sessionId");

            w.WritePropertyName("active");
            if (active is not null) active.WriteJson(w);
            else w.WriteNullValue();

            w.WritePropertyName("latest");
            if (latest is not null) latest.WriteJson(w);
            else w.WriteNullValue();

            w.WritePropertyName("turns");
            w.WriteStartArray();
            foreach (var t in turns)
                t.WriteJson(w);
            w.WriteEndArray();
            w.WriteEndObject();
        }

        return ValueTask.FromResult(ms.ToArray());
    }

    private async ValueTask<byte[]> HandleSend(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        if (!p.HasValue || p.Value.ValueKind != JsonValueKind.Object ||
            !p.Value.TryGetProperty("text", out var textProp) || textProp.ValueKind != JsonValueKind.String)
            throw HostRpcException.InvalidParams("text (string) is required");

        var text = textProp.GetString()!;
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        await _models.EnsureAgentRegistryFreshAsync(agent, "send-text", ct).ConfigureAwait(false);

        var payload = new JsonObject
        {
            ["text"] = text,
        };

        string[] forwardedKeys = ["attachments", "requestedDelivery", "modelSelection", "mode", "planEnabled", "conversationQuotes"];
        foreach (var key in forwardedKeys)
        {
            if (p.Value.TryGetProperty(key, out var prop) && prop.ValueKind != JsonValueKind.Null)
            {
                payload[key] = JsonNode.Parse(prop.GetRawText());
            }
        }

        // Model fallback: per-session session_models first, then default_model_selection
        if (payload["modelSelection"] is null)
        {
            var sessionModel = _translator.GetSessionModel(sessionId) ?? _models.DefaultModelSelection(agent);
            if (sessionModel is not null)
                payload["modelSelection"] = sessionModel;
        }

        var env = CasCommandRunner.BuildEnvelope(agent, sessionId, "sendText", payload, ws);
        var ack = await CasCommandRunner.SendWithRetryAsync(agent, env, ct).ConfigureAwait(false);

        var turnId = V4ProtocolTranslator.FindString(ack?["result"]?["input"] as JsonObject, "inputId")
            ?? V4ProtocolTranslator.FindString(ack?["result"] as JsonObject, "inputId")
            ?? V4ProtocolTranslator.FindString(ack as JsonObject, "commandId")
            ?? CasCommandRunner.FreshCommandId();

        var userPartId = V4ProtocolTranslator.FindString(ack?["result"]?["input"] as JsonObject, "messageId")
            ?? V4ProtocolTranslator.FindString(ack?["result"] as JsonObject, "messageId");

        string? displayModel = null;
        if (payload["modelSelection"] is JsonObject msObj)
        {
            var pid = V4ProtocolTranslator.FindString(msObj, "providerId");
            var mid = V4ProtocolTranslator.FindString(msObj, "modelId");
            if (!string.IsNullOrWhiteSpace(mid))
                displayModel = !string.IsNullOrWhiteSpace(pid) ? $"{pid}/{mid}" : mid;
        }

        _translator.ArmTurnTracker(sessionId, turnId, displayModel);

        // If a draft title was deferred before the first turn, apply it asynchronously with backoff.
        var pendingTitle = _translator.TakePendingTitle(sessionId);
        if (!string.IsNullOrWhiteSpace(pendingTitle))
        {
            _ = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    await Task.Delay(600 * (attempt + 1), CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        var renameEnv = CasCommandRunner.BuildEnvelope(
                            agent, sessionId, "renameSession", new JsonObject { ["title"] = pendingTitle }, ws);
                        await CasCommandRunner.SendWithRetryAsync(agent, renameEnv, CancellationToken.None)
                            .ConfigureAwait(false);
                        _translator.SetTitle(sessionId, pendingTitle);
                        _events.Emit(DomainProtocol.Events.SessionTitle, w =>
                        {
                            w.WriteString("sessionId", sessionId);
                            w.WriteString("title", pendingTitle);
                        });
                        return;
                    }
                    catch
                    {
                        // Retry on next backoff step.
                    }
                }
            });
        }

        var result = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["turnId"] = turnId,
            ["accepted"] = true,
            ["userPartId"] = userPartId is null ? null : JsonValue.Create(userPartId),
            ["ack"] = ack?.DeepClone(),
        };
        return ModelHandlers.SerializeNode(result);
    }

    private async ValueTask<byte[]> HandleInterrupt(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var payload = new JsonObject();
        var fgExecId = HostDatabase.GetTrimmedString(p, "expectedForegroundExecutionId");
        if (fgExecId is not null)
            payload["expectedForegroundExecutionId"] = fgExecId;

        var env = CasCommandRunner.BuildEnvelope(agent, sessionId, "stop", payload, ws);
        var ack = await CasCommandRunner.SendWithRetryAsync(agent, env, ct).ConfigureAwait(false);

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["sessionId"] = sessionId,
            ["stopped"] = true,
            ["ack"] = ack?.DeepClone(),
        });
    }

    private async ValueTask<byte[]> HandleClose(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");

        string? boundWs = _workspace.TryGetBoundSession(sessionId, out var binding) ? binding?.WorkspacePath : null;
        bool closed = false;
        var agent = boundWs is not null ? _supervisor.Current(boundWs) : _supervisor.Current();
        if (agent is not null)
        {
            try
            {
                await agent.RequestAsync("session/close", new JsonObject { ["sessionId"] = sessionId }, ct: ct)
                    .ConfigureAwait(false);
                closed = true;
            }
            catch (Exception ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                closed = false;
            }
        }

        _translator.RemoveSessionState(sessionId);

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["sessionId"] = sessionId,
            ["closed"] = closed,
        });
    }

    private async ValueTask<byte[]> HandleSet(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var ws = _workspace.ResolveForSession(sessionId, p);

        var title = HostDatabase.GetTrimmedString(p, "title");
        var providerId = HostDatabase.GetTrimmedString(p, "providerId") ?? HostDatabase.GetTrimmedString(p, "provider");
        var modelId = HostDatabase.GetTrimmedString(p, "modelId") ?? HostDatabase.GetTrimmedString(p, "model");
        var thought = HostDatabase.GetTrimmedString(p, "thoughtLevel") ?? HostDatabase.GetTrimmedString(p, "thought");
        var mode = HostDatabase.GetTrimmedString(p, "mode");
        long baseRevision = HostDatabase.GetInt64(p, "baseRevision") ?? 0;

        if (title is null && (providerId is null || modelId is null) && mode is null)
            throw HostRpcException.InvalidParams("at least one of title, providerId+modelId, or mode is required");

        if (title is not null)
        {
            var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
            JsonNode? ack;
            try
            {
                var env = CasCommandRunner.BuildEnvelope(agent, sessionId, "renameSession", new JsonObject { ["title"] = title }, ws);
                ack = await CasCommandRunner.SendWithRetryAsync(agent, env, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                // Draft session rename fallback: persist in hostdb + defer agent rename until first send.
                _translator.SetPendingTitle(sessionId, title);
                var mutObj = new JsonObject
                {
                    ["taskId"] = sessionId,
                    ["workspacePath"] = ws,
                    ["title"] = title,
                };
                using (var doc = JsonDocument.Parse(mutObj.ToJsonString()))
                {
                    _db.MutateTask("renameTask", doc.RootElement);
                }
                _events.EmitTaskIndex(sessionId);
                ack = new JsonObject
                {
                    ["status"] = "deferred",
                    ["reason"] = "draft-session",
                };
            }

            _translator.SetTitle(sessionId, title);
            _events.Emit(DomainProtocol.Events.SessionTitle, w =>
            {
                w.WriteString("sessionId", sessionId);
                w.WriteString("title", title);
            });

            if (mode is null && modelId is null)
            {
                return ModelHandlers.SerializeNode(new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["title"] = title,
                    ["ack"] = ack?.DeepClone(),
                });
            }
        }

        if (providerId is not null && modelId is not null)
        {
            var modelRes = await _models.SwitchSessionModelAsync(sessionId, providerId, modelId, thought, baseRevision, ws, ct)
                .ConfigureAwait(false);
            return ModelHandlers.SerializeNode(modelRes);
        }

        // Mode path
        var modeAgent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var modeEnv = CasCommandRunner.BuildEnvelope(
            modeAgent, sessionId, "switchCollaborationMode", new JsonObject { ["mode"] = mode! }, ws);
        var modeAck = await CasCommandRunner.SendCasAsync(modeAgent, modeEnv, baseRevision, ct).ConfigureAwait(false);

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["sessionId"] = sessionId,
            ["ack"] = modeAck?.DeepClone(),
        });
    }

    private async ValueTask<byte[]> HandleResync(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var subId = HostDatabase.GetTrimmedString(p, "subscriptionId");
        var sub = _translator.FindSubscription(subId, sessionId)
            ?? throw HostRpcException.InvalidParams($"no active subscription for session '{sessionId}'");

        var explicitWs = _workspace.ResolveExplicitWorkspace(p);
        if (explicitWs is not null && !ZCodePaths.SamePath(sub.WorkspacePath, explicitWs))
        {
            throw HostRpcException.InvalidParams(
                $"session.workspace-conflict: session '{sessionId}' is bound to '{sub.WorkspacePath}', not '{explicitWs}'. Please re-select the project.");
        }

        var agent = await _supervisor.EnsureAsync(sub.WorkspacePath, ct).ConfigureAwait(false);
        var baseObj = ParseObjectProperty(p, "base");
        if (baseObj is null)
        {
            baseObj = new JsonObject();
            var logEpoch = HostDatabase.GetTrimmedString(p, "logEpoch");
            if (logEpoch is not null) baseObj["logEpoch"] = logEpoch;
            var seq = HostDatabase.GetInt64(p, "seq");
            var fromSeq = HostDatabase.GetInt64(p, "fromSeq");
            if (seq.HasValue) baseObj["seq"] = seq.Value;
            else if (fromSeq.HasValue) baseObj["seq"] = Math.Max(0, fromSeq.Value - 1);
        }

        var req = new JsonObject
        {
            ["subscriptionId"] = sub.AgentSubscriptionId ?? sub.HostSubscriptionId,
            ["base"] = baseObj,
            ["topic"] = sub.Topic,
            ["connectionId"] = agent.ConnectionId,
        };
        if (HostDatabase.GetBool(p, "forceSnapshot") is { } forceSnap)
            req["forceSnapshot"] = forceSnap;

        var ack = await agent.RequestAsync("v4/conversation/resync", req, ct: ct).ConfigureAwait(false);

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["sessionId"] = sessionId,
            ["subscriptionId"] = sub.HostSubscriptionId,
            ["mode"] = V4ProtocolTranslator.FindString(ack as JsonObject, "mode") ?? "resume",
            ["logEpoch"] = ack?["logEpoch"]?.DeepClone(),
            ["ack"] = ack?.DeepClone(),
        });
    }

    private async ValueTask<byte[]> HandleContextComposition(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var req = new JsonObject { ["sessionId"] = sessionId };
        var modelSel = ParseObjectProperty(p, "modelSelection");
        if (modelSel is not null) req["modelSelection"] = modelSel;

        var res = await agent.RequestAsync("v4/conversation/contextComposition", req, ct: ct).ConfigureAwait(false);
        var compositionNode = res is JsonObject resObj && resObj.TryGetPropertyValue("composition", out var inner)
            ? inner
            : res;
        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["sessionId"] = sessionId,
            ["composition"] = compositionNode?.DeepClone(),
        });
    }

    private async ValueTask<byte[]> HandleCompact(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var req = new JsonObject { ["sessionId"] = sessionId };
        if (HostDatabase.GetTrimmedString(p, "instructions") is { } instr) req["instructions"] = instr;
        if (HostDatabase.GetInt64(p, "expectedRevision") is { } expRev) req["expectedRevision"] = expRev;

        var res = await agent.RequestAsync("session/compact", req, CompactTimeout, ct).ConfigureAwait(false);
        _translator.RecordSlashCommands(sessionId, res?["snapshot"]?["slashCommands"]);

        var state = V4ProtocolTranslator.FindString(res as JsonObject, "state") ?? "accepted";
        var responseCopy = res?.DeepClone();
        if (responseCopy is JsonObject rObj)
            rObj.Remove("snapshot");

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["sessionId"] = sessionId,
            ["state"] = state,
            ["alreadyRunning"] = string.Equals(state, "already_running", StringComparison.Ordinal),
            ["inputId"] = res?["inputId"]?.DeepClone(),
            ["operationId"] = res?["operationId"]?.DeepClone(),
            ["response"] = responseCopy,
        });
    }

    private async ValueTask<byte[]> HandlePlans(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var res = await agent.RequestAsync("v4/conversation/plans", new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["sessionId"] = sessionId,
        }, ct: ct).ConfigureAwait(false);

        var proj = _translator.GetProjection(sessionId);
        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["sessionId"] = sessionId,
            ["plans"] = res?["plans"]?.DeepClone() ?? new JsonArray(),
            ["atSeq"] = res?["atSeq"]?.DeepClone() ?? JsonValue.Create(0L),
            ["atLogEpoch"] = res?["atLogEpoch"]?.DeepClone(),
            ["plan"] = proj.Plan?.DeepClone(),
        });
    }

    private async ValueTask<byte[]> HandleBackgroundBashOutput(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var workId = HostDatabase.GetTrimmedString(p, "workId");
        var proj = _translator.GetProjection(sessionId);

        if (workId is null)
        {
            return ModelHandlers.SerializeNode(new JsonObject
            {
                ["sessionId"] = sessionId,
                ["works"] = proj.BackgroundWorks.DeepClone(),
            });
        }

        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var res = await agent.RequestAsync("v4/conversation/backgroundBashOutput", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["workId"] = workId,
        }, ct: ct).ConfigureAwait(false);

        var reply = res as JsonObject is { } ro ? (JsonObject)ro.DeepClone() : new JsonObject();
        reply["sessionId"] = sessionId;

        JsonNode? matchedWork = null;
        foreach (var w in proj.BackgroundWorks)
        {
            if (w is JsonObject wObj && string.Equals(V4ProtocolTranslator.FindString(wObj, "workId"), workId, StringComparison.Ordinal))
            {
                matchedWork = wObj.DeepClone();
                break;
            }
        }
        reply["work"] = matchedWork;
        return ModelHandlers.SerializeNode(reply);
    }

    private async ValueTask<byte[]> HandleCancelBackgroundTask(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var taskId = HostDatabase.GetTrimmedString(p, "taskId")
            ?? HostDatabase.GetTrimmedString(p, "workId")
            ?? throw HostRpcException.InvalidParams("taskId or workId is required");
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        try
        {
            var res = await agent.RequestAsync("session/cancelBackgroundTask", new JsonObject
            {
                ["sessionId"] = sessionId,
                ["taskId"] = taskId,
            }, ct: ct).ConfigureAwait(false);

            return ModelHandlers.SerializeNode(new JsonObject
            {
                ["sessionId"] = sessionId,
                ["taskId"] = taskId,
                ["cancelled"] = res?["cancelled"]?.GetValue<bool>() ?? true,
                ["status"] = res?["status"]?.DeepClone() ?? JsonValue.Create("cancelled"),
                ["reason"] = res?["reason"]?.DeepClone(),
                ["path"] = "session/cancelBackgroundTask",
            });
        }
        catch (HostRpcException ex) when (ex.Code == HostErrorCodes.MethodNotFound ||
                                          ex.Message.Contains("method not found", StringComparison.OrdinalIgnoreCase))
        {
            var env = CasCommandRunner.BuildEnvelope(
                agent, sessionId, "cancelBackgroundWork", new JsonObject { ["workId"] = taskId }, ws);
            var ack = await CasCommandRunner.SendWithRetryAsync(agent, env, ct).ConfigureAwait(false);
            var status = V4ProtocolTranslator.FindString(ack as JsonObject, "status") ?? "accepted";
            return ModelHandlers.SerializeNode(new JsonObject
            {
                ["sessionId"] = sessionId,
                ["taskId"] = taskId,
                ["cancelled"] = status is "accepted" or "noop" or "duplicate",
                ["status"] = status,
                ["reason"] = ack?["reasonCode"]?.DeepClone(),
                ["path"] = "v4/command:cancelBackgroundWork",
                ["ack"] = ack?.DeepClone(),
            });
        }
    }

    private async ValueTask<byte[]> HandleFileChanges(JsonElement? p, CancellationToken ct)
    {
        var ctx = await ResolveCheckpointContextAsync(p, preferAssistant: false, ct).ConfigureAwait(false);
        var res = await ctx.Agent.RequestAsync("v4/conversation/fileChanges", new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ctx.WorkspacePath),
            ["sessionId"] = ctx.SessionId,
            ["target"] = ctx.Target.DeepClone(),
            ["baseRevision"] = ctx.BaseRevision,
            ["baseLogEpoch"] = ctx.BaseLogEpoch,
        }, ct: ct).ConfigureAwait(false);

        var obj = res as JsonObject is { } ro ? (JsonObject)ro.DeepClone() : new JsonObject();
        obj["sessionId"] = ctx.SessionId;
        obj["target"] = ctx.Target.DeepClone();
        obj["baseRevision"] = ctx.BaseRevision;
        obj["baseLogEpoch"] = ctx.BaseLogEpoch;
        return ModelHandlers.SerializeNode(obj);
    }

    private async ValueTask<byte[]> HandleRewindPreview(JsonElement? p, CancellationToken ct)
    {
        var ctx = await ResolveCheckpointContextAsync(p, preferAssistant: false, ct).ConfigureAwait(false);
        var res = await ctx.Agent.RequestAsync("v4/conversation/fileRewindPreview", new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ctx.WorkspacePath),
            ["sessionId"] = ctx.SessionId,
            ["target"] = ctx.Target.DeepClone(),
            ["baseRevision"] = ctx.BaseRevision,
            ["baseLogEpoch"] = ctx.BaseLogEpoch,
        }, ct: ct).ConfigureAwait(false);

        var obj = res as JsonObject is { } ro ? (JsonObject)ro.DeepClone() : new JsonObject();
        obj["sessionId"] = ctx.SessionId;
        obj["target"] = ctx.Target.DeepClone();
        obj["baseRevision"] = ctx.BaseRevision;
        obj["baseLogEpoch"] = ctx.BaseLogEpoch;
        return ModelHandlers.SerializeNode(obj);
    }

    private async ValueTask<byte[]> HandleRewind(JsonElement? p, CancellationToken ct)
    {
        var ctx = await ResolveCheckpointContextAsync(p, preferAssistant: false, ct).ConfigureAwait(false);
        var preview = await ctx.Agent.RequestAsync("v4/conversation/fileRewindPreview", new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ctx.WorkspacePath),
            ["sessionId"] = ctx.SessionId,
            ["target"] = ctx.Target.DeepClone(),
            ["baseRevision"] = ctx.BaseRevision,
            ["baseLogEpoch"] = ctx.BaseLogEpoch,
        }, ct: ct).ConfigureAwait(false);

        bool canApply = preview?["canApply"] is JsonValue ca && ca.TryGetValue<bool>(out var b) && b;
        if (!canApply)
        {
            return ModelHandlers.SerializeNode(new JsonObject
            {
                ["sessionId"] = ctx.SessionId,
                ["target"] = ctx.Target.DeepClone(),
                ["applied"] = false,
                ["canApply"] = false,
                ["preview"] = preview?.DeepClone(),
            });
        }

        var env = CasCommandRunner.BuildEnvelope(
            ctx.Agent, ctx.SessionId, "applyFileRewind", new JsonObject { ["target"] = ctx.Target.DeepClone() }, ctx.WorkspacePath);
        env["baseRevision"] = ctx.BaseRevision;
        env["baseLogEpoch"] = ctx.BaseLogEpoch;
        var ack = await CasCommandRunner.SendWithRetryAsync(ctx.Agent, env, ct).ConfigureAwait(false);

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["sessionId"] = ctx.SessionId,
            ["target"] = ctx.Target.DeepClone(),
            ["applied"] = true,
            ["canApply"] = true,
            ["preview"] = preview?.DeepClone(),
            ["ack"] = ack?.DeepClone(),
        });
    }

    private async ValueTask<byte[]> HandleFork(JsonElement? p, CancellationToken ct)
    {
        var ctx = await ResolveCheckpointContextAsync(p, preferAssistant: true, ct).ConfigureAwait(false);
        var env = CasCommandRunner.BuildEnvelope(
            ctx.Agent, ctx.SessionId, "forkAssistant", new JsonObject { ["target"] = ctx.Target.DeepClone() }, ctx.WorkspacePath);
        env["baseRevision"] = ctx.BaseRevision;
        env["baseLogEpoch"] = ctx.BaseLogEpoch;
        var ack = await CasCommandRunner.SendWithRetryAsync(ctx.Agent, env, ct).ConfigureAwait(false);

        var childSessionId = V4ProtocolTranslator.FindString(ack?["result"] as JsonObject, "sessionId");
        if (string.IsNullOrWhiteSpace(childSessionId))
            throw HostRpcException.InternalError("forkAssistant ACK missing result.sessionId");

        string? parentProjectId = _workspace.TryGetBoundSession(ctx.SessionId, out var parentBinding)
            ? parentBinding?.ProjectId
            : null;
        var childUpsert = new JsonObject
        {
            ["taskId"] = childSessionId,
            ["workspacePath"] = ctx.WorkspacePath,
        };
        if (parentProjectId is not null)
            childUpsert["projectId"] = parentProjectId;
        using (var childDoc = JsonDocument.Parse(childUpsert.ToJsonString()))
        {
            _db.UpsertTask(childDoc.RootElement);
        }
        _workspace.BindSession(childSessionId, ctx.WorkspacePath, parentProjectId);
        _events.EmitTaskIndex(childSessionId);

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["parentSessionId"] = ctx.SessionId,
            ["sessionId"] = childSessionId,
            ["target"] = ctx.Target.DeepClone(),
            ["ack"] = ack?.DeepClone(),
        });
    }

    private async ValueTask<byte[]> HandleWorkflowRuns(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["sessionId"] = sessionId,
        };
        if (HostDatabase.GetInt64(p, "limit") is { } lim) req["limit"] = Math.Clamp(lim, 1, 200);
        var res = await agent.RequestAsync("v4/conversation/workflowRuns", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleWorkflowRunEvents(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var runId = HostDatabase.GetTrimmedString(p, "runId")
            ?? throw HostRpcException.InvalidParams("runId is required");
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["sessionId"] = sessionId,
            ["runId"] = runId,
        };
        if (HostDatabase.GetInt64(p, "afterSequence") is { } afterSeq) req["afterSequence"] = afterSeq;
        if (HostDatabase.GetInt64(p, "limit") is { } lim) req["limit"] = Math.Clamp(lim, 1, 500);
        var res = await agent.RequestAsync("v4/conversation/workflowRunEvents", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleWorkflowRunArtifacts(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var runId = HostDatabase.GetTrimmedString(p, "runId")
            ?? throw HostRpcException.InvalidParams("runId is required");
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var res = await agent.RequestAsync("v4/conversation/workflowRunArtifacts", new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["sessionId"] = sessionId,
            ["runId"] = runId,
        }, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleWorkflowRunArtifactRead(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var runId = HostDatabase.GetTrimmedString(p, "runId")
            ?? throw HostRpcException.InvalidParams("runId is required");
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["sessionId"] = sessionId,
            ["runId"] = runId,
        };
        if (HostDatabase.GetTrimmedString(p, "artifactId") is { } artId) req["artifactId"] = artId;
        if (HostDatabase.GetInt64(p, "version") is { } ver) req["version"] = ver;
        var res = await agent.RequestAsync("v4/conversation/workflowRunArtifactRead", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleWorkflowRunNodeResult(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var runId = HostDatabase.GetTrimmedString(p, "runId")
            ?? throw HostRpcException.InvalidParams("runId is required");
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["sessionId"] = sessionId,
            ["runId"] = runId,
        };
        if (HostDatabase.GetTrimmedString(p, "nodeId") is { } nodeId) req["nodeId"] = nodeId;
        var res = await agent.RequestAsync("v4/conversation/workflowRunNodeResult", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private ValueTask<byte[]> HandleInteractionResolve(JsonElement? p, CancellationToken ct) =>
        ResolveInteractionCoreAsync(p, forceCancel: false, ct);

    private ValueTask<byte[]> HandleInteractionCancel(JsonElement? p, CancellationToken ct) =>
        ResolveInteractionCoreAsync(p, forceCancel: true, ct);

    private async ValueTask<byte[]> ResolveInteractionCoreAsync(JsonElement? p, bool forceCancel, CancellationToken ct)
    {
        var interactionId = HostDatabase.GetTrimmedString(p, "interactionId")
            ?? HostDatabase.GetTrimmedString(p, "requestId")
            ?? throw HostRpcException.InvalidParams("interactionId or requestId is required");

        var pending = _translator.RemovePendingInteraction(interactionId);
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId") ?? pending?.SessionId;
        var ws = pending?.WorkspacePath
            ?? (sessionId is not null ? _workspace.ResolveForSession(sessionId, p) : _workspace.Resolve(p));
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        JsonObject answer;
        if (forceCancel)
        {
            answer = new JsonObject { ["action"] = "cancel" };
        }
        else
        {
            answer = BuildInteractionAnswer(p);
        }

        var payload = new JsonObject
        {
            ["interactionId"] = interactionId,
            ["answer"] = answer,
        };

        var env = CasCommandRunner.BuildEnvelope(agent, sessionId, "resolveInteraction", payload, ws);
        var ack = await CasCommandRunner.SendWithRetryAsync(agent, env, ct).ConfigureAwait(false);

        if (pending is not null)
            _supervisor.EndInteraction();

        var optionId = V4ProtocolTranslator.FindString(answer, "optionId");
        var decision = optionId ?? V4ProtocolTranslator.FindString(answer, "action") ?? "resolved";

        _events.Emit(DomainProtocol.Events.InteractionResolved, w =>
        {
            w.WriteString("interactionId", interactionId);
            w.WriteString("requestId", pending?.RequestId ?? interactionId);
            w.WriteString("kind", pending?.Kind ?? "permission");
            if (!string.IsNullOrWhiteSpace(sessionId)) w.WriteString("sessionId", sessionId);
            w.WriteString("decision", decision);
            if (!string.IsNullOrWhiteSpace(optionId)) w.WriteString("optionId", optionId);
            w.WriteString("by", "ui-1");
            w.WritePropertyName("answer");
            answer.WriteTo(w);
        });

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["interactionId"] = interactionId,
            ["accepted"] = true,
            ["decision"] = decision,
            ["ack"] = ack?.DeepClone(),
        });
    }

    private static JsonObject BuildInteractionAnswer(JsonElement? p)
    {
        var explicitAnswer = ParseObjectProperty(p, "answer");
        if (explicitAnswer is not null)
            return explicitAnswer;

        var legacyAnswers = ParseObjectProperty(p, "answers");
        if (legacyAnswers is not null)
        {
            return new JsonObject
            {
                ["action"] = "accept",
                ["content"] = legacyAnswers,
            };
        }

        var answer = new JsonObject();
        if (HostDatabase.GetTrimmedString(p, "optionId") is { } opt) answer["optionId"] = opt;
        if (HostDatabase.GetTrimmedString(p, "freeText") is { } ft) answer["freeText"] = ft;
        if (HostDatabase.GetTrimmedString(p, "action") is { } act) answer["action"] = act;
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null)
        {
            answer["content"] = JsonNode.Parse(content.GetRawText());
        }
        return answer;
    }

    private sealed record CheckpointContext(
        IAgentClient Agent,
        string WorkspacePath,
        string SessionId,
        JsonObject Target,
        long BaseRevision,
        string BaseLogEpoch);

    private async Task<CheckpointContext> ResolveCheckpointContextAsync(
        JsonElement? p,
        bool preferAssistant,
        CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        JsonObject? target = ParseObjectProperty(p, "target");
        if (target is null)
        {
            var topRowId = HostDatabase.GetInt64(p, "rowId");
            var topEntityId = HostDatabase.GetTrimmedString(p, "entityId");
            if (topRowId.HasValue && topEntityId is not null)
            {
                target = new JsonObject
                {
                    ["rowId"] = topRowId.Value,
                    ["entityId"] = topEntityId,
                };
            }
        }

        long? baseRev = HostDatabase.GetInt64(p, "baseRevision");
        string? baseLogEpoch = HostDatabase.GetTrimmedString(p, "baseLogEpoch");

        if (target is null || !baseRev.HasValue || string.IsNullOrWhiteSpace(baseLogEpoch))
        {
            var rowsRes = await agent.RequestAsync("v4/conversation/rowsRange", new JsonObject
            {
                ["sessionId"] = sessionId,
                ["limit"] = 100,
                ["clientMode"] = "desktop-continuous",
                ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            }, ct: ct).ConfigureAwait(false);

            if (!baseRev.HasValue && CasCommandRunner.TryGetInt64(rowsRes?["atRevision"], out var rev))
                baseRev = rev;
            if (string.IsNullOrWhiteSpace(baseLogEpoch))
                baseLogEpoch = V4ProtocolTranslator.FindString(rowsRes as JsonObject, "atLogEpoch");

            if (target is null && rowsRes?["rows"] is JsonArray rows)
            {
                target = PickLatestTargetRow(rows, preferAssistant);
            }
        }

        if (target is null)
            throw HostRpcException.InvalidParams("target row (rowId + entityId) could not be resolved");
        if (string.IsNullOrWhiteSpace(baseLogEpoch))
            throw HostRpcException.InvalidParams("baseLogEpoch is required");

        return new CheckpointContext(agent, ws, sessionId, target, Math.Max(0, baseRev ?? 0), baseLogEpoch);
    }

    private static JsonObject? PickLatestTargetRow(JsonArray rows, bool preferAssistant)
    {
        // Prefer rows explicitly authorized by the agent's projection (`actions.canFork` for fork,
        // `actions.canRewindFiles` / `fileChanges` for rewind/fileChanges) so interrupted turns or
        // intermediate tool-call segments are never selected ahead of an eligible target row.
        string primaryKind = preferAssistant ? "assistantText" : "turnHeader";
        string secondaryKind = preferAssistant ? "turnHeader" : "assistantText";

        JsonObject? fallbackPrimary = null;
        JsonObject? fallbackSecondary = null;
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            if (rows[i] is not JsonObject r) continue;
            var kind = V4ProtocolTranslator.FindString(r, "kind");
            var entityId = V4ProtocolTranslator.FindString(r, "entityId");
            if (!CasCommandRunner.TryGetInt64(r["rowId"], out var rowId) || string.IsNullOrWhiteSpace(entityId))
                continue;

            if (preferAssistant)
            {
                if (r["actions"]?["canFork"] is JsonValue cf && cf.TryGetValue<bool>(out var canFork) && canFork)
                    return new JsonObject { ["rowId"] = rowId, ["entityId"] = entityId };
            }
            else if (string.Equals(kind, "turnHeader", StringComparison.Ordinal)
                && ((r["actions"]?["canRewindFiles"] is JsonValue cr && cr.TryGetValue<bool>(out var canRewind) && canRewind)
                    || r["fileChanges"] is not null))
            {
                return new JsonObject { ["rowId"] = rowId, ["entityId"] = entityId };
            }

            if (fallbackPrimary is null && string.Equals(kind, primaryKind, StringComparison.Ordinal))
            {
                fallbackPrimary = new JsonObject { ["rowId"] = rowId, ["entityId"] = entityId };
            }
            else if (fallbackSecondary is null && string.Equals(kind, secondaryKind, StringComparison.Ordinal))
            {
                fallbackSecondary = new JsonObject { ["rowId"] = rowId, ["entityId"] = entityId };
            }
        }
        return fallbackPrimary ?? fallbackSecondary;
    }

    private static JsonObject? ParseObjectProperty(JsonElement? p, string key)
    {
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Object)
        {
            return JsonNode.Parse(prop.GetRawText()) as JsonObject;
        }
        return null;
    }
}
