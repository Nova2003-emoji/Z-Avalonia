//! Hostd state machine: agent lifecycle, event pump, subscriptions and shared projections.

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

use serde_json::{json, Value};
use tokio::sync::{broadcast, Mutex};
use zcode_core::event::EventSink;
use zcode_core::oauth::OAuthState;
use zcode_rpc::{events, InteractionRequested, RpcError};

use crate::config::Config;
use crate::events::EventBus;
use crate::supervisor::{
    AgentApi, AgentFactory, ProcessAgentFactory, Supervisor, SupervisorConfig,
};

#[derive(Debug)]
pub(crate) struct Subscription {
    pub topic: String,
    pub session_id: Option<String>,
    pub workspace: PathBuf,
    pub agent_subscription_id: String,
}

#[derive(Debug, Clone)]
pub(crate) struct PendingInteraction {
    pub request_id: String,
    pub kind: String,
    pub session_id: Option<String>,
    pub workspace: PathBuf,
}

#[derive(Default)]
pub(crate) struct SessionState {
    pub subscriptions: HashMap<String, Subscription>,
    pub index: HashMap<String, Value>,
    pub pending: HashMap<String, PendingInteraction>,
    pub next_subscription: u64,
    /// `sessionId → title` from `sessions-index` frames; used for notification text.
    pub titles: HashMap<String, String>,
    /// Per-session projections lifted from conversation snapshots (M6.3). They keep the
    /// slash-command catalog, todo plan, background works and workspace trust review readable
    /// without re-subscribing or re-reading a full snapshot.
    pub projections: HashMap<String, SessionProjection>,
    /// Live turn telemetry (M7.0b), one tracker per session while a turn runs.
    pub turn_trackers: HashMap<String, crate::telemetry::TurnMetricsTracker>,
    /// Completed turn snapshots, newest first (capped per session).
    pub turn_history: HashMap<String, Vec<crate::telemetry::TurnMetrics>>,
    /// Session-level model selection (`{providerId, modelId, options}`) confirmed by
    /// `createSession` / `switchModelConfig`. `sendText` must reuse it instead of the profile
    /// default, otherwise a session switched to another model silently flips back on send.
    pub session_models: HashMap<String, Value>,
    /// Titles requested for a draft session the agent has not persisted yet; applied after the
    /// first accepted `sendText`.
    pub pending_titles: HashMap<String, String>,
}

/// The subset of a v4 conversation snapshot hostd re-publishes as typed Domain RPC answers.
#[derive(Debug, Clone, Default)]
pub(crate) struct SessionProjection {
    /// `snapshot.slashCommands` — the agent's `/` catalog (`{name, description, inputHint, source}`).
    pub slash_commands: Vec<Value>,
    /// `snapshot.plan` — `{items:[{id, content, status}], updatedAt}` or null.
    pub plan: Value,
    /// `snapshot.backgroundWorks` — bash/subagent/workflow summaries with their `workId`.
    pub background_works: Vec<Value>,
    /// `snapshot.workspaceHookAdmission` — `{pendingCount, bundleDigest, workspaceIdentity?}`.
    pub hook_admission: Value,
    /// Pending `workspaceHookReview` interaction payload, including the review flow identity and
    /// `bundleDigest` needed to answer it. Kept verbatim: it is the agent's own review request.
    pub hook_review: Option<Value>,
    /// `snapshot.workspaceMcpAdmission` — `{pendingCount, bundleDigest, workspaceIdentity?}`.
    pub mcp_admission: Value,
}

/// What the (single) UI client currently shows. hostd cannot see the window, so the client
/// reports focus with `notification.focus`; notifications are only raised for turns that finish
/// in another session or while the window is inactive.
pub(crate) struct NotificationState {
    pub session_id: Option<String>,
    pub focused: bool,
    /// `kind:dedupe → last raised` — throttles duplicate bursts (agent re-sends, retries).
    pub recent: HashMap<String, Instant>,
}

impl Default for NotificationState {
    fn default() -> Self {
        Self {
            session_id: None,
            focused: true,
            recent: HashMap::new(),
        }
    }
}

pub struct Host {
    pub config: Config,
    pub home: PathBuf,
    pub workspace: PathBuf,
    pub host_state: Arc<zcode_core::hostsvc::HostState>,
    pub supervisor: Arc<Supervisor>,
    pub bus: Arc<EventBus>,
    pub oauth: Arc<OAuthState>,
    /// Local PTY manager: every terminal is `portable-pty` (Linux PTY / Windows ConPTY) and
    /// emits `evt.pty.data`/`evt.pty.exit` through the same event bus as everything else.
    pub pty: Arc<zcode_core::terminal::Manager>,
    /// Workspace file watchers (`fs.watch`). `host.shutdown` stops every poller.
    pub watchers: Arc<zcode_core::filewatch::Manager>,
    /// SSH remote workspaces (M6.2), persisted per profile in `remote-state.json`.
    pub remote: Arc<zcode_core::remote::RemoteManager>,
    pub(crate) state: Mutex<SessionState>,
    pub(crate) notifications: Mutex<NotificationState>,
    pub(crate) started: Instant,
    pub(crate) shutdown: AtomicBool,
    /// Monotonic revision for the Git panel; bumped by every mutating `git.*` call.
    pub(crate) git_revision: AtomicU64,
    start_lock: Mutex<()>,
}

impl Host {
    pub fn new(config: Config, bus: Arc<EventBus>) -> Arc<Self> {
        Self::with_factory(config, bus, Arc::new(ProcessAgentFactory))
    }

    pub fn with_factory(
        config: Config,
        bus: Arc<EventBus>,
        factory: Arc<dyn AgentFactory>,
    ) -> Arc<Self> {
        let supervisor = Supervisor::new(
            config.home.clone(),
            config.workspace.clone(),
            SupervisorConfig {
                mode: config.mode,
                idle_ttl: config.idle_ttl,
                grace: config.grace,
                min_age: config.idle_ttl.min(Duration::from_secs(30)),
                busy_hold: Duration::from_secs(90),
            },
            factory,
        );
        let reaper_enabled = !config.disable_reaper;
        let home = config.home.clone();
        let workspace = config.workspace.clone();
        let host_state = Arc::new(zcode_core::hostsvc::HostState::new(
            home.clone(),
            workspace.clone(),
        ));
        let oauth = Arc::new(OAuthState::new(
            zcode_core::credsec::CredentialStore::resolve(&home),
        ));
        let sink: zcode_core::event::SharedSink = bus.clone();
        let pty = Arc::new(zcode_core::terminal::Manager::new(sink.clone()));
        let watchers = Arc::new(zcode_core::filewatch::Manager::new(sink.clone()));
        // SSH remote workspaces (M6.2): headless port, per-profile `remote-state.json`.
        let remote = zcode_core::remote::RemoteManager::new(
            sink,
            Arc::new(zcode_core::remote::HeadlessPort),
            Some(home.join("remote-state.json")),
        );
        let host = Arc::new(Self {
            config,
            home,
            workspace,
            host_state,
            supervisor,
            bus,
            oauth,
            pty,
            watchers,
            remote,
            state: Mutex::new(SessionState::default()),
            notifications: Mutex::new(NotificationState::default()),
            started: Instant::now(),
            shutdown: AtomicBool::new(false),
            git_revision: AtomicU64::new(1),
            start_lock: Mutex::new(()),
        });
        if reaper_enabled {
            host.spawn_reaper();
        }
        host.spawn_status_heartbeat();
        if !host.config.disable_automation {
            host.spawn_automation_scheduler();
        }
        // Start-up reconnect: honor the persisted `remoteStartupAutoReconnectEnabled` once.
        {
            let remote = host.remote.clone();
            tokio::spawn(async move { remote.maybe_startup_reconnect().await });
        }
        host
    }

    /// Idle reaper owned by the host so a reap can publish `evt.agent.status = cold` (the agent
    /// process disappearing on its own only reports through `agent/exited`, which a graceful
    /// shutdown does not emit).
    fn spawn_reaper(self: &Arc<Self>) {
        let host = self.clone();
        tokio::spawn(async move {
            let mut ticker = tokio::time::interval(Duration::from_secs(15));
            loop {
                ticker.tick().await;
                let reaped = host.supervisor.reap_idle().await;
                if reaped > 0 {
                    eprintln!("[hostd] idle reaper: {reaped} agent(s) stopped");
                    host.emit_agent_status().await;
                }
            }
        });
    }

    pub fn epoch(&self) -> &str {
        self.bus.epoch()
    }

    /// 10 s `evt.agent.status` heartbeat (M6.4). It always reports the supervisor's live state —
    /// `cold` once the idle reaper stopped the agent — plus hostd's own memory. The ticker exits
    /// on `host.shutdown`, so it never delays process exit.
    fn spawn_status_heartbeat(self: &Arc<Self>) {
        let host = self.clone();
        tokio::spawn(async move {
            let mut ticker = tokio::time::interval(Duration::from_secs(10));
            ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
            // `interval` fires immediately; the first heartbeat should be one period later so a
            // fresh handshake is not interleaved with an unsolicited `evt.agent.status`.
            ticker.tick().await;
            loop {
                ticker.tick().await;
                if host.shutdown.load(Ordering::SeqCst) {
                    break;
                }
                host.emit_agent_status().await;
            }
        });
    }

    /// Automation scheduler. Claims due rows every 15 s and dispatches each through the agent;
    /// the storage/schedule math lives in `zcode_core::automation`. Startup also releases claims
    /// left by a previous host process so nothing is stuck in `running`.
    fn spawn_automation_scheduler(self: &Arc<Self>) {
        let host = self.clone();
        tokio::spawn(async move {
            match zcode_core::automation::recover_stale_runs(&host.home) {
                Ok(0) => {}
                Ok(recovered) => {
                    eprintln!("[hostd] automation: recovered {recovered} stale claim(s)")
                }
                Err(error) => eprintln!("[hostd] automation: stale-claim recovery failed: {error}"),
            }
            let mut ticker = tokio::time::interval(Duration::from_secs(15));
            ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
            loop {
                ticker.tick().await;
                if host.shutdown.load(Ordering::SeqCst) {
                    break;
                }
                host.automation_tick().await;
            }
        });
    }

    pub(crate) async fn automation_tick(self: &Arc<Self>) {
        let due =
            match zcode_core::automation::claim_due(&self.home, zcode_core::automation::now_ms()) {
                Ok(due) => due,
                Err(error) => {
                    eprintln!("[hostd] automation: claim_due failed: {error}");
                    return;
                }
            };
        for (automation, run) in due {
            let automation_id = automation
                .get("automationId")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string();
            let title = automation
                .get("title")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string();
            let workspace = automation
                .get("workspacePath")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string();
            let run_id = run
                .get("runId")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string();
            let agent = match self.ensure_agent(Path::new(&workspace)).await {
                Ok(agent) => agent,
                Err(error) => {
                    zcode_core::automation::abandon_run(
                        &self.home,
                        &automation_id,
                        &run_id,
                        "schedule",
                        &format!("agent unavailable: {}", error.message),
                    );
                    self.emit_automation_updated(&automation_id, "dispatch_failed");
                    continue;
                }
            };
            let Some(raw) = agent.raw_handle().map(std::sync::Arc::new) else {
                zcode_core::automation::abandon_run(
                    &self.home,
                    &automation_id,
                    &run_id,
                    "schedule",
                    "agent handle unavailable",
                );
                self.emit_automation_updated(&automation_id, "dispatch_failed");
                continue;
            };
            self.emit_automation_updated(&automation_id, "run");
            let automation = self.complete_model_selection(&agent, automation);
            let host = self.clone();
            tokio::spawn(async move {
                zcode_core::automation::dispatch_run(
                    raw,
                    host.home.clone(),
                    automation,
                    run_id.clone(),
                    "schedule".to_string(),
                )
                .await;
                host.after_automation_run(&automation_id, &title, &run_id)
                    .await;
            });
        }
    }

    /// Publish the outcome of one dispatched run: the automation revision, the sidebar index and
    /// (for a successful unattended turn) a desktop notification.
    pub(crate) async fn after_automation_run(
        self: &Arc<Self>,
        automation_id: &str,
        title: &str,
        run_id: &str,
    ) {
        let run = zcode_core::automation::get_run(&self.home, run_id)
            .ok()
            .flatten();
        let session_id = run
            .as_ref()
            .and_then(|run| run.get("sessionId"))
            .and_then(Value::as_str)
            .map(String::from);
        let succeeded = run
            .as_ref()
            .and_then(|run| run.get("outcome"))
            .and_then(Value::as_str)
            == Some("succeeded");
        let run_workspace = run
            .as_ref()
            .and_then(|run| run.get("workspaceKey"))
            .and_then(Value::as_str)
            .filter(|path| !path.trim().is_empty())
            .map(std::path::PathBuf::from);
        self.emit_automation_updated(automation_id, "finished");
        if let Some(session_id) = session_id.clone() {
            crate::methods::emit_task_index(self, &session_id);
        }
        if succeeded {
            self.emit_task_notification(
                "automation_completed",
                run_id,
                if title.is_empty() {
                    "定时任务"
                } else {
                    title
                },
                "定时任务已完成",
                session_id,
                run_workspace.as_deref(),
            )
            .await;
        }
    }

    pub(crate) fn emit_automation_updated(&self, automation_id: &str, reason: &str) {
        self.bus.emit(
            events::AUTOMATION_UPDATED,
            json!({"automationId": automation_id, "reason": reason}),
        );
    }

    /// Apply the client's current focus. Returns the state hostd will use for notifications.
    pub async fn set_notification_focus(&self, session_id: Option<String>, focused: bool) -> Value {
        let mut state = self.notifications.lock().await;
        state.session_id = session_id.filter(|id| !id.trim().is_empty());
        state.focused = focused;
        json!({"sessionId": state.session_id, "focused": state.focused})
    }

    async fn session_title(&self, session_id: &str) -> Option<String> {
        let state = self.state.lock().await;
        state.titles.get(session_id).cloned()
    }

    /// Emit `evt.notification.task` when this completion/prompt is not already on screen, with a
    /// short per-key throttle so an agent retry cannot spam the desktop.
    pub(crate) async fn emit_task_notification(
        &self,
        kind: &str,
        dedupe: &str,
        title: &str,
        body: &str,
        session_id: Option<String>,
        workspace: Option<&Path>,
    ) {
        let key = format!("{kind}:{dedupe}");
        {
            let mut state = self.notifications.lock().await;
            let same_session = session_id.is_some() && state.session_id == session_id;
            if state.focused && (same_session || session_id.is_none()) {
                return;
            }
            if let Some(last) = state.recent.get(&key) {
                if last.elapsed() < Duration::from_secs(10) {
                    return;
                }
            }
            if state.recent.len() > 128 {
                state
                    .recent
                    .retain(|_, at| at.elapsed() < Duration::from_secs(120));
            }
            state.recent.insert(key, Instant::now());
        }

        let workspace = workspace
            .map(|path| path.to_string_lossy().to_string())
            .or_else(|| {
                self.workspace
                    .to_str()
                    .map(str::to_string)
                    .filter(|path| !path.is_empty())
            })
            .unwrap_or_default();
        let id = format!(
            "{kind}-{}-{}",
            zcode_core::automation::now_ms(),
            uuid::Uuid::new_v4().simple()
        );
        self.bus.emit(
            events::NOTIFICATION_TASK,
            json!({
                "id": id,
                "kind": kind,
                "title": title,
                "body": body,
                "taskId": session_id.clone(),
                "sessionId": session_id,
                "workspacePath": workspace,
            }),
        );
    }

    pub async fn shutdown(&self) {
        self.shutdown.store(true, Ordering::SeqCst);
        // Kill every PTY child before the bus closes so no shell outlives hostd. The manager's
        // Drop is a second line of defence, but shutdown must not wait for process teardown.
        self.pty.close_all();
        self.watchers.stop_all();
        // Close every SSH tunnel this process owns; the remote core keeps running.
        self.remote.shutdown().await;
        self.bus.close();
        self.supervisor.shutdown_all().await;
    }

    /// Spawn (if needed) and return a ready agent. A newly started process gets its event pump
    /// installed before any caller can subscribe, so no frame is lost to a late receiver.
    pub async fn ensure_agent(
        self: &Arc<Self>,
        workspace: &Path,
    ) -> Result<Arc<dyn AgentApi>, RpcError> {
        let _guard = self.start_lock.lock().await;
        let (agent, started) = self.supervisor.ensure(workspace).await.map_err(|error| {
            eprintln!("[hostd] agent start failed: {error}");
            RpcError::domain(
                zcode_rpc::error_codes::AGENT_UNAVAILABLE,
                error,
                "agent.start_failed",
                true,
                Some(1000),
            )
        })?;
        if started {
            self.start_pump(agent.clone());
            self.resubscribe(agent.clone()).await;
            self.emit_agent_status().await;
        }
        Ok(agent)
    }

    pub async fn current_agent(&self) -> Option<Arc<dyn AgentApi>> {
        self.supervisor.current().await
    }

    pub async fn emit_agent_status(&self) {
        let status = self.supervisor.status().await;
        if let Ok(mut value) = serde_json::to_value(status) {
            let stat = crate::metrics::read_self();
            if let Some(object) = value.as_object_mut() {
                object.insert("hostRssMb".into(), json!(stat.rss_mb));
                object.insert("hostPrivateMb".into(), json!(stat.private_mb));
                object.insert("hostThreads".into(), json!(stat.threads));
                object.insert(
                    "at".into(),
                    json!(std::time::SystemTime::now()
                        .duration_since(std::time::UNIX_EPOCH)
                        .map(|duration| duration.as_millis() as u64)
                        .unwrap_or(0)),
                );
            }
            self.bus.emit(events::AGENT_STATUS, value);
        }
    }

    fn start_pump(self: &Arc<Self>, agent: Arc<dyn AgentApi>) {
        let host = self.clone();
        let mut notifications = agent.events();
        let mut requests = agent.requests();
        tokio::spawn(async move {
            let mut exited = false;
            let mut watchdog = tokio::time::interval(Duration::from_secs(2));
            loop {
                tokio::select! {
                    _ = watchdog.tick() => {
                        // The pump owns an Arc to the agent, which keeps its notification sender
                        // alive. Without a liveness check a reaped agent would leave this task
                        // parked forever and the UI would never see `evt.agent.status = cold`.
                        let current = host.supervisor.current().await;
                        let still_current = current
                            .map(|current| Arc::ptr_eq(&current, &agent))
                            .unwrap_or(false);
                        if !still_current {
                            break;
                        }
                    }
                    event = notifications.recv() => match event {
                        Ok(message) => {
                            if message.get("method").and_then(Value::as_str) == Some("agent/exited") {
                                exited = true;
                                host.emit_agent_exited(message.get("params")).await;
                                break;
                            }
                            host.on_agent_event(&message).await;
                        }
                        Err(broadcast::error::RecvError::Lagged(skipped)) => {
                            eprintln!("[hostd] agent event lag: skipped {skipped} notification(s)");
                        }
                        Err(broadcast::error::RecvError::Closed) => break,
                    },
                    request = requests.recv() => match request {
                        Ok(message) => host.on_agent_request(&message).await,
                        Err(broadcast::error::RecvError::Lagged(skipped)) => {
                            eprintln!("[hostd] agent request lag: skipped {skipped} request(s)");
                        }
                        Err(broadcast::error::RecvError::Closed) => break,
                    },
                }
            }
            host.supervisor.forget(&agent).await;
            if !exited {
                host.emit_agent_status().await;
            }
            eprintln!("[hostd] agent stream closed");
        });
    }

    async fn emit_agent_exited(&self, params: Option<&Value>) {
        let mut status = self.supervisor.status().await;
        status.state = "exited".into();
        status.last_error = params
            .and_then(|params| params.get("status"))
            .and_then(Value::as_str)
            .map(String::from);
        if let Ok(value) = serde_json::to_value(status) {
            self.bus.emit(events::AGENT_STATUS, value);
        }
    }

    async fn on_agent_event(&self, message: &Value) {
        let method = message.get("method").and_then(Value::as_str).unwrap_or("");
        // `v4/conversation/contextCompositionChanged` is a live-only notification carrying just
        // the session and its new revision; clients re-read `session.contextComposition`.
        if method == "v4/conversation/contextCompositionChanged" {
            let params = message.get("params").cloned().unwrap_or(Value::Null);
            let Some(session_id) = params
                .get("sessionId")
                .and_then(Value::as_str)
                .map(String::from)
            else {
                return;
            };
            self.bus.emit(
                events::SESSION_CONTEXT_COMPOSITION,
                json!({
                    "sessionId": session_id,
                    "revision": params.get("revision").cloned().unwrap_or(Value::Null),
                }),
            );
            return;
        }
        if method != "v4/conversation/frame" {
            return;
        }
        let Some(params) = message.get("params").filter(|value| value.is_object()) else {
            return;
        };
        let topic = params.get("topic").and_then(Value::as_str).unwrap_or("");

        if topic.starts_with("sessions-index/") {
            let mut state = self.state.lock().await;
            state.index.insert(topic.to_string(), params.clone());
            for entry in index_entries(params) {
                if let (Some(session_id), Some(title)) = (
                    entry.get("sessionId").and_then(Value::as_str),
                    entry.get("title").and_then(Value::as_str),
                ) {
                    if !title.is_empty() {
                        state
                            .titles
                            .insert(session_id.to_string(), title.to_string());
                    }
                }
            }
            drop(state);
            // The client consumes `revision/upserted/removed` directly; `frame` stays for
            // diagnostics/replay fixtures.
            let mut envelope = json!({"topic": topic, "frame": params});
            if let Value::Object(index) = index_summary(params) {
                if let Some(object) = envelope.as_object_mut() {
                    for (key, value) in index {
                        object.insert(key, value);
                    }
                }
            }
            self.bus.emit(events::SESSION_INDEX, envelope);
            self.emit_index_titles(params);
            return;
        }

        // The agent nests the v4 wire frame under `frame` (`params.frame.payload`, …). Domain RPC
        // v1 flattens it so the client parses one stable shape (docs/RPC-ALIGNMENT.md §4).
        let frame = params.get("frame").filter(|value| value.is_object());
        let source = frame.unwrap_or(params);
        let payload = source.get("payload").cloned().unwrap_or(Value::Null);
        // M7.0b: fold the payload into the turn tracker before forwarding, so a 500 ms throttled
        // `evt.session.turnMetrics` frame lands next to the transcript deltas it describes.
        if let Some(session_id) = topic.strip_prefix("conversation/") {
            self.observe_turn_payload(session_id, &payload).await;
        }
        // M6.3: snapshots also feed `commands.query`/`session.plans`/`session.backgroundBashOutput`
        // and the workspace trust review. The projection keeps only the small fields, never rows.
        if payload.get("kind").and_then(Value::as_str) == Some("snapshot") {
            if let Some(session_id) = topic.strip_prefix("conversation/") {
                if let Some(snapshot) = payload.get("snapshot").filter(|value| value.is_object()) {
                    self.record_projection(session_id, snapshot).await;
                }
            }
        }
        let from_seq = source
            .get("fromSeq")
            .filter(|value| !value.is_null())
            .cloned()
            .unwrap_or_else(|| json!(0));
        let to_seq = source
            .get("toSeq")
            .filter(|value| !value.is_null())
            .cloned()
            .or_else(|| params.get("seq").filter(|value| !value.is_null()).cloned())
            .unwrap_or_else(|| from_seq.clone());
        let subscription_id = params
            .get("subscriptionId")
            .or_else(|| source.get("subscriptionId"))
            .cloned()
            .unwrap_or(Value::Null);
        // Busy = a turn is running. Frames carry the authoritative `control.phase`; using it
        // (instead of "any frame means busy") keeps `idle_ttl` meaningful after a turn ends.
        let mut turn_completed = false;
        if let Some(deltas) = payload.get("deltas").and_then(Value::as_array) {
            for op in deltas {
                if op.get("op").and_then(Value::as_str) != Some("state.updated") {
                    continue;
                }
                let phase = op
                    .pointer("/patch/control/phase")
                    .and_then(Value::as_str)
                    .unwrap_or("");
                match phase {
                    "running" => self.supervisor.mark_busy().await,
                    "" | "draft" => {}
                    other => {
                        if other == "completedSuccess" {
                            turn_completed = true;
                        }
                        self.supervisor.mark_idle().await;
                    }
                }
            }
        }
        self.bus.emit(
            events::SESSION_FRAME,
            json!({
                "topic": topic,
                "subscriptionId": subscription_id,
                "fromSeq": from_seq,
                "toSeq": to_seq,
                "deliveryKind": params.get("deliveryKind").cloned().unwrap_or(Value::Null),
                "payload": payload,
            }),
        );

        if turn_completed {
            if let Some(session_id) = topic.strip_prefix("conversation/") {
                let title = self
                    .session_title(session_id)
                    .await
                    .unwrap_or_else(|| format!("会话 {session_id}"));
                let workspace = self
                    .current_agent()
                    .await
                    .map(|agent| agent.workspace().to_path_buf());
                self.emit_task_notification(
                    "turn_completed",
                    session_id,
                    &title,
                    "回合已完成",
                    Some(session_id.to_string()),
                    workspace.as_deref(),
                )
                .await;
            }
        }
    }

    /// Pre-arm telemetry for a turn that `session.send` just accepted. The first streamed frame
    /// folds into this tracker; TTFT is measured from the send, which is what the user perceives.
    pub(crate) async fn arm_turn_tracker(
        &self,
        session_id: &str,
        turn_id: Option<&str>,
        model_id: &str,
    ) {
        let turn_id = turn_id.unwrap_or("").to_string();
        let now = crate::telemetry::now_ms();
        let mut state = self.state.lock().await;
        let existing_is_live = state
            .turn_trackers
            .get(session_id)
            .map(|tracker| tracker.is_running())
            .unwrap_or(false);
        if existing_is_live {
            return;
        }
        state.turn_trackers.insert(
            session_id.to_string(),
            crate::telemetry::TurnMetricsTracker::new(
                session_id.to_string(),
                turn_id,
                model_id.to_string(),
                now,
            ),
        );
    }

    /// Fold one conversation payload into the session's tracker and publish throttled/final
    /// `evt.session.turnMetrics`. Called from the same path that forwards `evt.session.frame`.
    pub(crate) async fn observe_turn_payload(&self, session_id: &str, payload: &Value) {
        let now = crate::telemetry::now_ms();
        let mut emit = None;
        let mut final_snapshot = None;
        {
            let mut state = self.state.lock().await;
            let tracked = state.turn_trackers.contains_key(session_id);
            if !tracked && !payload_starts_turn(payload) {
                return;
            }
            let tracker = state
                .turn_trackers
                .entry(session_id.to_string())
                .or_insert_with(|| {
                    crate::telemetry::TurnMetricsTracker::new(
                        session_id.to_string(),
                        String::new(),
                        payload_model(payload).unwrap_or_default(),
                        now,
                    )
                });
            tracker.observe(payload, now);
            if tracker.is_running() {
                if tracker.should_emit(now) {
                    emit = Some(tracker.snapshot(now));
                }
            } else {
                let snapshot = tracker.snapshot(now);
                emit = Some(snapshot.clone());
                final_snapshot = Some(snapshot);
            }
        }
        if let Some(snapshot) = final_snapshot {
            let mut state = self.state.lock().await;
            state.turn_trackers.remove(session_id);
            let history = state
                .turn_history
                .entry(session_id.to_string())
                .or_default();
            history.insert(0, snapshot);
            history.truncate(50);
        }
        if let Some(metrics) = emit {
            self.bus
                .emit(events::SESSION_TURN_METRICS, metrics.to_value());
        }
    }

    /// Fold the small, non-row fields of a conversation snapshot into the per-session
    /// projection. Cheap (a handful of clones) and idempotent: every snapshot replaces them.
    pub(crate) async fn record_projection(&self, session_id: &str, snapshot: &Value) {
        let slash_commands = snapshot
            .get("slashCommands")
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default();
        let plan = snapshot.get("plan").cloned().unwrap_or(Value::Null);
        let background_works = snapshot
            .get("backgroundWorks")
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default();
        let hook_admission = snapshot
            .get("workspaceHookAdmission")
            .cloned()
            .unwrap_or(Value::Null);
        let mcp_admission = snapshot
            .get("workspaceMcpAdmission")
            .cloned()
            .unwrap_or(Value::Null);
        // The hook review flow is the agent's own immutable request; the trust window answers it
        // verbatim, so keep the newest payload instead of re-deriving digests client-side.
        let hook_review = snapshot
            .get("pendingInteractions")
            .and_then(Value::as_array)
            .and_then(|items| {
                items
                    .iter()
                    .find(|item| {
                        item.get("kind").and_then(Value::as_str) == Some("workspaceHookReview")
                    })
                    .and_then(|item| item.get("payload"))
                    .filter(|payload| payload.is_object())
                    .cloned()
            });

        let mut state = self.state.lock().await;
        let entry = state.projections.entry(session_id.to_string()).or_default();
        if !slash_commands.is_empty() {
            entry.slash_commands = slash_commands;
        }
        entry.plan = plan;
        entry.background_works = background_works;
        entry.hook_admission = hook_admission;
        entry.mcp_admission = mcp_admission;
        if hook_review.is_some() {
            entry.hook_review = hook_review;
        }
    }

    /// Replace just the slash-command catalog (also published by `session/compact` responses,
    /// which carry a state snapshot but none of the other conversation-snapshot fields).
    pub(crate) async fn record_slash_commands(&self, session_id: &str, commands: &[Value]) {
        if commands.is_empty() {
            return;
        }
        let mut state = self.state.lock().await;
        state
            .projections
            .entry(session_id.to_string())
            .or_default()
            .slash_commands = commands.to_vec();
    }

    /// Latest projection for one session (empty when no snapshot arrived yet).
    pub(crate) async fn session_projection(&self, session_id: &str) -> SessionProjection {
        let state = self.state.lock().await;
        state
            .projections
            .get(session_id)
            .cloned()
            .unwrap_or_default()
    }

    /// Sidebar titles ride on `sessions-index` frames; surface them as `evt.session.title` so the
    /// client does not have to understand the index wire format for a single rename.
    fn emit_index_titles(&self, params: &Value) {
        for item in index_entries(params) {
            if let Some(title) = item.get("title").and_then(Value::as_str) {
                if let Some(session_id) = item.get("sessionId").and_then(Value::as_str) {
                    if !title.is_empty() {
                        self.bus.emit(
                            events::SESSION_TITLE,
                            json!({"sessionId": session_id, "title": title}),
                        );
                    }
                }
            }
        }
    }

    async fn on_agent_request(&self, message: &Value) {
        let method = message.get("method").and_then(Value::as_str).unwrap_or("");
        if !matches!(
            method,
            "interaction/requestPermission" | "interaction/requestUserInput"
        ) {
            return;
        }
        let params = message.get("params").cloned().unwrap_or(Value::Null);
        let kind = if method.ends_with("requestPermission") {
            "permission"
        } else {
            "userInput"
        };
        let request_id = message
            .get("id")
            .map(id_key)
            .unwrap_or_else(|| "null".to_string());
        let interaction_id = find_string(&params, "interactionId")
            .or_else(|| find_string(&params, "requestId"))
            .unwrap_or_else(|| request_id.clone());
        let session_id = find_string(&params, "sessionId");
        let workspace = self
            .current_agent()
            .await
            .map(|agent| agent.workspace().to_path_buf())
            .unwrap_or_else(|| self.workspace.clone());

        let pending = PendingInteraction {
            request_id: request_id.clone(),
            kind: kind.to_string(),
            session_id: session_id.clone(),
            workspace: workspace.clone(),
        };
        let tool_name = find_string(&params, "toolName");
        let notify_session_id = session_id.clone();
        let notify_workspace = workspace.clone();

        let mut state = self.state.lock().await;
        if state.pending.contains_key(&interaction_id) {
            // The agent re-sends the same request until it is resolved; surface it once.
            drop(state);
            return;
        }
        let pending_request_id = pending.request_id.clone();
        state.pending.insert(interaction_id.clone(), pending);
        drop(state);
        self.supervisor.begin_interaction().await;

        let event = InteractionRequested {
            interaction_id,
            request_id,
            kind: kind.to_string(),
            session_id,
            tool_name: find_string(&params, "toolName"),
            risk_level: find_string(&params, "riskLevel"),
            questions: params.get("questions").cloned().filter(Value::is_array),
            payload: params,
        };
        if let Ok(value) = serde_json::to_value(event) {
            self.bus.emit(events::INTERACTION_REQUESTED, value);
        }

        let (notify_kind, notify_title, notify_action) = if kind == "permission" {
            (
                "permission_required",
                "需要授权",
                format!(
                    "{} 等待你的确认",
                    tool_name.unwrap_or_else(|| "工具调用".to_string())
                ),
            )
        } else {
            (
                "ask_user",
                "需要你的回答",
                "会话正在等待你的输入".to_string(),
            )
        };
        let title = match &notify_session_id {
            Some(session_id) => self.session_title(session_id).await,
            None => None,
        };
        let body = match title {
            Some(title) if !title.is_empty() => format!("{notify_action}（{title}）"),
            _ => notify_action,
        };
        let dedupe = pending_request_id;
        self.emit_task_notification(
            notify_kind,
            &dedupe,
            notify_title,
            &body,
            notify_session_id,
            Some(&notify_workspace),
        )
        .await;
    }

    async fn resubscribe(&self, agent: Arc<dyn AgentApi>) {
        let subscriptions: Vec<(String, Subscription)> = {
            let mut state = self.state.lock().await;
            state
                .subscriptions
                .iter_mut()
                .map(|(key, subscription)| {
                    // The agent dropped every subscription when the old process exited.
                    subscription.agent_subscription_id.clear();
                    (
                        key.clone(),
                        Subscription {
                            topic: subscription.topic.clone(),
                            session_id: subscription.session_id.clone(),
                            workspace: subscription.workspace.clone(),
                            agent_subscription_id: String::new(),
                        },
                    )
                })
                .collect()
        };

        for (key, subscription) in subscriptions {
            match agent.subscribe(&subscription.topic, None).await {
                Ok(ack) => {
                    let subscription_id = ack
                        .pointer("/ack/subscriptionId")
                        .or_else(|| ack.get("subscriptionId"))
                        .and_then(Value::as_str)
                        .unwrap_or("")
                        .to_string();
                    let mut state = self.state.lock().await;
                    if let Some(saved) = state.subscriptions.get_mut(&key) {
                        saved.agent_subscription_id = subscription_id.clone();
                    }
                    drop(state);
                    // Some agent versions return the replay snapshot directly on the subscribe
                    // ack instead of emitting a separate `v4/conversation/frame` notification.
                    if let Some(snapshot) = ack
                        .get("snapshot")
                        .or_else(|| ack.pointer("/payload/snapshot"))
                        .filter(|value| value.is_object())
                    {
                        self.bus.emit(
                            events::SESSION_FRAME,
                            json!({
                                "topic": subscription.topic,
                                "subscriptionId": subscription_id,
                                "fromSeq": ack.get("fromSeq").filter(|value| !value.is_null()).cloned().unwrap_or_else(|| json!(0)),
                                "toSeq": ack.get("toSeq").filter(|value| !value.is_null()).cloned().unwrap_or_else(|| json!(0)),
                                "deliveryKind": "snapshot",
                                "payload": {
                                    "kind": "snapshot",
                                    "snapshot": snapshot,
                                },
                            }),
                        );
                    }
                }
                Err(error) => {
                    eprintln!("[hostd] resubscribe {} failed: {error}", subscription.topic);
                }
            }
        }
    }

    /// Workspace resolution shared by every method: explicit path, project id, or the hostd
    /// default. Never trusts a client-provided project id without a local lookup.
    /// One agent request with an explicit timeout. Compaction and plugin package downloads run
    /// for minutes, so they must not ride the 60 s default the supervisor uses for chat traffic.
    pub(crate) async fn request_long(
        &self,
        agent: Arc<dyn AgentApi>,
        method: &str,
        params: Value,
        timeout_secs: u64,
    ) -> Result<Value, RpcError> {
        match agent.raw_handle() {
            Some(handle) => handle
                .request_timeout(method, params, timeout_secs)
                .await
                .map_err(|error| agent_error(error.message)),
            None => agent.request(method, params).await.map_err(agent_error),
        }
    }

    pub fn workspace_from_params(&self, params: &Value) -> Result<PathBuf, RpcError> {
        if let Some(path) = params
            .get("workspacePath")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|path| !path.is_empty())
        {
            return Ok(PathBuf::from(path));
        }
        if let Some(project_id) = params
            .get("projectId")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|id| !id.is_empty())
        {
            let (projects, _) = zcode_core::hostsvc::read_project_index(&self.home, true);
            let project = projects
                .iter()
                .find(|project| project.get("id").and_then(Value::as_str) == Some(project_id));
            let Some(project) = project else {
                // `project.list` synthesizes one entry for the hostd workspace when the profile
                // has no project yet (id `host-local-*`), and it is not persisted. Resolve that id
                // back to the default workspace instead of failing the first session create.
                if project_id.starts_with("host-local-") {
                    return Ok(self.workspace.clone());
                }
                return Err(RpcError::invalid_params(format!(
                    "project.not-found: {project_id}"
                )));
            };
            let roots = project
                .get("roots")
                .and_then(Value::as_array)
                .cloned()
                .unwrap_or_default();
            let path = roots
                .iter()
                .find(|root| root.get("isPrimary").and_then(Value::as_bool) == Some(true))
                .or_else(|| roots.first())
                .and_then(|root| root.get("rootPath"))
                .and_then(Value::as_str)
                .ok_or_else(|| {
                    RpcError::invalid_params(format!("project.primary-root-missing: {project_id}"))
                })?;
            return Ok(PathBuf::from(path));
        }
        Ok(self.workspace.clone())
    }

    /// Persisted tasks-index + live agent sessions + task-group links, the same projection the
    /// Tauri host uses for its sidebar.
    pub async fn project_tree(
        &self,
        include_deleted: bool,
    ) -> Result<(Vec<Value>, Vec<Value>), String> {
        let (mut projects, mut tasks) =
            zcode_core::hostsvc::read_project_index(&self.home, include_deleted);

        let mut sessions = Vec::new();
        if let Some(agent) = self.supervisor.current().await {
            sessions = session_list(&agent).await.unwrap_or_default();
            if !agent.workspace().as_os_str().is_empty()
                && !zcode_core::hostsvc::any_project_for_root(&self.home, agent.workspace(), true)
            {
                zcode_core::hostsvc::ensure_workspace_project(&mut projects, agent.workspace());
            }
        }
        if !zcode_core::hostsvc::any_project_for_root(&self.home, &self.workspace, true) {
            zcode_core::hostsvc::ensure_workspace_project(&mut projects, &self.workspace);
        }

        zcode_core::hostsvc::merge_session_tasks(&mut tasks, &sessions, &projects);
        zcode_core::hostsvc::assign_project_ids(&mut tasks, &projects);
        let deleted = zcode_core::hostsvc::read_deleted_task_ids(&self.home);
        if !deleted.is_empty() {
            tasks.retain(|task| {
                task.get("taskId")
                    .and_then(Value::as_str)
                    .map(|id| !deleted.contains(id))
                    .unwrap_or(true)
            });
        }
        zcode_core::hostsvc::apply_task_group_system_links(&mut tasks, &self.home);
        Ok((projects, tasks))
    }

    /// Best-known `modelSelection` for a new session or an implicit send. The agent's bootstrap
    /// probe exposes `settings.model`; hostsvc projects it into the same `{providerId, modelId,
    /// options}` shape `model.select` accepts, including the model's default reasoning level —
    /// which the agent requires for models that declare `optionSpecs.reasoningLevel`.
    pub fn default_model_selection(self: &Arc<Self>, agent: &Arc<dyn AgentApi>) -> Option<Value> {
        let model = agent.model_settings();
        if model.is_null() {
            return None;
        }
        let settings = self.host_state.provider_settings_view(&model);
        let selection = settings
            .pointer("/preferredSelection")
            .or_else(|| settings.pointer("/effectiveSelection"))
            .cloned()
            .filter(|value| value.is_object())?;
        let has_both = selection.get("providerId").is_some() && selection.get("modelId").is_some();
        has_both.then_some(selection)
    }

    pub(crate) fn workspace_shape(path: &Path) -> Value {
        let path = path.to_string_lossy();
        json!({"workspacePath": path, "workspaceKey": path})
    }

    /// v4 command envelope. `workspace` is always present; the agent treats `short` envelopes
    /// leniently, but a strict future schema will require it.
    pub(crate) fn command_envelope(
        client_id: &str,
        workspace: &Path,
        session_id: Option<&str>,
        kind: &str,
        payload: Value,
    ) -> Value {
        let issued_at = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|duration| duration.as_millis() as u64)
            .unwrap_or(0);
        json!({
            "commandId": format!("hostd-{}-{}", issued_at, uuid::Uuid::new_v4().simple()),
            "clientId": client_id,
            "sessionId": session_id,
            "type": kind,
            "payload": payload,
            "workspace": Self::workspace_shape(workspace),
            "issuedAt": issued_at,
        })
    }
}

/// `session/list` projection. The agent has used both a top-level `sessions` array and a nested
/// `result.sessions` array across releases.
pub(crate) async fn session_list(agent: &Arc<dyn AgentApi>) -> Result<Vec<Value>, String> {
    let value = agent
        .request(
            "session/list",
            json!({"workspace": Host::workspace_shape(agent.workspace())}),
        )
        .await?;
    if let Some(items) = value.get("sessions").and_then(Value::as_array) {
        return Ok(items.clone());
    }
    if let Some(items) = value.pointer("/result/sessions").and_then(Value::as_array) {
        return Ok(items.clone());
    }
    if let Some(items) = value.as_array() {
        return Ok(items.clone());
    }
    Err("session.list: response has no sessions array".to_string())
}

pub(crate) fn id_key(value: &Value) -> String {
    match value {
        Value::String(value) => value.clone(),
        Value::Number(value) => value.to_string(),
        Value::Null => "null".to_string(),
        other => other.to_string(),
    }
}

/// Session entries carried by a `sessions-index` frame (`upserted`/`updated`/`sessions`).
/// Entries without a `sessionId` are dropped: they cannot be addressed by the sidebar.
pub(crate) fn index_entries(params: &Value) -> Vec<Value> {
    let frame = params.get("frame").unwrap_or(params);
    let mut entries: Vec<Value> = Vec::new();
    for key in ["upserted", "updated", "sessions", "entries"] {
        let Some(items) = frame.get(key).and_then(Value::as_array) else {
            continue;
        };
        for item in items {
            let Some(session_id) = item
                .get("sessionId")
                .or_else(|| item.get("id"))
                .and_then(Value::as_str)
                .map(str::trim)
                .filter(|id| !id.is_empty())
            else {
                continue;
            };
            if entries
                .iter()
                .any(|entry| entry.get("sessionId").and_then(Value::as_str) == Some(session_id))
            {
                continue;
            }
            let mut entry = serde_json::Map::new();
            entry.insert("sessionId".into(), json!(session_id));
            if let Some(project) = item.get("projectId").and_then(Value::as_str) {
                entry.insert("projectId".into(), json!(project));
            }
            if let Some(title) = item.get("title").and_then(Value::as_str) {
                entry.insert("title".into(), json!(title));
            }
            if let Some(updated) = item.get("updatedAt") {
                entry.insert("updatedAt".into(), updated.clone());
            }
            for flag in ["pinned", "archived"] {
                if let Some(value) = item.get(flag).and_then(Value::as_bool) {
                    entry.insert(flag.into(), json!(value));
                }
            }
            entries.push(Value::Object(entry));
        }
    }
    entries
}

/// Normalized `evt.session.index` payload (`SessionIndexChanged`).
pub(crate) fn index_summary(params: &Value) -> Value {
    let frame = params.get("frame").unwrap_or(params);
    let revision = frame
        .get("revision")
        .and_then(Value::as_u64)
        .unwrap_or_default();
    let removed: Vec<String> = frame
        .get("removed")
        .and_then(Value::as_array)
        .map(|items| {
            items
                .iter()
                .filter_map(|item| {
                    item.as_str().map(String::from).or_else(|| {
                        item.get("sessionId")
                            .and_then(Value::as_str)
                            .map(String::from)
                    })
                })
                .collect()
        })
        .unwrap_or_default();
    json!({
        "revision": revision,
        "upserted": index_entries(params),
        "removed": removed,
    })
}

/// True when a payload proves a turn is (or just started) running. Used to lazily create a tracker
/// only for genuine turn frames, never for idle snapshot refreshes.
fn payload_starts_turn(payload: &Value) -> bool {
    match payload.get("kind").and_then(Value::as_str) {
        Some("snapshot") => {
            payload
                .pointer("/snapshot/control/phase")
                .and_then(Value::as_str)
                == Some("running")
        }
        _ => payload
            .get("deltas")
            .and_then(Value::as_array)
            .map(|deltas| {
                deltas.iter().any(|delta| {
                    delta
                        .pointer("/patch/control/phase")
                        .and_then(Value::as_str)
                        == Some("running")
                        || delta
                            .get("row")
                            .map(|row| {
                                matches!(
                                    row.get("state").and_then(Value::as_str),
                                    Some("streaming" | "inputStreaming")
                                ) || row.get("status").and_then(Value::as_str) == Some("running")
                            })
                            .unwrap_or(false)
                })
            })
            .unwrap_or(false),
    }
}

fn model_from_config(config: Option<&Value>) -> Option<String> {
    let config = config?;
    let model = config.get("model").and_then(Value::as_str)?.trim();
    if model.is_empty() {
        return None;
    }
    let provider = config.get("provider").and_then(Value::as_str).unwrap_or("");
    Some(if model.contains('/') || provider.is_empty() {
        model.to_string()
    } else {
        format!("{provider}/{model}")
    })
}

fn payload_model(payload: &Value) -> Option<String> {
    if let Some(model) = model_from_config(payload.pointer("/snapshot/config")) {
        return Some(model);
    }
    payload
        .get("deltas")
        .and_then(Value::as_array)?
        .iter()
        .find_map(|delta| model_from_config(delta.pointer("/patch/config")))
}

/// First string value for `key` in a JSON object tree. Interaction payloads nest session ids and
/// tool metadata differently between permission types.
pub(crate) fn find_string(value: &Value, key: &str) -> Option<String> {
    match value {
        Value::Object(map) => {
            if let Some(found) = map.get(key).and_then(Value::as_str) {
                return Some(found.to_string());
            }
            map.values().find_map(|value| find_string(value, key))
        }
        Value::Array(items) => items.iter().find_map(|value| find_string(value, key)),
        _ => None,
    }
}

/// Error text for an agent call, normalized into a retryable domain error.
pub(crate) fn agent_error(message: String) -> RpcError {
    let lower = message.to_ascii_lowercase();
    let retryable = lower.contains("timeout")
        || lower.contains("closed")
        || lower.contains("unavailable")
        || lower.contains("not ready");
    RpcError::domain(
        zcode_rpc::error_codes::AGENT_UNAVAILABLE,
        message,
        if retryable {
            "agent.unavailable"
        } else {
            "agent.error"
        },
        retryable,
        Some(500),
    )
}

/// Reason codes the agent answers while it is still materializing a session/runtime. The design's
/// `wake.timeout` (30 s) covers exactly this window: retry instead of surfacing a hard error.
fn is_transient_reason(reason: &str) -> bool {
    matches!(
        reason,
        "guard.runtimeInitializing" | "guard.runtimePaused" | "guard.runtimeStopping"
    )
}

/// Send a v4 command, retrying while the agent reports a transient guard code.
pub(crate) async fn command_retry(
    agent: &Arc<dyn AgentApi>,
    envelope: Value,
) -> Result<Value, RpcError> {
    let deadline = Instant::now() + Duration::from_secs(30);
    let mut delay = Duration::from_millis(200);
    loop {
        let ack = agent.command(envelope.clone()).await.map_err(agent_error)?;
        match command_ack(ack.clone()) {
            Ok(_) => return Ok(ack),
            Err(error) => {
                let transient = error
                    .data
                    .as_ref()
                    .and_then(|data| data.get("code"))
                    .and_then(Value::as_str)
                    .map(is_transient_reason)
                    .unwrap_or(false);
                if !transient || Instant::now() >= deadline {
                    return Err(error);
                }
                tokio::time::sleep(delay).await;
                delay = (delay * 2).min(Duration::from_millis(1500));
            }
        }
    }
}

fn fresh_command_id() -> String {
    let issued_at = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_millis() as u64)
        .unwrap_or(0);
    format!("hostd-{}-{}", issued_at, uuid::Uuid::new_v4().simple())
}

/// Send a CAS v4 command (`switchModelConfig`, `switchCollaborationMode`, … — the official
/// `COMMANDS_REQUIRING_BASE_REVISION`). Mirrors the renderer's `dispatchConfigCas`: start from
/// the best-known revision (0 when unknown) and follow `stale` ACKs via `revisionAtDecision`,
/// with a fresh `commandId` per attempt so retries are not deduplicated.
pub(crate) async fn command_cas(
    agent: &Arc<dyn AgentApi>,
    mut envelope: Value,
    base_revision: i64,
) -> Result<Value, RpcError> {
    envelope["baseRevision"] = json!(base_revision.max(0));
    let deadline = Instant::now() + Duration::from_secs(30);
    let mut delay = Duration::from_millis(200);
    let mut stale_retries = 0;
    loop {
        let ack = agent.command(envelope.clone()).await.map_err(agent_error)?;
        let status = ack
            .get("status")
            .and_then(Value::as_str)
            .unwrap_or("accepted");
        let reason = ack.get("reasonCode").and_then(Value::as_str).unwrap_or("");
        if (status == "stale" || reason == "proto.staleRevision") && stale_retries < 4 {
            stale_retries += 1;
            if let Some(next) = ack.get("revisionAtDecision").and_then(Value::as_i64) {
                envelope["baseRevision"] = json!(next);
            }
            envelope["commandId"] = json!(fresh_command_id());
            continue;
        }
        match command_ack(ack) {
            Ok(ack) => return Ok(ack),
            Err(error) => {
                let transient = error
                    .data
                    .as_ref()
                    .and_then(|data| data.get("code"))
                    .and_then(Value::as_str)
                    .map(is_transient_reason)
                    .unwrap_or(false);
                if !transient || Instant::now() >= deadline {
                    return Err(error);
                }
                tokio::time::sleep(delay).await;
                delay = (delay * 2).min(Duration::from_millis(1500));
                envelope["commandId"] = json!(fresh_command_id());
            }
        }
    }
}

/// Zod issue arrays (`[{code, path, message}]`) arrive verbatim in ACK messages; turn them into
/// one readable line instead of dumping pretty-printed JSON into the UI.
fn zod_issue_text(message: &str) -> Option<String> {
    let trimmed = message.trim();
    if !trimmed.starts_with('[') {
        return None;
    }
    let issues: Vec<Value> = serde_json::from_str(trimmed).ok()?;
    let parts: Vec<String> = issues
        .iter()
        .filter_map(|issue| {
            let text = issue.get("message")?.as_str()?;
            let path = issue
                .get("path")
                .and_then(Value::as_array)
                .map(|segments| {
                    segments
                        .iter()
                        .map(|segment| match segment {
                            Value::String(segment) => segment.clone(),
                            other => other.to_string(),
                        })
                        .collect::<Vec<_>>()
                        .join(".")
                })
                .unwrap_or_default();
            Some(if path.is_empty() {
                text.to_string()
            } else {
                format!("{path}: {text}")
            })
        })
        .collect();
    (!parts.is_empty()).then(|| parts.join("; "))
}

pub(crate) fn humanize_agent_message(reason: &str, message: &str) -> String {
    let detail = zod_issue_text(message).unwrap_or_else(|| message.trim().to_string());
    let prefix = match reason {
        "proto.invalidPayload" => "协议参数无效",
        "proto.staleRevision" => "会话状态已变化，请重试",
        "fault.command.executionFailed" => "agent 执行失败",
        reason if reason.starts_with("provider.") => "模型服务不可用",
        _ => "",
    };
    if prefix.is_empty() {
        detail
    } else {
        format!("{prefix}：{detail}")
    }
}

/// Convert a v4 command ACK into a result, surfacing rejected ACKs as domain errors.
pub(crate) fn command_ack(ack: Value) -> Result<Value, RpcError> {
    let status = ack
        .get("status")
        .and_then(Value::as_str)
        .unwrap_or("accepted");
    if status == "accepted" || status == "noop" || status == "duplicate" {
        return Ok(ack);
    }
    let reason = ack
        .get("reasonCode")
        .and_then(Value::as_str)
        .unwrap_or("agent.command.rejected");
    let message = ack
        .get("message")
        .and_then(Value::as_str)
        .unwrap_or("agent rejected the command");
    let retryable = is_transient_reason(reason);
    let message = humanize_agent_message(reason, message);
    let mut error = RpcError::domain(
        zcode_rpc::error_codes::AGENT_REJECTED,
        message,
        reason,
        retryable,
        retryable.then_some(500),
    );
    if let Some(Value::Object(data)) = error.data.as_mut() {
        data.insert("ack".into(), ack);
    }
    Err(error)
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::sync::mpsc;

    fn turn_frame(session_id: &str, phase: &str) -> Value {
        json!({
            "method": "v4/conversation/frame",
            "params": {
                "topic": format!("conversation/{session_id}"),
                "fromSeq": 1,
                "toSeq": 2,
                "frame": {
                    "payload": {
                        "deltas": [
                            {"op": "state.updated", "patch": {"control": {"phase": phase}}}
                        ]
                    }
                }
            }
        })
    }

    async fn next_event<F>(rx: &mut mpsc::UnboundedReceiver<Value>, mut pred: F) -> Option<Value>
    where
        F: FnMut(&Value) -> bool,
    {
        let deadline = tokio::time::Instant::now() + Duration::from_secs(3);
        loop {
            let remaining = deadline.saturating_duration_since(tokio::time::Instant::now());
            if remaining.is_zero() {
                return None;
            }
            match tokio::time::timeout(remaining, rx.recv()).await {
                Ok(Some(value)) if pred(&value) => return Some(value),
                Ok(Some(_)) => continue,
                Ok(None) | Err(_) => return None,
            }
        }
    }

    #[tokio::test]
    async fn turn_completion_and_permission_raise_task_notifications() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory, mut rx) = crate::test_support::test_host_with_bus(
            home.path().to_path_buf(),
            workspace.path().to_path_buf(),
        );
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();

        // Title projection arrives on the sessions-index topic.
        agent.emit(json!({
            "method": "v4/conversation/frame",
            "params": {
                "topic": "sessions-index/ws",
                "frame": {"upserted": [{"sessionId": "sess_1", "title": "夜间任务"}]}
            }
        }));
        agent.emit(turn_frame("sess_1", "completedSuccess"));

        let notified = next_event(&mut rx, |frame| {
            frame.get("method").and_then(Value::as_str) == Some("evt.notification.task")
        })
        .await
        .expect("turn completion must raise evt.notification.task");
        let params = &notified["params"];
        assert_eq!(params["kind"], "turn_completed");
        assert_eq!(params["sessionId"], "sess_1");
        assert_eq!(params["taskId"], "sess_1");
        assert_eq!(params["title"], "夜间任务");
        assert!(!params["workspacePath"].as_str().unwrap_or("").is_empty());

        // Once the same session is focused, its completions stay quiet.
        host.set_notification_focus(Some("sess_1".into()), true)
            .await;
        agent.emit(turn_frame("sess_1", "completedSuccess"));
        let noisy = next_event(&mut rx, |frame| {
            frame.get("method").and_then(Value::as_str) == Some("evt.notification.task")
        })
        .await;
        assert!(noisy.is_none(), "a focused session must not notify");

        // A permission prompt in another session notifies (the agent re-sends: deduped).
        for _ in 0..3 {
            agent.request_in(json!({
                "id": 7,
                "method": "interaction/requestPermission",
                "params": {"sessionId": "sess_2", "toolName": "Bash", "interactionId": "perm_1"}
            }));
        }
        let permission = next_event(&mut rx, |frame| {
            frame.get("method").and_then(Value::as_str) == Some("evt.notification.task")
        })
        .await
        .expect("permission request must notify");
        assert_eq!(permission["params"]["kind"], "permission_required");
        assert_eq!(permission["params"]["sessionId"], "sess_2");
        assert!(permission["params"]["body"]
            .as_str()
            .unwrap_or("")
            .contains("Bash"));
        let duplicate = next_event(&mut rx, |frame| {
            frame.get("method").and_then(Value::as_str) == Some("evt.notification.task")
        })
        .await;
        assert!(duplicate.is_none(), "a re-sent request must be throttled");
    }

    #[tokio::test]
    async fn context_composition_notification_becomes_a_typed_event() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory, mut rx) = crate::test_support::test_host_with_bus(
            home.path().to_path_buf(),
            workspace.path().to_path_buf(),
        );
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();

        agent.emit(json!({
            "method": "v4/conversation/contextCompositionChanged",
            "params": {"sessionId": "sess_ctx", "revision": 7}
        }));
        let event = next_event(&mut rx, |frame| {
            frame.get("method").and_then(Value::as_str) == Some(events::SESSION_CONTEXT_COMPOSITION)
        })
        .await
        .expect("contextCompositionChanged must become evt.session.contextComposition");
        assert_eq!(event["params"]["sessionId"], "sess_ctx");
        assert_eq!(event["params"]["revision"], 7);
    }

    #[tokio::test]
    async fn conversation_snapshot_feeds_the_projection_cache() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory, _rx) = crate::test_support::test_host_with_bus(
            home.path().to_path_buf(),
            workspace.path().to_path_buf(),
        );
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();

        agent.emit(json!({
            "method": "v4/conversation/frame",
            "params": {
                "topic": "conversation/sess_proj",
                "frame": {
                    "payload": {
                        "kind": "snapshot",
                        "snapshot": {
                            "sessionId": "sess_proj",
                            "plan": {"items": [{"id": "1", "content": "跑测试", "status": "pending"}]},
                            "backgroundWorks": [{"workId": "w1", "kind": "bash", "status": "running"}],
                            "workspaceHookAdmission": {"pendingCount": 1}
                        }
                    }
                }
            }
        }));

        // The pump is async; poll briefly until the projection lands.
        let deadline = std::time::Instant::now() + Duration::from_secs(3);
        loop {
            let projection = host.session_projection("sess_proj").await;
            if !projection.background_works.is_empty() {
                assert_eq!(projection.plan["items"][0]["content"], "跑测试");
                assert_eq!(projection.background_works[0]["workId"], "w1");
                assert_eq!(projection.hook_admission["pendingCount"], 1);
                break;
            }
            assert!(
                std::time::Instant::now() < deadline,
                "snapshot projection was not recorded"
            );
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    }

    #[tokio::test]
    async fn focused_window_still_notifies_for_other_sessions() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory, mut rx) = crate::test_support::test_host_with_bus(
            home.path().to_path_buf(),
            workspace.path().to_path_buf(),
        );
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();
        host.set_notification_focus(Some("sess_active".into()), true)
            .await;

        agent.emit(turn_frame("sess_other", "completedSuccess"));
        let notified = next_event(&mut rx, |frame| {
            frame.get("method").and_then(Value::as_str) == Some("evt.notification.task")
        })
        .await
        .expect("background session completion must notify");
        assert_eq!(notified["params"]["sessionId"], "sess_other");
    }

    #[test]
    fn find_string_walks_nested_payloads() {
        let payload = json!({"payload": {"tool": {"sessionId": "sess-1"}}});
        assert_eq!(
            find_string(&payload, "sessionId").as_deref(),
            Some("sess-1")
        );
        assert!(find_string(&payload, "missing").is_none());
    }

    #[test]
    fn rejected_ack_becomes_domain_error() {
        let error = command_ack(json!({
            "status": "rejected",
            "reasonCode": "proto.sessionNotFound",
            "message": "no such session"
        }))
        .unwrap_err();
        assert_eq!(
            error.data.as_ref().unwrap()["code"],
            "proto.sessionNotFound"
        );
    }

    #[test]
    fn transient_guard_acks_are_retryable() {
        let error = command_ack(json!({
            "status": "rejected",
            "reasonCode": "guard.runtimeInitializing"
        }))
        .unwrap_err();
        assert_eq!(
            error.data.as_ref().unwrap()["retryable"],
            serde_json::json!(true)
        );
        assert_eq!(
            error.data.as_ref().unwrap()["code"],
            "guard.runtimeInitializing"
        );
    }

    #[test]
    fn accepted_and_noop_acks_pass_through() {
        assert!(command_ack(json!({"status": "accepted"})).is_ok());
        assert!(command_ack(json!({"status": "noop"})).is_ok());
    }

    #[tokio::test]
    async fn agent_status_includes_live_and_host_memory() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _factory, mut rx) = crate::test_support::test_host_with_bus(
            home.path().to_path_buf(),
            workspace.path().to_path_buf(),
        );
        host.emit_agent_status().await;
        let event = next_event(&mut rx, |frame| {
            frame.get("method").and_then(Value::as_str) == Some(events::AGENT_STATUS)
        })
        .await
        .expect("emit_agent_status must publish evt.agent.status");
        assert_eq!(event["params"]["state"], "cold");
        assert!(event["params"]["at"].as_u64().unwrap() > 0);
        if cfg!(any(target_os = "linux", target_os = "windows")) {
            assert!(event["params"]["hostRssMb"].as_u64().unwrap() > 0);
        }
    }
}
