//! Session lifecycle, v4 conversation frames, and interaction round-trips.

use std::sync::Arc;

use serde_json::{json, Map, Value};
use zcode_core::event::EventSink;
use zcode_rpc::{events, RpcError};

use crate::host::{agent_error, command_cas, command_retry, Host, Subscription};
use crate::methods::string_param;

/// `session/compact` is allowed five minutes by the CLI (`SESSION_COMPACT_REQUEST_TIMEOUT_MS`);
/// hostd adds a margin so the ACK wins the race against our own timeout.
const COMPACT_TIMEOUT_SECS: u64 = 330;

impl Host {
    pub(crate) async fn session_create(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let draft =
            string_param(&params, "draftSessionId").or_else(|| string_param(&params, "sessionId"));
        let title = string_param(&params, "title");

        let mut payload = json!({"workspaceId": workspace.to_string_lossy()});
        if let Some(draft) = &draft {
            payload["sessionId"] = json!(draft);
        }

        // A session without a model cannot send: the agent rejects `sendText` with
        // "Session model must be provider-qualified". Pick the agent's preferred selection unless
        // the caller already made one (model.select keeps working for later switches).
        let mut config = params
            .get("config")
            .filter(|value| value.is_object())
            .cloned()
            .unwrap_or_else(|| json!({}));
        let selection = params
            .get("modelSelection")
            .filter(|value| value.is_object())
            .cloned()
            .or_else(|| self.default_model_selection(&agent));
        if let (Some(selection), Some(object)) = (selection, config.as_object_mut()) {
            object.entry("modelSelection").or_insert(selection.clone());
            payload["config"] = Value::Object(object.clone());
        }
        if let Some(first_input) = params.get("firstInput") {
            payload["firstInput"] = first_input.clone();
        }
        // `mode` belongs to `config` in the v4 createSession payload; `build` is the default and
        // `guarded`/`plan`/`yolo` change whether tool calls need an approval.
        if let (Some(mode), Some(object)) = (string_param(&params, "mode"), config.as_object_mut())
        {
            object.entry("mode").or_insert(json!(mode));
            payload["config"] = Value::Object(object.clone());
        }

        let envelope = Host::command_envelope(
            agent.client_id(),
            &workspace,
            None,
            "createSession",
            payload,
        );
        let ack = command_retry(&agent, envelope).await?;
        let session_id = ack
            .pointer("/result/sessionId")
            .and_then(Value::as_str)
            .map(String::from)
            .or(draft)
            .ok_or_else(|| {
                RpcError::internal("agent accepted createSession without a sessionId")
            })?;
        if let Some(selection) = config
            .get("modelSelection")
            .filter(|value| value.is_object())
        {
            self.state
                .lock()
                .await
                .session_models
                .insert(session_id.clone(), selection.clone());
        }
        let model = config
            .get("modelSelection")
            .and_then(|selection| {
                let provider = selection.get("providerId").and_then(Value::as_str)?;
                let model = selection.get("modelId").and_then(Value::as_str)?;
                Some(format!("{provider}/{model}"))
            })
            .unwrap_or_default();
        let mode = config
            .get("mode")
            .and_then(Value::as_str)
            .unwrap_or("build")
            .to_string();
        // Persist a lightweight row in `tasks-index.sqlite` so a cold-start `task.list` sees
        // sessions created through hostd before the agent process is spawned.
        let workspace_str = workspace.to_string_lossy().to_string();
        let project_id = string_param(&params, "projectId");
        let _ = zcode_core::hostdb::upsert_task(
            &self.home,
            &json!({
                "taskId": session_id,
                "workspacePath": workspace_str,
                "projectId": project_id,
                "title": title.as_deref().unwrap_or(&session_id),
                "mode": mode,
            }),
        );
        crate::methods::emit_task_index(self, &session_id);
        Ok(json!({
            "sessionId": session_id,
            "workspacePath": workspace,
            "model": model,
            "mode": mode,
            "title": title,
            "ack": ack,
        }))
    }

    pub(crate) async fn session_list_rpc(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let sessions = crate::host::session_list(&agent)
            .await
            .map_err(agent_error)?;
        Ok(json!({
            "sessions": sessions,
            "workspacePath": workspace,
        }))
    }

    pub(crate) async fn session_subscribe(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId");
        let topic = string_param(&params, "topic").or_else(|| {
            session_id
                .as_ref()
                .map(|session| format!("conversation/{session}"))
        });
        let topic = topic.ok_or_else(|| {
            RpcError::invalid_params("sessionId or topic is required for session.subscribe")
        })?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;

        let mut extra = Map::new();
        if let Some(base) = params.get("since").filter(|value| value.is_object()) {
            extra.insert("base".into(), base.clone());
        }
        if let Some(visibility) = params.get("visibility") {
            extra.insert("visibility".into(), normalize_visibility(visibility));
        }
        if let Some(directories) = params.get("additionalDirectories") {
            extra.insert("additionalDirectories".into(), directories.clone());
        }
        let extra = (!extra.is_empty()).then_some(Value::Object(extra));

        let result = agent.subscribe(&topic, extra).await.map_err(agent_error)?;
        let ack = result.get("ack").cloned().unwrap_or_else(|| result.clone());
        let mode = ack
            .get("mode")
            .and_then(Value::as_str)
            .unwrap_or("snapshot")
            .to_string();
        let log_epoch = ack
            .get("logEpoch")
            .and_then(Value::as_str)
            .map(String::from);
        let mut subscription_id = ack
            .get("subscriptionId")
            .and_then(Value::as_str)
            .map(String::from);

        let mut state = self.state.lock().await;
        if subscription_id.is_none() {
            state.next_subscription += 1;
            subscription_id = Some(format!("sub-{}", state.next_subscription));
        }
        let subscription_id = subscription_id.unwrap();
        state.subscriptions.insert(
            subscription_id.clone(),
            Subscription {
                topic: topic.clone(),
                session_id: session_id.clone(),
                workspace: workspace.clone(),
                agent_subscription_id: ack
                    .get("subscriptionId")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string(),
            },
        );
        drop(state);

        Ok(json!({
            "subscriptionId": subscription_id,
            "mode": mode,
            "logEpoch": log_epoch,
            "topic": topic,
            "ack": ack,
        }))
    }

    pub(crate) async fn session_unsubscribe(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let requested = string_param(&params, "subscriptionId");
        let session_id = string_param(&params, "sessionId");
        let key = {
            let state = self.state.lock().await;
            requested
                .clone()
                .filter(|id| state.subscriptions.contains_key(id))
                .or_else(|| {
                    state
                        .subscriptions
                        .iter()
                        .find(|(_, subscription)| {
                            session_id.is_some() && subscription.session_id == session_id
                        })
                        .map(|(key, _)| key.clone())
                })
                .or_else(|| {
                    state
                        .subscriptions
                        .iter()
                        .find(|(_, subscription)| {
                            subscription.topic
                                == format!(
                                    "conversation/{}",
                                    session_id.clone().unwrap_or_default()
                                )
                        })
                        .map(|(key, _)| key.clone())
                })
                .or(requested)
        };

        let subscription = {
            let mut state = self.state.lock().await;
            key.as_ref().and_then(|key| state.subscriptions.remove(key))
        };
        let Some(subscription) = subscription else {
            return Ok(json!({"unsubscribed": false, "reason": "not-found"}));
        };
        if let Some(agent) = self.current_agent().await {
            if !subscription.agent_subscription_id.is_empty() {
                if let Err(error) = agent
                    .unsubscribe(&subscription.topic, &subscription.agent_subscription_id)
                    .await
                {
                    eprintln!("[hostd] agent unsubscribe failed: {error}");
                }
            }
        }
        Ok(json!({"unsubscribed": true, "topic": subscription.topic}))
    }

    pub(crate) async fn session_rows_range(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let limit = params
            .get("limit")
            .and_then(Value::as_u64)
            .unwrap_or(200)
            .clamp(1, 300) as usize;
        let before_row_id = params
            .get("beforeRowId")
            .and_then(Value::as_i64)
            .filter(|row| *row >= 0);
        // Older clients sent an absolute `rowsRange{start,count}` window. Translate it into the
        // agent's `beforeRowId` model so both call shapes land on one code path.
        let before_row_id = before_row_id.or_else(|| {
            params
                .get("rowsRange")
                .and_then(|range| range.get("start").or_else(|| range.get("end")))
                .and_then(Value::as_i64)
        });

        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let mut payload = json!({
            "sessionId": session_id,
            "limit": limit,
            "clientMode": "desktop-continuous",
            "workspace": Host::workspace_shape(&workspace),
        });
        if let Some(before) = before_row_id {
            payload["beforeRowId"] = json!(before);
        }
        let result = agent
            .request("v4/conversation/rowsRange", payload)
            .await
            .map_err(agent_error)?;

        let rows = result
            .get("rows")
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default();
        let items = transcript_items(&rows);
        // Absolute row numbers, not item offsets: `rowId` is the transcript coordinate and stays
        // monotonic across live deltas, which is what the client's sliding window relies on.
        let start = rows
            .iter()
            .find(|row| {
                !matches!(
                    row.get("kind").and_then(Value::as_str),
                    Some("turnHeader" | "timelineMarker" | "hookInvocation")
                )
            })
            .and_then(|row| row.get("rowId"))
            .and_then(Value::as_i64)
            .unwrap_or(0);
        // The window the client keeps is item-based: `start` is the first *renderable* row and
        // `count` is how many items were returned. Separator rows in between are not counted.
        let count = items.len() as i64;
        let total_rows = rows
            .last()
            .and_then(|row| row.get("rowId"))
            .and_then(Value::as_i64)
            .map(|last| last + 1)
            .unwrap_or(0)
            .max(start + count);
        // `turnHeader` occupies rowId = 1, so the first renderable user row starts at >= 2.
        // Only the agent's `hasMore` flag tells us whether older rows exist above this window.
        let has_more_before = result
            .get("hasMore")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        Ok(json!({
            "sessionId": session_id,
            "items": items,
            "rowsRange": {"start": start, "count": count},
            "totalRows": total_rows,
            "hasMoreBefore": has_more_before,
            "atSeq": result.get("atSeq").cloned().unwrap_or(Value::Null),
            "atRevision": result.get("atRevision").cloned().unwrap_or(Value::Null),
            "atLogEpoch": result.get("atLogEpoch").cloned().unwrap_or(Value::Null),
        }))
    }

    /// `session.turnMetrics` (M7.0b): current active turn, the latest completed turn and the
    /// per-turn rate list. Shared by the status bar and the answer-footer rate line.
    pub(crate) async fn session_turn_metrics(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId");
        let turn_id = string_param(&params, "turnId");
        let now = crate::telemetry::now_ms();
        let mut active = None;
        let mut turns: Vec<crate::telemetry::TurnMetrics> = Vec::new();
        {
            let state = self.state.lock().await;
            match session_id.as_deref() {
                Some(id) => {
                    if let Some(tracker) = state.turn_trackers.get(id) {
                        active = Some(tracker.snapshot(now));
                    }
                    if let Some(history) = state.turn_history.get(id) {
                        turns.extend(history.iter().cloned());
                    }
                }
                None => {
                    if let Some(tracker) = state
                        .turn_trackers
                        .values()
                        .max_by_key(|tracker| tracker.started_at)
                    {
                        active = Some(tracker.snapshot(now));
                    }
                    for history in state.turn_history.values() {
                        turns.extend(history.iter().cloned());
                    }
                }
            }
        }
        if let Some(turn_id) = turn_id.as_deref() {
            if active
                .as_ref()
                .map(|metrics| metrics.turn_id != turn_id)
                .unwrap_or(false)
            {
                active = None;
            }
            turns.retain(|metrics| metrics.turn_id == turn_id);
        }
        turns.sort_by_key(|left| std::cmp::Reverse(left.started_at));
        turns.truncate(50);
        let latest = turns.first().cloned();
        Ok(json!({
            "sessionId": session_id,
            "active": active.map(|metrics| metrics.to_value()),
            "latest": latest.map(|metrics| metrics.to_value()),
            "turns": turns.iter().map(|metrics| metrics.to_value()).collect::<Vec<_>>(),
        }))
    }

    pub(crate) async fn session_send(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let text = params
            .get("text")
            .and_then(Value::as_str)
            .ok_or_else(|| RpcError::invalid_params("text is required"))?
            .to_string();
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;

        let mut payload = json!({"text": text});
        for key in [
            "attachments",
            "requestedDelivery",
            "modelSelection",
            "mode",
            "planEnabled",
            "conversationQuotes",
        ] {
            if let Some(value) = params.get(key) {
                payload[key] = value.clone();
            }
        }
        // The agent rejects a turn whose session still has no provider-qualified model. Default to
        // the agent's preferred selection; `model.select` remains the explicit override path.
        // Prefer the session's own confirmed selection (createSession / switchModelConfig):
        // injecting the profile default here would undo a model switch on every send.
        if payload.get("modelSelection").is_none() {
            let session_selection = self
                .state
                .lock()
                .await
                .session_models
                .get(&session_id)
                .cloned();
            if let Some(selection) =
                session_selection.or_else(|| self.default_model_selection(&agent))
            {
                payload["modelSelection"] = selection;
            }
        }
        // M7.0b: remember the provider-qualified model for the live cost estimate before the
        // payload moves into the command envelope.
        let turn_model = payload
            .get("modelSelection")
            .and_then(|selection| {
                let provider = selection.get("providerId").and_then(Value::as_str)?;
                let model = selection.get("modelId").and_then(Value::as_str)?;
                Some(self.resolve_display_model(&agent, provider, model))
            })
            .unwrap_or_default();
        let envelope = Host::command_envelope(
            agent.client_id(),
            &workspace,
            Some(&session_id),
            "sendText",
            payload,
        );
        let ack = command_retry(&agent, envelope).await?;
        let turn_id = ack
            .pointer("/result/input/inputId")
            .or_else(|| ack.pointer("/result/inputId"))
            .and_then(Value::as_str)
            .map(String::from)
            .or_else(|| {
                ack.get("commandId")
                    .and_then(Value::as_str)
                    .map(String::from)
            });
        self.arm_turn_tracker(&session_id, turn_id.as_deref(), &turn_model)
            .await;
        // A rename requested while the session was still a draft is applied once the first
        // turn made the agent persist the session.
        let pending_title = self.state.lock().await.pending_titles.remove(&session_id);
        if let Some(title) = pending_title {
            let host = self.clone();
            let agent = agent.clone();
            let workspace = workspace.clone();
            let session_id = session_id.clone();
            tokio::spawn(async move {
                for attempt in 0..5u64 {
                    tokio::time::sleep(std::time::Duration::from_millis(600 * (attempt + 1))).await;
                    let envelope = Host::command_envelope(
                        agent.client_id(),
                        &workspace,
                        Some(&session_id),
                        "renameSession",
                        json!({"title": title}),
                    );
                    if command_retry(&agent, envelope).await.is_ok() {
                        host.bus.emit(
                            events::SESSION_TITLE,
                            json!({"sessionId": session_id, "title": title}),
                        );
                        break;
                    }
                }
            });
        }
        // `messageId` is the canonical id the transcript row will carry once the turn starts; the
        // client uses it to dedupe its optimistic user row against `session.rowsRange`.
        let user_part_id = ack
            .pointer("/result/input/messageId")
            .or_else(|| ack.pointer("/result/messageId"))
            .and_then(Value::as_str)
            .map(String::from);
        Ok(json!({
            "sessionId": session_id,
            "turnId": turn_id,
            "accepted": true,
            "userPartId": user_part_id,
            "ack": ack,
        }))
    }

    pub(crate) async fn session_interrupt(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let mut payload = Map::new();
        if let Some(execution) = params.get("expectedForegroundExecutionId") {
            payload.insert("expectedForegroundExecutionId".into(), execution.clone());
        }
        let envelope = Host::command_envelope(
            agent.client_id(),
            &workspace,
            Some(&session_id),
            "stop",
            Value::Object(payload),
        );
        let ack = command_retry(&agent, envelope).await?;
        Ok(json!({"sessionId": session_id, "stopped": true, "ack": ack}))
    }

    pub(crate) async fn session_close(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let mut closed = false;
        if let Some(agent) = self.current_agent().await {
            match agent
                .request("session/close", json!({"sessionId": session_id}))
                .await
            {
                Ok(_) => closed = true,
                Err(error) => {
                    // A session that never reached this agent is already closed from the UI's
                    // point of view; do not fail the close path on an unknown id.
                    if !error.contains("not found") {
                        return Err(agent_error(error));
                    }
                }
            }
        }
        {
            let mut state = self.state.lock().await;
            state
                .subscriptions
                .retain(|_, subscription| subscription.session_id.as_deref() != Some(&session_id));
            state.index.retain(|topic, _| !topic.contains(&session_id));
        }
        Ok(json!({"sessionId": session_id, "closed": closed}))
    }

    pub(crate) async fn session_set(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;

        // Title first: `session.set` supersedes the old `session.rename` method.
        if let Some(title) = string_param(&params, "title") {
            let envelope = Host::command_envelope(
                agent.client_id(),
                &workspace,
                Some(&session_id),
                "renameSession",
                json!({"title": title}),
            );
            let ack = match command_retry(&agent, envelope).await {
                Ok(ack) => ack,
                // A draft session (no first turn yet) is not persisted by the agent, which
                // answers "Session not found after write". Keep the title and apply it after
                // the first accepted send instead of failing the rename.
                Err(error) if error.message.contains("not found") => {
                    self.state
                        .lock()
                        .await
                        .pending_titles
                        .insert(session_id.clone(), title.clone());
                    let workspace_str = workspace.to_string_lossy().to_string();
                    let _ = zcode_core::hostdb::mutate_task(
                        &self.home,
                        "renameTask",
                        &json!({
                            "taskId": session_id,
                            "workspacePath": workspace_str,
                            "title": title,
                        }),
                    );
                    crate::methods::emit_task_index(self, &session_id);
                    json!({"status": "deferred", "reason": "draft-session"})
                }
                Err(error) => return Err(error),
            };
            self.state
                .lock()
                .await
                .titles
                .insert(session_id.clone(), title.clone());
            self.bus.emit(
                events::SESSION_TITLE,
                json!({"sessionId": session_id, "title": title}),
            );
            // A rename and a model switch can arrive together; keep going when both are present.
            if string_param(&params, "mode").is_none()
                && string_param(&params, "modelId").is_none()
                && string_param(&params, "model").is_none()
            {
                return Ok(json!({"sessionId": session_id, "title": title, "ack": ack}));
            }
        }

        let provider =
            string_param(&params, "providerId").or_else(|| string_param(&params, "provider"));
        let model = string_param(&params, "modelId").or_else(|| string_param(&params, "model"));
        let base_revision = params
            .get("baseRevision")
            .and_then(Value::as_i64)
            .unwrap_or(0);
        if let (Some(provider), Some(model)) = (provider, model) {
            return self
                .switch_session_model(
                    &agent,
                    &workspace,
                    &session_id,
                    &provider,
                    &model,
                    &params,
                    base_revision,
                )
                .await;
        }

        if let Some(mode) = string_param(&params, "mode") {
            let envelope = Host::command_envelope(
                agent.client_id(),
                &workspace,
                Some(&session_id),
                "switchCollaborationMode",
                json!({"mode": mode}),
            );
            let ack = command_cas(&agent, envelope, base_revision).await?;
            return Ok(json!({"sessionId": session_id, "ack": ack}));
        }

        Err(RpcError::invalid_params(
            "session.set requires title, providerId+modelId or mode",
        ))
    }

    pub(crate) async fn session_resync(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let requested = string_param(&params, "subscriptionId");

        let (host_subscription, topic, agent_subscription, workspace) = {
            let state = self.state.lock().await;
            let entry = requested
                .as_ref()
                .and_then(|id| state.subscriptions.get(id).map(|sub| (id.clone(), sub)))
                .or_else(|| {
                    state
                        .subscriptions
                        .iter()
                        .find(|(_, sub)| sub.session_id.as_deref() == Some(session_id.as_str()))
                        .map(|(id, sub)| (id.clone(), sub))
                })
                .map(|(id, sub)| {
                    (
                        id,
                        sub.topic.clone(),
                        sub.agent_subscription_id.clone(),
                        sub.workspace.clone(),
                    )
                });
            entry.ok_or_else(|| {
                RpcError::invalid_params("session.resync: no active subscription for this session")
            })?
        };

        let base = params
            .get("base")
            .filter(|value| value.is_object())
            .cloned()
            .or_else(|| {
                string_param(&params, "logEpoch").map(|log_epoch| {
                    let seq = params
                        .get("seq")
                        .and_then(Value::as_i64)
                        .or_else(|| {
                            params
                                .get("fromSeq")
                                .and_then(Value::as_i64)
                                .map(|seq| seq.saturating_sub(1))
                        })
                        .unwrap_or(0);
                    json!({"logEpoch": log_epoch, "seq": seq})
                })
            });

        let agent = self.ensure_agent(&workspace).await?;
        let connection_id = agent
            .raw_handle()
            .map(|handle| handle.connection_id().to_string())
            .unwrap_or_else(|| "hostd".to_string());
        let mut payload = json!({
            "subscriptionId": agent_subscription,
            "base": base,
            "topic": topic,
            "connectionId": connection_id,
        });
        if let Some(force) = params.get("forceSnapshot").and_then(Value::as_bool) {
            payload["forceSnapshot"] = json!(force);
        }

        let ack = agent
            .request("v4/conversation/resync", payload)
            .await
            .map_err(agent_error)?;
        let mode = ack
            .pointer("/ack/mode")
            .or_else(|| ack.get("mode"))
            .and_then(Value::as_str)
            .unwrap_or("resume")
            .to_string();
        let log_epoch = ack
            .pointer("/ack/logEpoch")
            .or_else(|| ack.get("logEpoch"))
            .cloned()
            .unwrap_or(Value::Null);
        Ok(json!({
            "sessionId": session_id,
            "subscriptionId": host_subscription,
            "mode": mode,
            "logEpoch": log_epoch,
            "ack": ack,
        }))
    }

    /// `v4/conversation/contextComposition`. The agent schema is strict: only `sessionId` and an
    /// optional `modelSelection` — no workspace — so hostd sends exactly those and adds the
    /// session id to the answer for the multi-session renderer.
    pub(crate) async fn session_context_composition(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let mut payload = json!({"sessionId": session_id});
        if let Some(selection) = params
            .get("modelSelection")
            .filter(|value| value.is_object())
        {
            payload["modelSelection"] = selection.clone();
        }
        let result = agent
            .request("v4/conversation/contextComposition", payload)
            .await
            .map_err(agent_error)?;
        Ok(json!({
            "sessionId": session_id,
            "composition": result.get("composition").cloned().unwrap_or(Value::Null),
        }))
    }

    /// `session/compact`: manual compaction with optional instructions. The agent answers with an
    /// ACK (`compact.state` = accepted|already_running) plus a full state snapshot; the snapshot is
    /// used for its slash-command catalog and then dropped — a Domain RPC answer never carries a
    /// whole conversation snapshot.
    pub(crate) async fn session_compact(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let mut payload = json!({"sessionId": session_id});
        if let Some(instructions) = string_param(&params, "instructions") {
            payload["instructions"] = json!(instructions);
        }
        if let Some(revision) = params.get("expectedRevision").and_then(Value::as_i64) {
            payload["expectedRevision"] = json!(revision);
        }
        // The CLI allows 5 minutes for the ACK; hostd adds a small margin.
        let result = self
            .request_long(agent, "session/compact", payload, COMPACT_TIMEOUT_SECS)
            .await?;
        if let Some(snapshot) = result.get("snapshot") {
            if let Some(commands) = snapshot.get("slashCommands").and_then(Value::as_array) {
                self.record_slash_commands(&session_id, commands).await;
            }
        }
        let compact = result.get("compact").cloned().unwrap_or(Value::Null);
        let state = compact
            .get("state")
            .and_then(Value::as_str)
            .unwrap_or("accepted");
        Ok(json!({
            "sessionId": session_id,
            "state": state,
            "alreadyRunning": state == "already_running",
            "inputId": compact.get("inputId").cloned().unwrap_or(Value::Null),
            "operationId": compact.get("operationId").cloned().unwrap_or(Value::Null),
            "response": result.get("response").cloned().unwrap_or(json!("")),
        }))
    }

    /// `v4/conversation/plans`:终态 ExitPlanMode rows plus the live todo plan from the snapshot.
    pub(crate) async fn session_plans(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let result = agent
            .request(
                "v4/conversation/plans",
                json!({
                    "workspace": Host::workspace_shape(&workspace),
                    "sessionId": session_id,
                }),
            )
            .await
            .map_err(agent_error)?;
        let projection = self.session_projection(&session_id).await;
        Ok(json!({
            "sessionId": session_id,
            "plans": result.get("plans").cloned().unwrap_or_else(|| json!([])),
            "atSeq": result.get("atSeq").cloned().unwrap_or(json!(0)),
            "atLogEpoch": result.get("atLogEpoch").cloned().unwrap_or(Value::Null),
            "plan": projection.plan,
        }))
    }

    /// `v4/conversation/backgroundBashOutput`. Without `workId` this lists the background works
    /// the session snapshot reported (that is what the UI needs to pick one); with it, the agent
    /// answers with the captured output (≤ 8 KiB, `truncated`, `outputPath`).
    pub(crate) async fn session_background_bash_output(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let projection = self.session_projection(&session_id).await;
        let work_id = string_param(&params, "workId");
        let Some(work_id) = work_id else {
            return Ok(json!({
                "sessionId": session_id,
                "works": projection.background_works,
            }));
        };
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let result = agent
            .request(
                "v4/conversation/backgroundBashOutput",
                json!({"sessionId": session_id, "workId": work_id}),
            )
            .await
            .map_err(agent_error)?;
        let mut answer = result;
        if let Value::Object(map) = &mut answer {
            map.insert("sessionId".into(), json!(session_id));
            map.insert(
                "work".into(),
                projection
                    .background_works
                    .iter()
                    .find(|work| {
                        work.get("workId").and_then(Value::as_str) == Some(work_id.as_str())
                    })
                    .cloned()
                    .unwrap_or(Value::Null),
            );
        }
        Ok(answer)
    }

    /// `session/cancelBackgroundTask`. The CLI marks it deprecated in favour of the v4
    /// `cancelBackgroundWork` command; hostd keeps the documented method first and falls back to
    /// the command when an agent no longer answers it (-32601).
    pub(crate) async fn session_cancel_background_task(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let task_id = string_param(&params, "taskId")
            .or_else(|| string_param(&params, "workId"))
            .ok_or_else(|| RpcError::invalid_params("taskId (or workId) is required"))?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        // The raw handle keeps the agent's numeric error code (`-32601`), which is what tells us
        // the deprecated method is gone; the abstract `AgentApi` path only has the message.
        let attempt = match agent.raw_handle() {
            Some(handle) => handle
                .request(
                    "session/cancelBackgroundTask",
                    json!({"sessionId": session_id, "taskId": task_id}),
                )
                .await
                .map_err(|error| (error.code, error.message)),
            None => agent
                .request(
                    "session/cancelBackgroundTask",
                    json!({"sessionId": session_id, "taskId": task_id}),
                )
                .await
                .map_err(|message| (None, message)),
        };
        match attempt {
            Ok(result) => Ok(json!({
                "sessionId": session_id,
                "taskId": task_id,
                "cancelled": result.get("cancelled").cloned().unwrap_or(json!(false)),
                "status": result.get("status").cloned().unwrap_or(Value::Null),
                "reason": result.get("reason").cloned().unwrap_or(Value::Null),
                "path": "session/cancelBackgroundTask",
            })),
            Err((code, message))
                if code.as_deref() == Some("-32601")
                    || message.to_lowercase().contains("method not found") =>
            {
                let envelope = Host::command_envelope(
                    agent.client_id(),
                    &workspace,
                    Some(&session_id),
                    "cancelBackgroundWork",
                    json!({"workId": task_id}),
                );
                let ack = command_retry(&agent, envelope).await?;
                Ok(json!({
                    "sessionId": session_id,
                    "taskId": task_id,
                    "cancelled": true,
                    "status": "cancelled",
                    "reason": Value::Null,
                    "path": "v4/command:cancelBackgroundWork",
                    "ack": ack,
                }))
            }
            Err((_, message)) => Err(agent_error(message)),
        }
    }

    pub(crate) async fn session_file_changes(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let context = self
            .checkpoint_context(&params, CheckpointKind::Turn)
            .await?;
        let result = context
            .agent
            .request(
                "v4/conversation/fileChanges",
                context.wire_params(&context.target),
            )
            .await
            .map_err(agent_error)?;
        Ok(with_context(result, &context))
    }

    pub(crate) async fn session_rewind_preview(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let context = self
            .checkpoint_context(&params, CheckpointKind::Turn)
            .await?;
        let result = context
            .agent
            .request(
                "v4/conversation/fileRewindPreview",
                context.wire_params(&context.target),
            )
            .await
            .map_err(agent_error)?;
        Ok(with_context(result, &context))
    }

    pub(crate) async fn session_rewind(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let context = self
            .checkpoint_context(&params, CheckpointKind::Turn)
            .await?;
        let preview = context
            .agent
            .request(
                "v4/conversation/fileRewindPreview",
                context.wire_params(&context.target),
            )
            .await
            .map_err(agent_error)?;

        if preview.get("canApply").and_then(Value::as_bool) != Some(true) {
            // Not an RPC error: the UI shows exactly why the checkpoint cannot be applied
            // (external edits, bash-only changes, a missing checkpoint, …).
            return Ok(json!({
                "sessionId": context.session_id,
                "target": context.target,
                "applied": false,
                "canApply": false,
                "preview": preview,
            }));
        }

        let envelope =
            context.command("applyFileRewind", json!({"target": context.target.clone()}));
        let ack = command_retry(&context.agent, envelope).await?;
        let applied = ack
            .pointer("/result/applied")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        Ok(json!({
            "sessionId": context.session_id,
            "target": context.target,
            "applied": applied,
            "canApply": true,
            "preview": preview,
            "ack": ack,
        }))
    }

    pub(crate) async fn session_fork(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let context = self
            .checkpoint_context(&params, CheckpointKind::Assistant)
            .await?;
        let envelope = context.command("forkAssistant", json!({"target": context.target.clone()}));
        let ack = command_retry(&context.agent, envelope).await?;
        let child = ack
            .pointer("/result/sessionId")
            .and_then(Value::as_str)
            .map(String::from)
            .ok_or_else(|| {
                RpcError::internal("agent accepted forkAssistant without a child sessionId")
            })?;
        // The sidebar projects live agent sessions, so a task-index event is enough to make the
        // new child appear without a full project.tree round-trip.
        crate::methods::emit_task_index(self, &child);
        Ok(json!({
            "parentSessionId": context.session_id,
            "sessionId": child,
            "target": context.target,
            "ack": ack,
        }))
    }

    pub(crate) async fn interaction_resolve(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let interaction_id = string_param(&params, "interactionId")
            .or_else(|| string_param(&params, "requestId"))
            .ok_or_else(|| RpcError::invalid_params("interactionId is required"))?;

        let pending = {
            let state = self.state.lock().await;
            state.pending.get(&interaction_id).cloned()
        };
        let session_id = pending
            .as_ref()
            .and_then(|pending| pending.session_id.clone())
            .or_else(|| string_param(&params, "sessionId"));
        let workspace = pending
            .as_ref()
            .map(|pending| pending.workspace.clone())
            .unwrap_or_else(|| {
                self.workspace_from_params(&params)
                    .unwrap_or_else(|_| self.workspace.clone())
            });
        let answer = interaction_answer(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let envelope = Host::command_envelope(
            agent.client_id(),
            &workspace,
            session_id.as_deref(),
            "resolveInteraction",
            json!({"interactionId": interaction_id, "answer": answer}),
        );
        let ack = command_retry(&agent, envelope).await?;

        {
            let mut state = self.state.lock().await;
            state.pending.remove(&interaction_id);
        }
        self.supervisor.end_interaction().await;
        let decision = answer
            .get("optionId")
            .or_else(|| answer.get("action"))
            .and_then(Value::as_str)
            .map(String::from);
        self.bus.emit(
            events::INTERACTION_RESOLVED,
            json!({
                "interactionId": interaction_id,
                "requestId": pending.as_ref().map(|pending| pending.request_id.clone()),
                "kind": pending.as_ref().map(|pending| pending.kind.clone()),
                "sessionId": session_id,
                "decision": decision,
                "optionId": answer.get("optionId").cloned().unwrap_or(Value::Null),
                "by": "ui-1",
                "answer": answer,
            }),
        );
        Ok(json!({
            "interactionId": interaction_id,
            "accepted": true,
            "decision": decision,
            "ack": ack,
        }))
    }

    pub(crate) async fn interaction_cancel(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let mut params = match params {
            Value::Object(map) => map,
            _ => Map::new(),
        };
        params.insert("answer".into(), json!({"action": "cancel"}));
        self.interaction_resolve(Value::Object(params)).await
    }

    /// Resolve a checkpoint target + the CAS baseline (`baseRevision`/`baseLogEpoch`).
    ///
    /// The renderer normally supplies both, but the Domain RPC surface also accepts just a
    /// session and derives the newest row from `rowsRange`, so a minimal UI does not have to
    /// mirror the agent's projection bookkeeping.
    async fn checkpoint_context(
        self: &Arc<Self>,
        params: &Value,
        kind: CheckpointKind,
    ) -> Result<CheckpointContext, RpcError> {
        let session_id = string_param(params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let workspace = self.workspace_from_params(params)?;
        let agent = self.ensure_agent(&workspace).await?;

        let explicit_target = explicit_target(params);
        let base_revision = params.get("baseRevision").and_then(Value::as_i64);
        let base_log_epoch = string_param(params, "baseLogEpoch");

        let mut target = explicit_target;
        let mut rows_revision = None;
        let mut rows_epoch = None;
        if target.is_none() || base_revision.is_none() || base_log_epoch.is_none() {
            let rows = agent
                .request(
                    "v4/conversation/rowsRange",
                    json!({
                        "sessionId": session_id,
                        "limit": 100,
                        "clientMode": "desktop-continuous",
                        "workspace": Host::workspace_shape(&workspace),
                    }),
                )
                .await
                .map_err(agent_error)?;
            rows_revision = rows.get("atRevision").and_then(Value::as_i64);
            rows_epoch = rows
                .get("atLogEpoch")
                .and_then(Value::as_str)
                .map(String::from);
            if target.is_none() {
                target = select_checkpoint_target(&rows, kind);
            }
        }

        let target = target.ok_or_else(|| {
            RpcError::invalid_params("session has no checkpoint target yet (send a turn first)")
        })?;
        let base_revision = base_revision.or(rows_revision).unwrap_or(0);
        let base_log_epoch = base_log_epoch
            .or(rows_epoch)
            .ok_or_else(|| RpcError::invalid_params("baseLogEpoch is required"))?;
        Ok(CheckpointContext {
            workspace,
            agent,
            session_id,
            target,
            base_revision,
            base_log_epoch,
        })
    }
}

/// Which stable row a checkpoint command should default to when the caller sends only a session.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum CheckpointKind {
    /// File changes / rewind: the turn header (all writes in one turn).
    Turn,
    /// Fork: the completed assistant reply that starts the branch.
    Assistant,
}

struct CheckpointContext {
    workspace: std::path::PathBuf,
    agent: Arc<dyn crate::supervisor::AgentApi>,
    session_id: String,
    target: Value,
    base_revision: i64,
    base_log_epoch: String,
}

impl CheckpointContext {
    fn wire_params(&self, target: &Value) -> Value {
        json!({
            "workspace": Host::workspace_shape(&self.workspace),
            "sessionId": self.session_id.clone(),
            "target": target,
            "baseRevision": self.base_revision,
            "baseLogEpoch": self.base_log_epoch.clone(),
        })
    }

    /// v4 command envelope carrying the CAS baseline the agent requires for row-target commands.
    fn command(&self, kind: &str, payload: Value) -> Value {
        let mut envelope = Host::command_envelope(
            self.agent.client_id(),
            &self.workspace,
            Some(&self.session_id),
            kind,
            payload,
        );
        envelope["baseRevision"] = json!(self.base_revision);
        envelope["baseLogEpoch"] = json!(self.base_log_epoch);
        envelope
    }
}

fn with_context(mut result: Value, context: &CheckpointContext) -> Value {
    if let Value::Object(object) = &mut result {
        object.insert("sessionId".into(), json!(context.session_id.clone()));
        object.insert("target".into(), context.target.clone());
        object.insert("baseRevision".into(), json!(context.base_revision));
        object.insert("baseLogEpoch".into(), json!(context.base_log_epoch.clone()));
    }
    result
}

fn explicit_target(params: &Value) -> Option<Value> {
    let source = params.get("target").unwrap_or(params);
    let row_id = source.get("rowId").and_then(Value::as_i64)?;
    let entity_id = source.get("entityId").and_then(Value::as_str)?;
    if entity_id.is_empty() {
        return None;
    }
    Some(json!({"rowId": row_id, "entityId": entity_id}))
}

/// Prefer the row kind the command wants, then fall back to any row with stable identity.
fn select_checkpoint_target(rows: &Value, kind: CheckpointKind) -> Option<Value> {
    let items = rows.get("rows").and_then(Value::as_array)?;
    let preferred = match kind {
        CheckpointKind::Turn => ["turnHeader", "assistantText"],
        CheckpointKind::Assistant => ["assistantText", "turnHeader"],
    };
    for wanted in preferred {
        for row in items.iter().rev() {
            if row.get("kind").and_then(Value::as_str) != Some(wanted) {
                continue;
            }
            let Some(row_id) = row.get("rowId").and_then(Value::as_i64) else {
                continue;
            };
            let Some(entity_id) = row.get("entityId").and_then(Value::as_str) else {
                continue;
            };
            if !entity_id.is_empty() {
                return Some(json!({"rowId": row_id, "entityId": entity_id}));
            }
        }
    }
    None
}

/// v4 conversation rows → Domain RPC v1 transcript items.
///
/// One item per *renderable* row. Separator rows (`turnHeader`, `timelineMarker`,
/// `hookInvocation`) carry no user-visible text and are dropped; `rowId` stays the absolute
/// coordinate so the client's window math is unaffected.
fn transcript_items(rows: &[Value]) -> Vec<Value> {
    let mut items = Vec::with_capacity(rows.len());
    for row in rows {
        let kind = row.get("kind").and_then(Value::as_str).unwrap_or("");
        let row_id = row.get("rowId").and_then(Value::as_i64).unwrap_or(0);
        let entity_id = row
            .get("entityId")
            .and_then(Value::as_str)
            .map(String::from)
            .unwrap_or_else(|| format!("row-{row_id}"));
        let created_at = row.get("createdAt").cloned().unwrap_or(Value::Null);
        let turn_id = row.get("turnId").cloned().unwrap_or(Value::Null);
        let item = match kind {
            "turnHeader" | "timelineMarker" | "hookInvocation" => continue,
            "userInput" => json!({
                "partId": entity_id,
                "role": "user",
                "kind": "text",
                "text": row.get("text").cloned().unwrap_or(json!("")),
                "createdAt": created_at,
                "turnId": turn_id,
                "status": "complete",
            }),
            "assistantText" => json!({
                "partId": entity_id,
                "role": "assistant",
                "kind": "text",
                "text": row.get("text").cloned().unwrap_or(json!("")),
                "createdAt": created_at,
                "turnId": turn_id,
                "status": row.get("state").cloned().unwrap_or(json!("complete")),
            }),
            "reasoning" => {
                let reasoning_part_id = match row
                    .get("entityId")
                    .and_then(Value::as_str)
                    .filter(|s| !s.is_empty())
                {
                    Some(id) if row_id > 0 => format!("{id}:reasoning:{row_id}"),
                    Some(id) => format!("{id}:reasoning"),
                    None => format!("row-{row_id}"),
                };
                json!({
                    "partId": reasoning_part_id,
                    "role": "assistant",
                    "kind": "reasoning",
                    "text": row.get("text").cloned().unwrap_or(json!("")),
                    "createdAt": created_at,
                    "turnId": turn_id,
                    "status": row.get("state").cloned().unwrap_or(json!("complete")),
                })
            }
            "toolCall" => json!({
                "partId": row
                    .get("toolCallId")
                    .and_then(Value::as_str)
                    .map(String::from)
                    .unwrap_or(entity_id),
                "role": "tool",
                "kind": "toolCall",
                "text": row
                    .get("inputText")
                    .or_else(|| row.get("text"))
                    .cloned()
                    .unwrap_or(json!("")),
                "toolName": row.get("toolName").cloned().unwrap_or(Value::Null),
                "status": row.get("status").cloned().unwrap_or(json!("success")),
                "createdAt": created_at,
                "turnId": turn_id,
            }),
            "systemNote" => json!({
                "partId": entity_id,
                "role": "system",
                "kind": "system",
                "text": row.get("text").cloned().unwrap_or(json!("")),
                "createdAt": created_at,
                "turnId": turn_id,
                "status": "complete",
            }),
            "artifact" => json!({
                "partId": entity_id,
                "role": "assistant",
                "kind": "artifact",
                "text": row.get("displayName").cloned().unwrap_or(json!("")),
                "createdAt": created_at,
                "turnId": turn_id,
                "status": "complete",
            }),
            "subagent" => json!({
                "partId": entity_id,
                "role": "tool",
                "kind": "subagent",
                "text": row
                    .get("summaryText")
                    .or_else(|| row.get("prompt"))
                    .cloned()
                    .unwrap_or(json!("")),
                "toolName": row.get("agentName").cloned().unwrap_or(json!("subagent")),
                "createdAt": created_at,
                "turnId": turn_id,
                "status": "complete",
            }),
            other
                if other.to_ascii_lowercase().contains("error")
                    || row
                        .get("status")
                        .and_then(Value::as_str)
                        .is_some_and(|s| s.eq_ignore_ascii_case("error")) =>
            {
                let text = ["text", "summaryText", "displayName", "inputText"]
                    .iter()
                    .find_map(|field| {
                        row.get(*field)
                            .and_then(Value::as_str)
                            .filter(|s| !s.is_empty())
                    })
                    .unwrap_or("");
                json!({
                    "partId": entity_id,
                    "role": "system",
                    "kind": "error",
                    "text": text,
                    "createdAt": created_at,
                    "turnId": turn_id,
                    "status": "error",
                })
            }
            _ => continue,
        };
        items.push(item);
    }
    items
}

fn normalize_visibility(value: &Value) -> Value {
    // The v4 schema accepts only `foreground`/`background`; older clients sent `ui`.
    let mapped = match value
        .as_str()
        .unwrap_or("")
        .trim()
        .to_ascii_lowercase()
        .as_str()
    {
        "background" | "bg" => "background",
        _ => "foreground",
    };
    json!(mapped)
}

fn interaction_answer(params: &Value) -> Result<Value, RpcError> {
    // Canonical shape: `{interactionId, answer:{optionId|freeText|action|content}}`.
    if let Some(answer) = params.get("answer").filter(|value| value.is_object()) {
        return Ok(answer.clone());
    }
    let mut answer = Map::new();
    for key in ["optionId", "freeText", "action", "content"] {
        if let Some(value) = params.get(key) {
            answer.insert(key.into(), value.clone());
        }
    }
    // Older clients sent AskUser answers as `answers{questionId: value}`; the v4 envelope carries
    // them as `action: "accept"` + `content{...}`.
    if !answer.contains_key("content") {
        if let Some(answers) = params.get("answers").filter(|value| value.is_object()) {
            answer.insert("content".into(), answers.clone());
            answer.entry("action").or_insert_with(|| json!("accept"));
        }
    }
    if answer.is_empty() {
        return Err(RpcError::invalid_params(
            "answer or optionId/freeText/action/content is required",
        ));
    }
    Ok(Value::Object(answer))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::{test_host, test_host_with_bus};

    #[tokio::test]
    async fn turn_metrics_rpc_reports_active_then_completed() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory, _rx) =
            test_host_with_bus(home.path().to_path_buf(), workspace.path().to_path_buf());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.emit(json!({
            "method": "v4/conversation/frame",
            "params": {
                "topic": "conversation/s1",
                "frame": {"payload": {"kind": "deltas", "deltas": [
                    {"op": "state.updated", "patch": {"control": {"phase": "running"}}},
                    {"op": "row.appended", "row": {"rowId": 1, "kind": "assistantText",
                     "text": "hello world", "state": "streaming", "turnId": "t1"}}
                ]}}
            }
        }));
        tokio::time::sleep(std::time::Duration::from_millis(80)).await;

        let active = host
            .session_turn_metrics(json!({"sessionId": "s1"}))
            .await
            .unwrap();
        assert!(active["active"].is_object(), "{active}");
        assert_eq!(active["active"]["turnId"], "t1");
        assert_eq!(active["active"]["status"], "running");

        agent.emit(json!({
            "method": "v4/conversation/frame",
            "params": {
                "topic": "conversation/s1",
                "frame": {"payload": {"kind": "deltas", "deltas": [
                    {"op": "state.updated", "patch": {"control": {"phase": "completedSuccess"}}}
                ]}}
            }
        }));
        tokio::time::sleep(std::time::Duration::from_millis(80)).await;

        let done = host
            .session_turn_metrics(json!({"sessionId": "s1"}))
            .await
            .unwrap();
        assert!(done["active"].is_null(), "{done}");
        assert_eq!(done["latest"]["status"], "completed");
        assert_eq!(done["turns"].as_array().unwrap().len(), 1);
        assert!(done["latest"]["rateSummary"]
            .as_str()
            .unwrap()
            .contains("tok/s"));
    }

    #[tokio::test]
    async fn turn_metrics_rpc_without_a_session_is_empty() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let result = host.session_turn_metrics(json!({})).await.unwrap();
        assert!(result["active"].is_null());
        assert!(result["latest"].is_null());
        assert!(result["turns"].as_array().unwrap().is_empty());
    }

    #[tokio::test]
    async fn create_send_and_interrupt_use_v4_envelopes() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let created = host
            .session_create(
                json!({"workspacePath": workspace.path(), "draftSessionId": "sess_draft"}),
            )
            .await
            .unwrap();
        assert_eq!(created["sessionId"], "sess_mock");

        host.session_send(json!({"sessionId": "sess_mock", "text": "hi"}))
            .await
            .unwrap();
        host.session_interrupt(json!({"sessionId": "sess_mock"}))
            .await
            .unwrap();

        let agent = factory.agents()[0].clone();
        let commands = agent.commands.lock().unwrap().clone();
        assert_eq!(commands.len(), 3);
        assert_eq!(commands[0]["type"], "createSession");
        assert_eq!(
            commands[0]["payload"]["workspaceId"],
            json!(workspace.path().to_string_lossy())
        );
        assert_eq!(commands[1]["type"], "sendText");
        assert_eq!(commands[1]["payload"]["text"], "hi");
        assert_eq!(commands[2]["type"], "stop");
    }

    #[tokio::test]
    async fn subscribe_registers_and_unsubscribes() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let subscribed = host
            .session_subscribe(json!({"sessionId": "s1"}))
            .await
            .unwrap();
        assert_eq!(subscribed["topic"], "conversation/s1");
        assert_eq!(subscribed["mode"], "snapshot");
        let subscription_id = subscribed["subscriptionId"].as_str().unwrap().to_string();

        let result = host
            .session_unsubscribe(json!({"subscriptionId": subscription_id}))
            .await
            .unwrap();
        assert_eq!(result["unsubscribed"], true);
        assert_eq!(factory.agents()[0].requests.lock().unwrap().len(), 0);
    }

    #[tokio::test]
    async fn agent_frame_is_forwarded_with_topic() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (tx, mut rx) = tokio::sync::mpsc::unbounded_channel();
        let bus = crate::events::EventBus::new(tx);
        let config = crate::config::Config {
            home: home.path().to_path_buf(),
            workspace: workspace.path().to_path_buf(),
            disable_reaper: true,
            ..Default::default()
        };
        let factory = crate::supervisor::tests::MockFactory::new();
        let host = Host::with_factory(config, bus, factory.clone());
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();
        agent.emit(json!({
            "method": "v4/conversation/frame",
            "params": {"topic": "conversation/s1", "payload": {"kind": "snapshot"}}
        }));
        tokio::time::sleep(std::time::Duration::from_millis(50)).await;
        let event = rx.try_recv().expect("status or frame event");
        // The first event is agent.status; drain until the frame arrives.
        let mut event = event;
        for _ in 0..5 {
            if event["method"] == zcode_rpc::events::SESSION_FRAME {
                break;
            }
            event = rx.try_recv().expect("frame event");
        }
        assert_eq!(event["method"], zcode_rpc::events::SESSION_FRAME);
        assert_eq!(event["params"]["topic"], "conversation/s1");
        assert_eq!(event["params"]["payload"]["kind"], "snapshot");
    }

    #[tokio::test]
    async fn interaction_request_is_surfaced_and_resolved() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (tx, mut rx) = tokio::sync::mpsc::unbounded_channel();
        let bus = crate::events::EventBus::new(tx);
        let config = crate::config::Config {
            home: home.path().to_path_buf(),
            workspace: workspace.path().to_path_buf(),
            disable_reaper: true,
            ..Default::default()
        };
        let factory = crate::supervisor::tests::MockFactory::new();
        let host = Host::with_factory(config, bus, factory.clone());
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();
        agent.request_in(json!({
            "id": 77,
            "method": "interaction/requestPermission",
            "params": {"sessionId": "s1", "toolName": "Bash", "riskLevel": "high"}
        }));
        tokio::time::sleep(std::time::Duration::from_millis(50)).await;

        let mut requested = None;
        while let Ok(event) = rx.try_recv() {
            if event["method"] == zcode_rpc::events::INTERACTION_REQUESTED {
                requested = Some(event);
                break;
            }
        }
        let requested = requested.expect("interaction event");
        assert_eq!(requested["params"]["interactionId"], "77");
        assert_eq!(requested["params"]["kind"], "permission");
        assert_eq!(host.supervisor.pending_interactions().await, 1);

        let resolved = host
            .interaction_resolve(json!({"interactionId": "77", "optionId": "allow_once"}))
            .await
            .unwrap();
        assert_eq!(resolved["accepted"], true);
        assert_eq!(host.supervisor.pending_interactions().await, 0);
        let commands = agent.commands.lock().unwrap().clone();
        assert_eq!(commands.last().unwrap()["type"], "resolveInteraction");
        assert_eq!(
            commands.last().unwrap()["payload"]["answer"]["optionId"],
            "allow_once"
        );
    }

    #[tokio::test]
    async fn agent_exit_is_reported_and_the_slot_is_forgotten() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (tx, mut rx) = tokio::sync::mpsc::unbounded_channel();
        let bus = crate::events::EventBus::new(tx);
        let config = crate::config::Config {
            home: home.path().to_path_buf(),
            workspace: workspace.path().to_path_buf(),
            disable_reaper: true,
            ..Default::default()
        };
        let factory = crate::supervisor::tests::MockFactory::new();
        let host = Host::with_factory(config, bus, factory.clone());
        host.ensure_agent(workspace.path()).await.unwrap();
        factory.agents()[0].emit(json!({
            "method": "agent/exited",
            "params": {"status": "exit status: 1", "code": 1}
        }));
        tokio::time::sleep(std::time::Duration::from_millis(50)).await;

        let mut exited = None;
        while let Ok(event) = rx.try_recv() {
            if event["method"] == zcode_rpc::events::AGENT_STATUS
                && event["params"]["state"] == "exited"
            {
                exited = Some(event);
            }
        }
        let exited = exited.expect("agent.status exited");
        assert_eq!(exited["params"]["lastError"], "exit status: 1");
        assert_eq!(host.supervisor.status().await.state, "cold");
    }

    #[tokio::test]
    async fn rows_range_serves_the_tail_page_and_maps_v4_rows() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.respond(
            "v4/conversation/rowsRange",
            json!({
                "rows": [
                    {"rowId": 1, "kind": "userInput", "entityId": "msg_u", "text": "你好", "createdAt": 1798024000000i64},
                    {"rowId": 2, "kind": "turnHeader", "state": "completedSuccess"},
                    {"rowId": 3, "kind": "assistantText", "entityId": "msg_a", "text": "world", "state": "complete", "createdAt": 1798024001000i64},
                    {"rowId": 4, "kind": "toolCall", "toolCallId": "call_1", "toolName": "Bash", "inputText": "echo hi", "status": "success"}
                ],
                "atSeq": 9,
                "atLogEpoch": "log-1",
                "hasMore": true
            }),
        );

        let result = host
            .session_rows_range(json!({"sessionId": "s1", "limit": 200}))
            .await
            .unwrap();

        // Tail page: `beforeRowId` is omitted and the client's cap is enforced.
        let requests = factory.agents()[0].requests.lock().unwrap().clone();
        let (method, params) = requests
            .iter()
            .rev()
            .find(|(method, _)| method == "v4/conversation/rowsRange")
            .expect("rowsRange request");
        assert_eq!(method, "v4/conversation/rowsRange");
        assert_eq!(params["sessionId"], "s1");
        assert_eq!(params["limit"], 200);
        assert_eq!(params["clientMode"], "desktop-continuous");
        assert!(
            params.get("beforeRowId").is_none(),
            "tail page has no beforeRowId"
        );

        // One renderable item per row (turnHeader dropped), absolute row window, monotonic total.
        let items = result["items"].as_array().unwrap();
        assert_eq!(items.len(), 3);
        assert_eq!(items[0]["partId"], "msg_u");
        assert_eq!(items[0]["role"], "user");
        assert_eq!(items[1]["partId"], "msg_a");
        assert_eq!(items[1]["kind"], "text");
        assert_eq!(items[2]["role"], "tool");
        assert_eq!(items[2]["toolName"], "Bash");
        assert_eq!(result["rowsRange"]["start"], 1);
        assert_eq!(result["rowsRange"]["count"], 3);
        assert_eq!(result["totalRows"], 5);
        assert_eq!(result["hasMoreBefore"], true);
        assert_eq!(result["atLogEpoch"], "log-1");
    }

    #[tokio::test]
    async fn rows_range_one_turn_separates_reasoning_and_assistant_without_false_has_more() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.respond(
            "v4/conversation/rowsRange",
            json!({
                "rows": [
                    {"rowId": 1, "kind": "turnHeader", "state": "completedSuccess"},
                    {"rowId": 2, "kind": "userInput", "entityId": "msg_u", "turnId": "t1", "text": "hi"},
                    {"rowId": 3, "kind": "reasoning", "entityId": "msg_a", "turnId": "t1", "text": "think", "state": "complete"},
                    {"rowId": 4, "kind": "assistantText", "entityId": "msg_a", "turnId": "t1", "text": "hello", "state": "complete"}
                ],
                "atSeq": 4,
                "atLogEpoch": "log-1",
                "hasMore": false
            }),
        );

        let result = host
            .session_rows_range(json!({"sessionId": "s1", "limit": 200}))
            .await
            .unwrap();
        let items = result["items"].as_array().unwrap();
        assert_eq!(items.len(), 3);
        let ids: std::collections::HashSet<&str> = items
            .iter()
            .filter_map(|item| item["partId"].as_str())
            .collect();
        assert_eq!(ids.len(), 3, "user, reasoning, and assistantText must have distinct partIds");
        assert_eq!(items[0]["partId"], "msg_u");
        assert_eq!(items[1]["partId"], "msg_a:reasoning:3");
        assert_eq!(items[1]["kind"], "reasoning");
        assert_eq!(items[1]["turnId"], "t1");
        assert_eq!(items[2]["partId"], "msg_a");
        assert_eq!(items[2]["kind"], "text");
        assert_eq!(items[2]["turnId"], "t1");
        assert_eq!(result["hasMoreBefore"], false, "single-turn session starting at rowId 2 has no older page");
    }

    #[test]
    fn transcript_items_preserves_system_note_error_and_tool_text_fallback() {
        let items = transcript_items(&[
            json!({"rowId": 1, "kind": "toolCall", "toolCallId": "tc1", "toolName": "Read", "text": "README.md", "status": "success"}),
            json!({"rowId": 2, "kind": "systemNote", "entityId": "sys1", "text": "compacted"}),
            json!({"rowId": 3, "kind": "turnError", "entityId": "err1", "text": "timeout", "status": "error"}),
        ]);
        assert_eq!(items.len(), 3);
        assert_eq!(items[0]["text"], "README.md");
        assert_eq!(items[1]["role"], "system");
        assert_eq!(items[1]["kind"], "system");
        assert_eq!(items[1]["text"], "compacted");
        assert_eq!(items[2]["role"], "system");
        assert_eq!(items[2]["kind"], "error");
        assert_eq!(items[2]["text"], "timeout");
    }

    #[tokio::test]
    async fn rows_range_forwards_before_row_id_and_clamps_the_limit() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.session_rows_range(json!({"sessionId": "s1", "beforeRowId": 40, "limit": 9999}))
            .await
            .unwrap();
        let requests = factory.agents()[0].requests.lock().unwrap().clone();
        let (_, params) = requests
            .iter()
            .rev()
            .find(|(method, _)| method == "v4/conversation/rowsRange")
            .unwrap();
        assert_eq!(params["beforeRowId"], 40);
        assert_eq!(params["limit"], 300, "client-side resident cap");
    }

    #[tokio::test]
    async fn legacy_session_messages_alias_hits_rows_range() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let (result, _) = host
            .dispatch(
                "session.messages",
                json!({"sessionId": "s1", "rowsRange": {"start": 7}, "limit": 50}),
            )
            .await;
        result.unwrap();
        let requests = factory.agents()[0].requests.lock().unwrap().clone();
        let (method, params) = requests
            .iter()
            .rev()
            .find(|(method, _)| method == "v4/conversation/rowsRange")
            .unwrap();
        assert_eq!(method, "v4/conversation/rowsRange");
        assert_eq!(
            params["beforeRowId"], 7,
            "absolute rowsRange window maps to beforeRowId"
        );
    }

    #[tokio::test]
    async fn subscribe_maps_ui_visibility_to_foreground() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.session_subscribe(json!({"sessionId": "s1", "visibility": "ui"}))
            .await
            .unwrap();
        let subscriptions = factory.agents()[0].subscriptions.lock().unwrap().clone();
        let (topic, extra) = subscriptions.last().expect("subscription");
        assert_eq!(topic, "conversation/s1");
        assert_eq!(
            extra.as_ref().unwrap()["visibility"],
            "foreground",
            "legacy `ui` visibility is mapped to the v4 enum"
        );
    }

    #[tokio::test]
    async fn session_set_renames_and_emits_the_title_event() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (tx, mut rx) = tokio::sync::mpsc::unbounded_channel();
        let bus = crate::events::EventBus::new(tx);
        let config = crate::config::Config {
            home: home.path().to_path_buf(),
            workspace: workspace.path().to_path_buf(),
            disable_reaper: true,
            ..Default::default()
        };
        let factory = crate::supervisor::tests::MockFactory::new();
        let host = Host::with_factory(config, bus, factory.clone());

        let result = host
            .session_set(json!({"sessionId": "s1", "title": "新标题"}))
            .await
            .unwrap();
        assert_eq!(result["title"], "新标题");

        let commands = factory.agents()[0].commands.lock().unwrap().clone();
        assert_eq!(commands.last().unwrap()["type"], "renameSession");
        assert_eq!(commands.last().unwrap()["payload"]["title"], "新标题");

        let mut title = None;
        while let Ok(event) = rx.try_recv() {
            if event["method"] == zcode_rpc::events::SESSION_TITLE {
                title = Some(event);
            }
        }
        let title = title.expect("evt.session.title");
        assert_eq!(title["params"]["sessionId"], "s1");
        assert_eq!(title["params"]["title"], "新标题");
    }

    #[tokio::test]
    async fn session_set_requires_a_target() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host
            .session_set(json!({"sessionId": "s1"}))
            .await
            .unwrap_err();
        assert_eq!(error.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }

    fn checkpoint_rows() -> Value {
        json!({
            "rows": [
                {"rowId": 3, "kind": "assistantText", "entityId": "msg_a", "text": "done"},
                {"rowId": 9, "kind": "turnHeader", "entityId": "turn_9", "state": "completedSuccess"}
            ],
            "atSeq": 12,
            "atRevision": 42,
            "atLogEpoch": "log-7",
            "hasMore": false
        })
    }

    #[tokio::test]
    async fn file_changes_derives_the_turn_target_and_cas_baseline() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.respond("v4/conversation/rowsRange", checkpoint_rows());
        agent.respond(
            "v4/conversation/fileChanges",
            json!({
                "files": 1, "additions": 3, "deletions": 1,
                "items": [{"path": "src/lib.rs", "additions": 3, "deletions": 1,
                            "writeCount": 1, "toolNames": ["Edit"], "patches": []}]
            }),
        );

        let result = host
            .session_file_changes(json!({"sessionId": "s1"}))
            .await
            .unwrap();
        assert_eq!(result["files"], 1);
        assert_eq!(result["target"]["entityId"], "turn_9");
        assert_eq!(result["baseRevision"], 42);

        let requests = factory.agents()[0].requests.lock().unwrap().clone();
        let (_, params) = requests
            .iter()
            .find(|(method, _)| method == "v4/conversation/fileChanges")
            .unwrap();
        assert_eq!(params["sessionId"], "s1");
        assert_eq!(params["target"]["rowId"], 9);
        assert_eq!(params["baseRevision"], 42);
        assert_eq!(params["baseLogEpoch"], "log-7");
    }

    #[tokio::test]
    async fn rewind_preview_reports_blocked_checkpoints_without_commands() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.respond("v4/conversation/rowsRange", checkpoint_rows());
        let preview = json!({
            "canApply": false,
            "ignoredFiles": [],
            "safeFiles": [],
            "unsafeFiles": [{"path": "src/lib.rs", "reason": "external_modified", "operationCount": 1, "toolNames": ["Edit"]}]
        });
        agent.respond("v4/conversation/fileRewindPreview", preview.clone());

        let result = host
            .session_rewind(json!({"sessionId": "s1"}))
            .await
            .unwrap();
        assert_eq!(result["applied"], false);
        assert_eq!(result["preview"]["canApply"], false);
        assert_eq!(
            result["preview"]["unsafeFiles"][0]["reason"],
            "external_modified"
        );
        assert!(factory.agents()[0].commands.lock().unwrap().is_empty());
    }

    #[tokio::test]
    async fn rewind_applies_the_checkpoint_through_apply_file_rewind() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.respond("v4/conversation/rowsRange", checkpoint_rows());
        agent.respond("v4/conversation/fileRewindPreview", json!({
            "canApply": true,
            "ignoredFiles": [],
            "safeFiles": [{"path": "src/lib.rs", "action": "restore", "operationCount": 1, "toolNames": ["Edit"]}],
            "unsafeFiles": []
        }));
        agent.respond_command(json!({
            "status": "accepted",
            "result": {"type": "applyFileRewind", "applied": true, "response": "restored"}
        }));

        let result = host
            .session_rewind(json!({"sessionId": "s1"}))
            .await
            .unwrap();
        assert_eq!(result["applied"], true);
        let commands = agent.commands.lock().unwrap().clone();
        let command = commands.last().unwrap();
        assert_eq!(command["type"], "applyFileRewind");
        assert_eq!(command["payload"]["target"]["entityId"], "turn_9");
        assert_eq!(command["baseRevision"], 42);
        assert_eq!(command["baseLogEpoch"], "log-7");
    }

    #[tokio::test]
    async fn fork_prefers_the_assistant_row_and_emits_a_task_index_event() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (tx, mut rx) = tokio::sync::mpsc::unbounded_channel();
        let bus = crate::events::EventBus::new(tx);
        let config = crate::config::Config {
            home: home.path().to_path_buf(),
            workspace: workspace.path().to_path_buf(),
            disable_reaper: true,
            ..Default::default()
        };
        let factory = crate::supervisor::tests::MockFactory::new();
        let host = Host::with_factory(config, bus, factory.clone());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.respond("v4/conversation/rowsRange", checkpoint_rows());

        let result = host.session_fork(json!({"sessionId": "s1"})).await.unwrap();
        assert_eq!(result["parentSessionId"], "s1");
        assert_eq!(result["sessionId"], "sess_mock");
        assert_eq!(result["target"]["entityId"], "msg_a");

        let commands = agent.commands.lock().unwrap().clone();
        let command = commands.last().unwrap();
        assert_eq!(command["type"], "forkAssistant");
        assert_eq!(command["baseRevision"], 42);
        assert_eq!(command["baseLogEpoch"], "log-7");

        let mut changed = None;
        while let Ok(event) = rx.try_recv() {
            if event["method"] == zcode_rpc::events::TASK_INDEX {
                changed = Some(event);
            }
        }
        let changed = changed.expect("evt.task.index");
        assert_eq!(changed["params"]["changedTaskIds"][0], "sess_mock");
    }

    #[tokio::test]
    async fn resync_uses_the_registered_subscription_and_base_cursor() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let subscribed = host
            .session_subscribe(json!({"sessionId": "s1"}))
            .await
            .unwrap();
        let subscription_id = subscribed["subscriptionId"].as_str().unwrap().to_string();
        let agent = factory.agents()[0].clone();
        agent.respond(
            "v4/conversation/resync",
            json!({
                "ack": {"subscriptionId": "sub-conversation/s1", "mode": "resume", "logEpoch": "e1"}
            }),
        );

        let result = host
            .session_resync(json!({
                "sessionId": "s1",
                "subscriptionId": subscription_id,
                "logEpoch": "e1",
                "fromSeq": 8,
                "forceSnapshot": false
            }))
            .await
            .unwrap();
        assert_eq!(result["mode"], "resume");
        assert_eq!(result["subscriptionId"], subscription_id);

        let requests = agent.requests.lock().unwrap().clone();
        let (method, params) = requests
            .iter()
            .find(|(method, _)| method == "v4/conversation/resync")
            .unwrap();
        assert_eq!(method, "v4/conversation/resync");
        assert_eq!(params["subscriptionId"], "sub-conversation/s1");
        assert_eq!(params["topic"], "conversation/s1");
        assert_eq!(params["base"]["logEpoch"], "e1");
        assert_eq!(params["base"]["seq"], 7);
        assert_eq!(params["forceSnapshot"], false);
    }

    #[tokio::test]
    async fn resync_without_an_active_subscription_is_an_invalid_param() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host
            .session_resync(json!({"sessionId": "s1"}))
            .await
            .unwrap_err();
        assert_eq!(error.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }
}
