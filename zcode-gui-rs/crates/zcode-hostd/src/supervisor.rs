//! Agent process supervision: one shared process for every local workspace by default,
//! idle reaping, active-session protection, and a per-workspace + LRU(1) fallback mode.

use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

use async_trait::async_trait;
use serde_json::Value;
use tokio::sync::broadcast;
use zcode_rpc::AgentStatus;

use crate::metrics;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AgentMode {
    /// One agent process serves every local workspace (verified against 4.2.1).
    Shared,
    /// One process per workspace, LRU cap 1. Fallback if a future agent refuses cross-workspace
    /// sessions.
    PerWorkspace,
}

impl AgentMode {
    pub fn parse(value: &str) -> Option<Self> {
        match value.trim().to_ascii_lowercase().as_str() {
            "shared" | "single" => Some(Self::Shared),
            "per-workspace" | "per_workspace" | "workspace" => Some(Self::PerWorkspace),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Shared => "shared",
            Self::PerWorkspace => "per-workspace",
        }
    }
}

/// The subset of `agent::AgentHandle` hostd needs. A trait keeps the supervisor testable without
/// spawning a real Node agent.
#[async_trait]
pub trait AgentApi: Send + Sync {
    fn workspace(&self) -> &Path;
    fn client_id(&self) -> &str;
    fn pid(&self) -> Option<u32>;
    fn rss_mb(&self) -> Option<u64>;
    fn model_settings(&self) -> Value {
        Value::Null
    }
    fn raw_handle(&self) -> Option<zcode_core::agent::AgentHandle> {
        None
    }
    async fn request(&self, method: &str, params: Value) -> Result<Value, String>;
    async fn command(&self, envelope: Value) -> Result<Value, String>;
    async fn subscribe(&self, topic: &str, extra: Option<Value>) -> Result<Value, String>;
    async fn unsubscribe(&self, topic: &str, subscription_id: &str) -> Result<(), String>;
    fn events(&self) -> broadcast::Receiver<Value>;
    fn requests(&self) -> broadcast::Receiver<Value>;
    async fn shutdown(&self, grace: Duration);
}

pub struct RealAgent {
    handle: zcode_core::agent::AgentHandle,
    workspace: PathBuf,
    last_rss: AtomicU64,
}

impl RealAgent {
    pub fn new(handle: zcode_core::agent::AgentHandle, workspace: PathBuf) -> Self {
        Self {
            handle,
            workspace,
            last_rss: AtomicU64::new(0),
        }
    }
}

#[async_trait]
impl AgentApi for RealAgent {
    fn workspace(&self) -> &Path {
        &self.workspace
    }

    fn client_id(&self) -> &str {
        self.handle.client_id()
    }

    fn pid(&self) -> Option<u32> {
        Some(self.handle.pid())
    }

    fn rss_mb(&self) -> Option<u64> {
        let rss = metrics::read_process(Some(self.handle.pid())).rss_mb;
        if let Some(value) = rss {
            self.last_rss.store(value, Ordering::Relaxed);
            Some(value)
        } else {
            let cached = self.last_rss.load(Ordering::Relaxed);
            (cached > 0).then_some(cached)
        }
    }

    fn model_settings(&self) -> Value {
        self.handle.model_settings()
    }

    fn raw_handle(&self) -> Option<zcode_core::agent::AgentHandle> {
        Some(self.handle.clone())
    }

    async fn request(&self, method: &str, params: Value) -> Result<Value, String> {
        self.handle
            .request(method, params)
            .await
            .map_err(|error| error.to_string())
    }

    async fn command(&self, envelope: Value) -> Result<Value, String> {
        self.handle
            .command(&envelope)
            .await
            .map_err(|error| error.to_string())
    }

    async fn subscribe(&self, topic: &str, extra: Option<Value>) -> Result<Value, String> {
        self.handle
            .conversation_subscribe(topic, extra.as_ref())
            .await
            .map_err(|error| error.to_string())
    }

    async fn unsubscribe(&self, topic: &str, subscription_id: &str) -> Result<(), String> {
        self.handle
            .conversation_unsubscribe(topic, subscription_id, None)
            .await
            .map(|_| ())
            .map_err(|error| error.to_string())
    }

    fn events(&self) -> broadcast::Receiver<Value> {
        self.handle.subscribe()
    }

    fn requests(&self) -> broadcast::Receiver<Value> {
        self.handle.subscribe_requests()
    }

    async fn shutdown(&self, grace: Duration) {
        self.handle.shutdown(grace).await;
    }
}

#[async_trait]
pub trait AgentFactory: Send + Sync {
    async fn spawn(&self, home: &Path, workspace: &Path) -> Result<Arc<dyn AgentApi>, String>;
}

/// Production factory: resolves the official agent through the same discovery rules as the Tauri
/// shell (env overrides, bundled SEA, installed release, Windows install).
pub struct ProcessAgentFactory;

#[async_trait]
impl AgentFactory for ProcessAgentFactory {
    async fn spawn(&self, home: &Path, workspace: &Path) -> Result<Arc<dyn AgentApi>, String> {
        let mut config = zcode_core::agent::AgentConfig::discover(home, workspace.to_path_buf())?;
        config.home = Some(home.to_path_buf());
        config.cwd = workspace.to_path_buf();
        config.workspace_path = workspace.to_path_buf();
        let handle = zcode_core::agent::spawn(config).await?;
        Ok(Arc::new(RealAgent::new(handle, workspace.to_path_buf())))
    }
}

#[derive(Debug, Clone)]
pub struct SupervisorConfig {
    pub mode: AgentMode,
    pub idle_ttl: Duration,
    pub grace: Duration,
    pub min_age: Duration,
    /// How long a session frame keeps the agent "busy" even without an explicit turn signal.
    pub busy_hold: Duration,
}

impl Default for SupervisorConfig {
    fn default() -> Self {
        Self {
            mode: AgentMode::Shared,
            idle_ttl: Duration::from_secs(600),
            grace: Duration::from_millis(1800),
            min_age: Duration::from_secs(30),
            busy_hold: Duration::from_secs(90),
        }
    }
}

struct Slot {
    agent: Arc<dyn AgentApi>,
    workspace: PathBuf,
    last_used: Instant,
    started: Instant,
}

struct State {
    slots: HashMap<PathBuf, Slot>,
    workspaces: HashSet<PathBuf>,
    busy_until: Instant,
    pending_interactions: usize,
    last_error: Option<String>,
    spawn_failures: u32,
}

pub struct Supervisor {
    config: SupervisorConfig,
    home: PathBuf,
    default_workspace: PathBuf,
    factory: Arc<dyn AgentFactory>,
    state: tokio::sync::Mutex<State>,
}

impl Supervisor {
    pub fn new(
        home: PathBuf,
        default_workspace: PathBuf,
        config: SupervisorConfig,
        factory: Arc<dyn AgentFactory>,
    ) -> Arc<Self> {
        Arc::new(Self {
            config,
            home,
            default_workspace,
            factory,
            state: tokio::sync::Mutex::new(State {
                slots: HashMap::new(),
                workspaces: HashSet::new(),
                busy_until: Instant::now(),
                pending_interactions: 0,
                last_error: None,
                spawn_failures: 0,
            }),
        })
    }

    fn key(&self, workspace: &Path) -> PathBuf {
        match self.config.mode {
            AgentMode::Shared => PathBuf::new(),
            AgentMode::PerWorkspace => workspace.to_path_buf(),
        }
    }

    pub fn mode(&self) -> AgentMode {
        self.config.mode
    }

    pub fn idle_ttl(&self) -> Duration {
        self.config.idle_ttl
    }

    /// Return a ready agent, spawning one if needed. `true` means the process was just started
    /// and the caller must install its event pump before issuing subscriptions.
    pub async fn ensure(&self, workspace: &Path) -> Result<(Arc<dyn AgentApi>, bool), String> {
        let workspace = if workspace.as_os_str().is_empty() {
            self.default_workspace.clone()
        } else {
            workspace.to_path_buf()
        };
        let key = self.key(&workspace);
        let mut state = self.state.lock().await;

        state.workspaces.insert(workspace.clone());
        if let Some(slot) = state.slots.get_mut(&key) {
            slot.last_used = Instant::now();
            return Ok((slot.agent.clone(), false));
        }

        // Per-workspace mode keeps at most one process; evict the least recently used one.
        let mut evicted = Vec::new();
        if self.config.mode == AgentMode::PerWorkspace && !state.slots.is_empty() {
            while let Some(key) = state
                .slots
                .iter()
                .min_by_key(|(_, slot)| slot.last_used)
                .map(|(key, _)| key.clone())
            {
                if let Some(slot) = state.slots.remove(&key) {
                    evicted.push(slot);
                }
                if state.slots.is_empty() {
                    break;
                }
            }
        }

        let spawned = self.factory.spawn(&self.home, &workspace).await;
        let agent = match spawned {
            Ok(agent) => agent,
            Err(error) => {
                state.spawn_failures = state.spawn_failures.saturating_add(1);
                state.last_error = Some(error.clone());
                drop(state);
                for slot in evicted {
                    slot.agent.shutdown(self.config.grace).await;
                }
                return Err(error);
            }
        };

        state.slots.insert(
            key,
            Slot {
                agent: agent.clone(),
                workspace: workspace.clone(),
                last_used: Instant::now(),
                started: Instant::now(),
            },
        );
        state.workspaces.insert(workspace.clone());
        state.spawn_failures = 0;
        state.last_error = None;
        drop(state);

        for slot in evicted {
            slot.agent.shutdown(self.config.grace).await;
        }
        Ok((agent, true))
    }

    /// Currently running agent (no spawn). Used for read-only projections and metrics.
    pub async fn current(&self) -> Option<Arc<dyn AgentApi>> {
        let state = self.state.lock().await;
        state.slots.values().next().map(|slot| slot.agent.clone())
    }

    /// A turn is running: block idle reaping. `busy_hold` is a lower bound so a turn that stops
    /// emitting frames (waiting on a tool) is not reaped mid-flight.
    pub async fn mark_busy(&self) {
        let mut state = self.state.lock().await;
        let until = Instant::now() + self.config.busy_hold;
        if until > state.busy_until {
            state.busy_until = until;
        }
    }

    /// The turn reached a terminal phase: idle reaping may proceed once `idle_ttl` elapses.
    pub async fn mark_idle(&self) {
        let mut state = self.state.lock().await;
        state.busy_until = Instant::now();
    }

    pub async fn begin_interaction(&self) {
        let mut state = self.state.lock().await;
        state.pending_interactions = state.pending_interactions.saturating_add(1);
    }

    pub async fn end_interaction(&self) {
        let mut state = self.state.lock().await;
        state.pending_interactions = state.pending_interactions.saturating_sub(1);
    }

    #[cfg(test)]
    pub async fn pending_interactions(&self) -> usize {
        self.state.lock().await.pending_interactions
    }

    /// Remove a slot if it still points at `agent` (pump closed); does not shut it down.
    pub async fn forget(&self, agent: &Arc<dyn AgentApi>) {
        let mut state = self.state.lock().await;
        let key = state
            .slots
            .iter()
            .find(|(_, slot)| Arc::ptr_eq(&slot.agent, agent))
            .map(|(key, _)| key.clone());
        if let Some(key) = key {
            state.slots.remove(&key);
        }
    }

    /// Reap idle processes. Returns the number of agents shut down.
    pub async fn reap_idle(&self) -> usize {
        let now = Instant::now();
        let mut state = self.state.lock().await;
        if now < state.busy_until || state.pending_interactions > 0 {
            return 0;
        }
        let victims: Vec<PathBuf> = state
            .slots
            .iter()
            .filter(|(_, slot)| {
                slot.started.elapsed() >= self.config.min_age
                    && now.duration_since(slot.last_used) >= self.config.idle_ttl
            })
            .map(|(key, _)| key.clone())
            .collect();

        let mut reaped = Vec::new();
        for key in victims {
            if let Some(slot) = state.slots.remove(&key) {
                reaped.push(slot);
            }
        }
        drop(state);

        for slot in &reaped {
            eprintln!(
                "[hostd] reaping idle agent pid={:?} workspace={}",
                slot.agent.pid(),
                slot.workspace.display()
            );
            slot.agent.shutdown(self.config.grace).await;
        }
        reaped.len()
    }

    pub async fn shutdown_all(&self) {
        let slots = {
            let mut state = self.state.lock().await;
            let slots: Vec<Slot> = state.slots.drain().map(|(_, slot)| slot).collect();
            state.busy_until = Instant::now();
            slots
        };
        for slot in slots {
            slot.agent.shutdown(self.config.grace).await;
        }
    }

    pub async fn status(&self) -> AgentStatus {
        let state = self.state.lock().await;
        let Some(slot) = state.slots.values().next() else {
            return AgentStatus {
                state: "cold".into(),
                workspaces: state.workspaces.len(),
                last_error: state.last_error.clone(),
                ..AgentStatus::default()
            };
        };
        AgentStatus {
            state: "ready".into(),
            pid: slot.agent.pid(),
            rss_mb: slot.agent.rss_mb(),
            workspaces: state.workspaces.len().max(1),
            last_error: state.last_error.clone(),
        }
    }
}

#[cfg(test)]
pub mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering as AtomicOrdering};
    use std::sync::Mutex as StdMutex;
    use tokio::sync::broadcast;

    pub struct MockAgent {
        pub id: usize,
        pub workspace: PathBuf,
        pub commands: StdMutex<Vec<Value>>,
        pub requests: StdMutex<Vec<(String, Value)>>,
        pub responses: StdMutex<HashMap<String, Value>>,
        pub command_response: StdMutex<Option<Value>>,
        pub subscriptions: StdMutex<Vec<(String, Option<Value>)>>,
        pub shutdowns: AtomicUsize,
        event_tx: broadcast::Sender<Value>,
        request_tx: broadcast::Sender<Value>,
    }

    impl MockAgent {
        pub fn new(id: usize, workspace: PathBuf) -> Arc<Self> {
            let (event_tx, _) = broadcast::channel(64);
            let (request_tx, _) = broadcast::channel(64);
            Arc::new(Self {
                id,
                workspace,
                commands: StdMutex::new(Vec::new()),
                requests: StdMutex::new(Vec::new()),
                responses: StdMutex::new(HashMap::new()),
                command_response: StdMutex::new(None),
                subscriptions: StdMutex::new(Vec::new()),
                shutdowns: AtomicUsize::new(0),
                event_tx,
                request_tx,
            })
        }

        pub fn emit(&self, value: Value) {
            let _ = self.event_tx.send(value);
        }

        /// Canned response for one request method (rowsRange fixtures).
        pub fn respond(&self, method: &str, value: Value) {
            self.responses
                .lock()
                .unwrap()
                .insert(method.to_string(), value);
        }

        pub fn request_in(&self, value: Value) {
            let _ = self.request_tx.send(value);
        }

        /// Override the ACK of the next/successive commands (fork/rewind assertions).
        pub fn respond_command(&self, value: Value) {
            *self.command_response.lock().unwrap() = Some(value);
        }
    }

    #[async_trait]
    impl AgentApi for MockAgent {
        fn workspace(&self) -> &Path {
            &self.workspace
        }
        fn client_id(&self) -> &str {
            "mock-client"
        }
        fn pid(&self) -> Option<u32> {
            Some(1000 + self.id as u32)
        }
        fn rss_mb(&self) -> Option<u64> {
            Some(300)
        }
        async fn request(&self, method: &str, params: Value) -> Result<Value, String> {
            self.requests
                .lock()
                .unwrap()
                .push((method.to_string(), params));
            Ok(self
                .responses
                .lock()
                .unwrap()
                .get(method)
                .cloned()
                .unwrap_or_else(|| serde_json::json!({"ok": true})))
        }
        async fn command(&self, envelope: Value) -> Result<Value, String> {
            self.commands.lock().unwrap().push(envelope);
            if let Some(response) = self.command_response.lock().unwrap().clone() {
                return Ok(response);
            }
            Ok(serde_json::json!({
                "status": "accepted",
                "result": {"type": "createSession", "sessionId": "sess_mock"}
            }))
        }
        async fn subscribe(&self, topic: &str, extra: Option<Value>) -> Result<Value, String> {
            self.subscriptions
                .lock()
                .unwrap()
                .push((topic.to_string(), extra));
            Ok(serde_json::json!({
                "ack": {"subscriptionId": format!("sub-{}", topic), "mode": "snapshot", "logEpoch": "e1"}
            }))
        }
        async fn unsubscribe(&self, _topic: &str, _id: &str) -> Result<(), String> {
            Ok(())
        }
        fn events(&self) -> broadcast::Receiver<Value> {
            self.event_tx.subscribe()
        }
        fn requests(&self) -> broadcast::Receiver<Value> {
            self.request_tx.subscribe()
        }
        async fn shutdown(&self, _grace: Duration) {
            self.shutdowns.fetch_add(1, AtomicOrdering::SeqCst);
        }
    }

    pub struct MockFactory {
        spawns: AtomicUsize,
        agents: StdMutex<Vec<Arc<MockAgent>>>,
    }

    impl MockFactory {
        pub fn new() -> Arc<Self> {
            Arc::new(Self {
                spawns: AtomicUsize::new(0),
                agents: StdMutex::new(Vec::new()),
            })
        }

        pub fn spawn_count(&self) -> usize {
            self.spawns.load(AtomicOrdering::SeqCst)
        }

        pub fn agents(&self) -> Vec<Arc<MockAgent>> {
            self.agents.lock().unwrap().clone()
        }
    }

    #[async_trait]
    impl AgentFactory for MockFactory {
        async fn spawn(&self, _home: &Path, workspace: &Path) -> Result<Arc<dyn AgentApi>, String> {
            let id = self.spawns.fetch_add(1, AtomicOrdering::SeqCst) + 1;
            let agent = MockAgent::new(id, workspace.to_path_buf());
            self.agents.lock().unwrap().push(agent.clone());
            Ok(agent)
        }
    }

    fn supervisor(factory: Arc<MockFactory>, mode: AgentMode, ttl: Duration) -> Arc<Supervisor> {
        Supervisor::new(
            PathBuf::from("/tmp/zc-home"),
            PathBuf::from("/tmp/zc-default"),
            SupervisorConfig {
                mode,
                idle_ttl: ttl,
                grace: Duration::from_millis(1),
                min_age: Duration::ZERO,
                busy_hold: Duration::from_secs(60),
            },
            factory,
        )
    }

    #[tokio::test]
    async fn shared_mode_reuses_one_process_across_workspaces() {
        let factory = MockFactory::new();
        let supervisor = supervisor(factory.clone(), AgentMode::Shared, Duration::from_secs(600));
        let (first, started) = supervisor.ensure(Path::new("/tmp/ws-a")).await.unwrap();
        assert!(started);
        let (second, started) = supervisor.ensure(Path::new("/tmp/ws-b")).await.unwrap();
        assert!(!started);
        assert!(Arc::ptr_eq(&first, &second));
        assert_eq!(factory.spawn_count(), 1);
        let status = supervisor.status().await;
        assert_eq!(status.state, "ready");
        assert_eq!(status.workspaces, 2);
        assert_eq!(status.pid, Some(1001));
    }

    #[tokio::test]
    async fn per_workspace_mode_evicts_lru() {
        let factory = MockFactory::new();
        let supervisor = supervisor(
            factory.clone(),
            AgentMode::PerWorkspace,
            Duration::from_secs(600),
        );
        let (a, _) = supervisor.ensure(Path::new("/tmp/ws-a")).await.unwrap();
        let (b, _) = supervisor.ensure(Path::new("/tmp/ws-b")).await.unwrap();
        assert!(!Arc::ptr_eq(&a, &b));
        assert_eq!(factory.spawn_count(), 2);
        let agents = factory.agents();
        assert_eq!(agents[0].shutdowns.load(AtomicOrdering::SeqCst), 1);
        assert_eq!(agents[1].shutdowns.load(AtomicOrdering::SeqCst), 0);
        let (a2, _) = supervisor.ensure(Path::new("/tmp/ws-a")).await.unwrap();
        assert!(!Arc::ptr_eq(&a2, &b));
        assert_eq!(factory.spawn_count(), 3);
    }

    #[tokio::test]
    async fn idle_agent_is_reaped_and_respawned() {
        let factory = MockFactory::new();
        let supervisor = supervisor(
            factory.clone(),
            AgentMode::Shared,
            Duration::from_millis(20),
        );
        supervisor.ensure(Path::new("/tmp/ws")).await.unwrap();
        assert_eq!(supervisor.reap_idle().await, 0, "fresh agent is not reaped");
        tokio::time::sleep(Duration::from_millis(60)).await;
        assert_eq!(supervisor.reap_idle().await, 1);
        assert_eq!(supervisor.status().await.state, "cold");
        assert_eq!(
            factory.agents()[0].shutdowns.load(AtomicOrdering::SeqCst),
            1
        );
        let (_, started) = supervisor.ensure(Path::new("/tmp/ws")).await.unwrap();
        assert!(started);
        assert_eq!(factory.spawn_count(), 2);
    }

    #[tokio::test]
    async fn busy_sessions_and_interactions_block_reaping() {
        let factory = MockFactory::new();
        let supervisor = supervisor(factory, AgentMode::Shared, Duration::from_millis(10));
        supervisor.ensure(Path::new("/tmp/ws")).await.unwrap();
        tokio::time::sleep(Duration::from_millis(30)).await;

        supervisor.mark_busy().await;
        assert_eq!(supervisor.reap_idle().await, 0, "busy hold protects");

        // Expire the busy hold without waiting 60s: use a second supervisor state entry.
        let state = supervisor.state.lock().await;
        drop(state);
        let mut state = supervisor.state.lock().await;
        state.busy_until = Instant::now();
        drop(state);

        supervisor.begin_interaction().await;
        assert_eq!(
            supervisor.reap_idle().await,
            0,
            "pending interaction protects"
        );
        supervisor.end_interaction().await;
        assert_eq!(supervisor.reap_idle().await, 1);
    }

    #[tokio::test]
    async fn shutdown_all_stops_every_agent() {
        let factory = MockFactory::new();
        let supervisor = supervisor(
            factory.clone(),
            AgentMode::PerWorkspace,
            Duration::from_secs(600),
        );
        supervisor.ensure(Path::new("/tmp/ws-a")).await.unwrap();
        supervisor.ensure(Path::new("/tmp/ws-b")).await.unwrap();
        supervisor.shutdown_all().await;
        // The second spawn evicted the first, so both were shut down exactly once.
        let shutdowns: usize = factory
            .agents()
            .iter()
            .map(|agent| agent.shutdowns.load(AtomicOrdering::SeqCst))
            .sum();
        assert_eq!(shutdowns, 2);
        assert_eq!(supervisor.status().await.state, "cold");
    }

    #[tokio::test]
    async fn forget_only_removes_the_matching_agent() {
        let factory = MockFactory::new();
        let supervisor = supervisor(factory.clone(), AgentMode::Shared, Duration::from_secs(600));
        let (agent, _) = supervisor.ensure(Path::new("/tmp/ws")).await.unwrap();
        supervisor.forget(&agent).await;
        assert_eq!(supervisor.status().await.state, "cold");
        assert_eq!(
            factory.agents()[0].shutdowns.load(AtomicOrdering::SeqCst),
            0,
            "forget is not a shutdown"
        );
    }
}
