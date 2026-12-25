//! Remote SSH workspaces.
//!
//! This module used to live in the Tauri shell and held an `AppHandle` plus the legacy
//! `channelserver::Router`. It is now UI-agnostic: the host supplies an [`EventSink`] for
//! Domain RPC events (`evt.remote.status`, `evt.remote.closed`, …) and a [`RemotePort`] for the
//! few renderer-specific frames and background-task spawning. `zcode-hostd` wires a headless
//! port; the Tauri compatibility shell wires an `AppHandle`-backed port.
//!
//! Flow: `ssh` probe -> start a ZCode server on the remote loopback -> local `ssh -N -L`
//! tunnel -> `daemon::connect(/ws/host or /ws)`. Runtime assumptions: remote Linux x64,
//! key/agent auth, remote already has a ZCode server installation. We do not upload a runtime.
use crate::daemon::{self, DaemonHandle};
use crate::event::SharedSink;
use serde_json::{json, Value as J};
use std::collections::HashSet;
use std::future::Future;
use std::path::{Path, PathBuf};
use std::pin::Pin;
use std::sync::Arc;
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::process::Command;
use tokio::sync::Mutex;

/// A background future spawned on the host runtime.
pub type RemoteTask = Pin<Box<dyn Future<Output = ()> + Send>>;

/// Host-side hooks the remote manager needs but must not know the concrete transport for.
///
/// Implemented by the Tauri compatibility shell (renderer frames via `AppHandle`) and by a
/// headless port (`zcode-hostd`, tests) that ignores legacy frames.
pub trait RemotePort: Send + Sync {
    /// Legacy renderer event that maps to one `zshim-frame` (`MSG_EVENT_FIRE`).
    fn emit_legacy(&self, channel: &str, event: &str, listener: u32, payload: &J) {
        let _ = (channel, event, listener, payload);
    }

    /// Named renderer host events (`zshim-offer-scoped-port`, `zshim-remote-closed`, …).
    fn emit_host_event(&self, event: &str, payload: &J) {
        let _ = (event, payload);
    }

    /// Spawn a detached background task on the host's runtime.
    fn spawn(&self, task: RemoteTask);
}

/// Port for headless hosts and tests: no renderer frames, tokio spawn when a runtime exists.
#[derive(Debug, Default, Clone, Copy)]
pub struct HeadlessPort;

impl RemotePort for HeadlessPort {
    fn spawn(&self, task: RemoteTask) {
        if let Ok(handle) = tokio::runtime::Handle::try_current() {
            handle.spawn(task);
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct SshSpec {
    pub destination: String,
    pub port: Option<u16>,
    pub key: Option<String>,
}

/// Reject values that `ssh` could mistake for an option or that would smuggle a second token.
///
/// `ssh` is spawned with structured argv (never a shell), but a destination/user beginning with
/// `-` is parsed as an option (e.g. `-oProxyCommand=…`), and embedded whitespace lets a single
/// value pretend to be several arguments. Both are rejected here.
fn safe_ssh_token(value: &str, field: &str) -> Result<(), String> {
    if value.is_empty() {
        return Ok(());
    }
    if value.starts_with('-') {
        return Err(format!("{field}: must not start with '-'"));
    }
    if value.chars().any(|c| c.is_control() || c.is_whitespace()) {
        return Err(format!(
            "{field}: must not contain whitespace or control characters"
        ));
    }
    Ok(())
}

/// File paths (identity keys) may contain spaces on Windows but never control characters and
/// never a leading `-` (which `ssh -i` would accept as the value but shell wrappers may not).
fn safe_ssh_path(value: &str, field: &str) -> Result<(), String> {
    if value.starts_with('-') {
        return Err(format!("{field}: must not start with '-'"));
    }
    if value.chars().any(char::is_control) {
        return Err(format!("{field}: must not contain control characters"));
    }
    Ok(())
}

impl SshSpec {
    pub fn from_target(target: &J) -> Result<Self, String> {
        if target
            .get("password")
            .and_then(|v| v.as_str())
            .filter(|s| !s.is_empty())
            .is_some()
        {
            return Err("SSH password auth is not supported yet; use a key or ssh-agent".into());
        }
        let alias = target
            .get("sshConfigAlias")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .trim();
        let host = target
            .get("host")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .trim();
        let user = target
            .get("username")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .trim();
        safe_ssh_token(alias, "sshConfigAlias")?;
        safe_ssh_token(host, "host")?;
        safe_ssh_token(user, "username")?;
        let destination = if !alias.is_empty() {
            alias.to_string()
        } else if !host.is_empty() {
            if user.is_empty() {
                host.to_string()
            } else {
                format!("{user}@{host}")
            }
        } else {
            return Err("SSH target has no host/alias".into());
        };
        let port = target
            .get("port")
            .and_then(|v| v.as_u64())
            .filter(|p| *p > 0 && *p <= 65535)
            .map(|p| p as u16);
        if target.get("port").and_then(|v| v.as_u64()).is_some() && port.is_none() {
            return Err("ssh.port: must be 1..65535".into());
        }
        let key = target
            .get("privateKeyPath")
            .and_then(|v| v.as_str())
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty());
        if let Some(key) = &key {
            safe_ssh_path(key, "privateKeyPath")?;
        }
        Ok(Self {
            destination,
            port,
            key,
        })
    }

    fn base_args(&self) -> Vec<String> {
        let mut a: Vec<String> = vec![
            "-o".into(),
            "BatchMode=yes".into(),
            "-o".into(),
            "StrictHostKeyChecking=accept-new".into(),
            "-o".into(),
            "ConnectTimeout=15".into(),
            "-o".into(),
            "ServerAliveInterval=15".into(),
            "-o".into(),
            "ServerAliveCountMax=3".into(),
        ];
        if let Some(p) = self.port {
            a.push("-p".into());
            a.push(p.to_string());
        }
        if let Some(k) = &self.key {
            a.push("-i".into());
            a.push(k.clone());
        }
        a
    }

    fn ssh(&self) -> Command {
        let mut c = Command::new("ssh");
        c.args(self.base_args()).arg(&self.destination);
        #[cfg(windows)]
        {
            c.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
        }
        c
    }
}

pub struct RemoteSession {
    pub id: String,
    pub source_server_id: String,
    pub workspace_path: String,
    pub workspace_identity: String,
    pub target: J,
    pub daemon: Arc<DaemonHandle>,
    pub ssh: SshSpec,
    /// Remote `$HOME` from the SSH probe; used to synthesize host-level sessions on reuse.
    pub remote_home: String,
    pub remote_pid: Option<u32>,
    pub mode: String,
    pub profile_id: String,
    pub display_name: String,
    pub remote_version: Option<String>,
    tunnel: Mutex<Option<tokio::process::Child>>,
}

#[derive(Default)]
struct RemoteDirectory {
    generation: u64,
    profiles: Vec<J>,
    servers: Vec<J>,
    states: Vec<J>,
    history: Vec<J>,
}

/// Host-side remote project directory (the official Electron host's `remote-projects` channel).
/// Hosts are the SSH devices; entries cache the projects that exist on each remote server.
#[derive(Default)]
struct RemoteProjectDirectory {
    hosts: Vec<J>,
    entries: Vec<J>,
}

fn now_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

/// Where the desktop host remembers remote devices / project entries between launches.
/// Never writes into `~/.zcode` (that is the local daemon's runtime state).
pub fn default_state_path() -> Option<PathBuf> {
    crate::pathutil::state_dir().map(|dir| dir.join("remote-state.json"))
}

fn load_remote_state(
    path: Option<&Path>,
) -> (RemoteDirectory, RemoteProjectDirectory, Option<bool>) {
    let mut directory = RemoteDirectory::default();
    let mut projects = RemoteProjectDirectory::default();
    let Some(path) = path else {
        return (directory, projects, None);
    };
    let Ok(bytes) = std::fs::read(path) else {
        return (directory, projects, None);
    };
    let Ok(v) = serde_json::from_slice::<J>(&bytes) else {
        return (directory, projects, None);
    };
    if let Some(d) = v.get("directory") {
        directory.generation = d.get("generation").and_then(|x| x.as_u64()).unwrap_or(0);
        for (key, slot) in [
            ("profiles", &mut directory.profiles),
            ("servers", &mut directory.servers),
            ("states", &mut directory.states),
            ("history", &mut directory.history),
        ] {
            if let Some(a) = d.get(key).and_then(|x| x.as_array()) {
                *slot = a.clone();
            }
        }
    }
    // Nothing is connected at launch: surface the known devices as offline and let the project
    // flow reconnect on demand.
    for st in &mut directory.states {
        st["state"] = J::String("offline".into());
    }
    if let Some(p) = v.get("projects") {
        if let Some(a) = p.get("hosts").and_then(|x| x.as_array()) {
            projects.hosts = a.clone();
        }
        if let Some(a) = p.get("entries").and_then(|x| x.as_array()) {
            projects.entries = a.clone();
        }
    }
    let prefs = v
        .get("prefs")
        .and_then(|p| p.get("remoteStartupAutoReconnectEnabled"))
        .and_then(|x| x.as_bool());
    (directory, projects, prefs)
}

/// Deterministic UUID-shaped id so profiles stay stable across reconnects.
fn stable_uuid(seed: &str) -> String {
    fn fnv(seed: &str, salt: u64) -> u64 {
        let mut h = 0xcbf2_9ce4_8422_2325u64 ^ salt;
        for b in seed.bytes() {
            h ^= b as u64;
            h = h.wrapping_mul(0x100_0000_01b3);
        }
        h
    }
    let mut bytes = [0u8; 16];
    bytes[..8].copy_from_slice(&fnv(seed, 1).to_be_bytes());
    bytes[8..].copy_from_slice(&fnv(seed, 2).to_be_bytes());
    bytes[6] = (bytes[6] & 0x0f) | 0x40;
    bytes[8] = (bytes[8] & 0x3f) | 0x80;
    let hex: String = bytes.iter().map(|b| format!("{b:02x}")).collect();
    format!(
        "{}-{}-{}-{}-{}",
        &hex[0..8],
        &hex[8..12],
        &hex[12..16],
        &hex[16..20],
        &hex[20..32]
    )
}

pub struct RemoteManager {
    sink: SharedSink,
    port: Arc<dyn RemotePort>,
    state_path: Option<PathBuf>,
    sessions: Mutex<std::collections::HashMap<String, Arc<RemoteSession>>>,
    attachments: Mutex<std::collections::HashMap<String, Arc<RemoteSession>>>,
    cancelled: Mutex<HashSet<String>>,
    seq: Mutex<u64>,
    directory: Mutex<RemoteDirectory>,
    mgmt_listeners: Mutex<std::collections::HashMap<String, Vec<u32>>>,
    projects: Mutex<RemoteProjectDirectory>,
    /// `remoteStartupAutoReconnectEnabled` as last seen by the renderer (persisted with the
    /// directory); None means "never observed" (treat as enabled, matching the UI default).
    auto_reconnect: Mutex<Option<bool>>,
    auto_reconnect_started: std::sync::atomic::AtomicBool,
    /// Called after the source-server directory changes (online/offline) so the router can push a
    /// fresh window-controller snapshot; the renderer refreshes the project sidebar on revision
    /// bumps.
    on_change: std::sync::Mutex<Option<Arc<dyn Fn() + Send + Sync>>>,
}

fn now_nanos() -> u128 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0)
}

fn shq(s: &str) -> String {
    format!("'{}'", s.replace('\'', "'\\''"))
}

fn trunc(s: &str, n: usize) -> String {
    let cut: String = s.chars().take(n).collect();
    cut
}

fn free_local_port() -> Result<u16, String> {
    let l = std::net::TcpListener::bind("127.0.0.1:0").map_err(|e| format!("bind local: {e}"))?;
    let p = l.local_addr().map_err(|e| e.to_string())?.port();
    drop(l);
    Ok(p)
}

async fn ssh_exec(spec: &SshSpec, script: &str, timeout: Duration) -> Result<String, String> {
    let mut c = spec.ssh();
    c.arg(format!("sh -lc {}", shq(script)));
    c.stdin(std::process::Stdio::null())
        .stdout(std::process::Stdio::piped())
        .stderr(std::process::Stdio::piped());
    let out = tokio::time::timeout(timeout, c.output())
        .await
        .map_err(|_| "ssh command timed out".to_string())?
        .map_err(|e| format!("ssh spawn: {e}"))?;
    let stdout = String::from_utf8_lossy(&out.stdout).to_string();
    let stderr = String::from_utf8_lossy(&out.stderr).to_string();
    if !out.status.success() {
        return Err(format!(
            "ssh exit {}: {}",
            out.status.code().unwrap_or(-1),
            trunc(stderr.trim(), 400)
        ));
    }
    Ok(stdout)
}

struct Probe {
    os: String,
    arch: String,
    home: String,
    zcode: Option<String>,
    release_core: Option<String>,
}

fn parse_probe(stdout: &str) -> Probe {
    let mut os = String::new();
    let mut arch = String::new();
    let mut home = String::new();
    let mut zcode = None;
    let mut release_core = None;
    for line in stdout.lines() {
        if let Some(v) = line.strip_prefix("OS=") {
            os = v.trim().to_string();
        } else if let Some(v) = line.strip_prefix("ARCH=") {
            arch = v.trim().to_string();
        } else if let Some(v) = line.strip_prefix("HOME=") {
            home = v.trim().to_string();
        } else if let Some(v) = line.strip_prefix("ZCODE=") {
            let v = v.trim();
            if !v.is_empty() {
                zcode = Some(v.to_string());
            }
        } else if let Some(v) = line.strip_prefix("RELEASE=") {
            let v = v.trim();
            if !v.is_empty() {
                release_core = Some(v.to_string());
            }
        }
    }
    Probe {
        os,
        arch,
        home,
        zcode,
        release_core,
    }
}

async fn http_request(
    port: u16,
    method: &str,
    path: &str,
    headers: &[(String, String)],
) -> Result<(u16, String), String> {
    let mut stream = tokio::net::TcpStream::connect(("127.0.0.1", port))
        .await
        .map_err(|e| format!("http connect: {e}"))?;
    let mut req = format!(
        "{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\nContent-Length: 0\r\n"
    );
    for (k, v) in headers {
        req.push_str(&format!("{k}: {v}\r\n"));
    }
    req.push_str("\r\n");
    stream
        .write_all(req.as_bytes())
        .await
        .map_err(|e| format!("http write: {e}"))?;
    let mut buf = Vec::new();
    let _ = tokio::time::timeout(Duration::from_secs(5), stream.read_to_end(&mut buf)).await;
    let text = String::from_utf8_lossy(&buf);
    let (head, body) = text.split_once("\r\n\r\n").unwrap_or((text.as_ref(), ""));
    let status = head
        .lines()
        .next()
        .and_then(|l| l.split_whitespace().nth(1))
        .and_then(|s| s.parse::<u16>().ok())
        .unwrap_or(0);
    let body = if head
        .to_ascii_lowercase()
        .contains("transfer-encoding: chunked")
    {
        dechunk(body)
    } else {
        body.to_string()
    };
    Ok((status, body))
}

fn dechunk(mut body: &str) -> String {
    let mut out = String::new();
    while let Some((size_line, rest)) = body.split_once("\r\n") {
        let size = usize::from_str_radix(size_line.trim().split(';').next().unwrap_or("0"), 16)
            .unwrap_or(0);
        if size == 0 {
            break;
        }
        if rest.len() < size {
            out.push_str(&rest[..size.min(rest.len())]);
            break;
        }
        out.push_str(&rest[..size]);
        let after = &rest[size..];
        body = after.strip_prefix("\r\n").unwrap_or(after);
    }
    out
}

async fn http_json(port: u16, path: &str, token: &str) -> Result<J, String> {
    let headers = if token.is_empty() {
        vec![]
    } else {
        vec![("authorization".to_string(), format!("Bearer {token}"))]
    };
    let (status, body) = http_request(port, "GET", path, &headers).await?;
    if status != 200 {
        return Err(format!(
            "GET {path} -> HTTP {status}: {}",
            trunc(&body, 200)
        ));
    }
    serde_json::from_str(body.trim()).map_err(|e| format!("GET {path} json: {e}"))
}

impl RemoteManager {
    /// Create a manager backed by the host's event sink and renderer port.
    ///
    /// `state_path` is where the device/project directory is persisted (`remote-state.json`);
    /// the Tauri shell uses the GUI state dir, `zcode-hostd` uses its profile home.
    pub fn new(
        sink: SharedSink,
        port: Arc<dyn RemotePort>,
        state_path: Option<PathBuf>,
    ) -> Arc<Self> {
        let (directory, projects, auto_reconnect) = load_remote_state(state_path.as_deref());
        Arc::new(Self {
            sink,
            port,
            state_path,
            sessions: Mutex::new(std::collections::HashMap::new()),
            attachments: Mutex::new(std::collections::HashMap::new()),
            cancelled: Mutex::new(HashSet::new()),
            seq: Mutex::new(1),
            directory: Mutex::new(directory),
            mgmt_listeners: Mutex::new(std::collections::HashMap::new()),
            projects: Mutex::new(projects),
            auto_reconnect: Mutex::new(auto_reconnect),
            auto_reconnect_started: std::sync::atomic::AtomicBool::new(false),
            on_change: std::sync::Mutex::new(None),
        })
    }

    /// Convenience for hosts that persist in the default GUI state directory.
    pub fn with_default_state(sink: SharedSink, port: Arc<dyn RemotePort>) -> Arc<Self> {
        Self::new(sink, port, default_state_path())
    }

    /// The state file used by this manager (for tests and diagnostics).
    pub fn state_path(&self) -> Option<&Path> {
        self.state_path.as_deref()
    }

    pub fn set_on_change(&self, cb: Arc<dyn Fn() + Send + Sync>) {
        *self.on_change.lock().unwrap() = Some(cb);
    }

    fn notify_change(&self) {
        let cb = self.on_change.lock().unwrap().clone();
        if let Some(cb) = cb {
            cb();
            // The renderer fetches its directory during boot; a revision bump that lands while
            // that fetch is in flight can be coalesced away. Re-push once the UI has settled so
            // directory listeners re-read the source-server state.
            let later = cb.clone();
            self.port.spawn(Box::pin(async move {
                tokio::time::sleep(Duration::from_secs(3)).await;
                later();
            }));
        }
    }

    /// Emit a Domain RPC `remote` status event and refresh the task/project index.
    fn emit_status(&self, state: &J) {
        self.sink.emit("evt.remote.status", state.clone());
        self.sink.emit(
            "evt.task.index",
            json!({"revision": 0, "changedTaskIds": []}),
        );
    }

    /// Emit a Domain RPC `remote.closed` event for a torn-down session.
    fn emit_closed(&self, session_id: &str, reason: &str) {
        self.sink.emit(
            "evt.remote.closed",
            json!({"remoteSessionId": session_id, "reason": reason}),
        );
    }

    /// App exit: close the local SSH tunnels owned by this process. The remote core keeps
    /// running (it is a reusable service); only the ssh -N forwards would otherwise be orphaned.
    pub async fn shutdown(&self) {
        let sessions: Vec<Arc<RemoteSession>> =
            self.sessions.lock().await.values().cloned().collect();
        let mut killed = 0;
        for s in sessions {
            if let Some(mut child) = s.tunnel.lock().await.take() {
                let _ = child.start_kill();
                killed += 1;
            }
        }
        eprintln!("[remote] shutdown: closed {killed} SSH tunnel(s)");
    }

    /// Persist the device/project directory (best effort; never touches ~/.zcode).
    async fn persist(&self) {
        let Some(path) = self.state_path.clone() else {
            return;
        };
        let directory = {
            let d = self.directory.lock().await;
            json!({
                "generation": d.generation,
                "profiles": d.profiles,
                "servers": d.servers,
                "states": d.states,
                "history": d.history,
            })
        };
        let projects = {
            let p = self.projects.lock().await;
            json!({"hosts": p.hosts, "entries": p.entries})
        };
        let prefs = json!({
            "remoteStartupAutoReconnectEnabled": *self.auto_reconnect.lock().await,
        });
        let payload = json!({"directory": directory, "projects": projects, "prefs": prefs});
        if let Some(parent) = path.parent() {
            let _ = std::fs::create_dir_all(parent);
        }
        let tmp = path.with_extension("json.tmp");
        if std::fs::write(&tmp, payload.to_string()).is_ok() {
            let _ = std::fs::rename(&tmp, &path);
        }
    }

    pub fn host_id_for(source_server_id: &str) -> String {
        format!("remote:server:{source_server_id}")
    }

    pub async fn session_by_host_id(&self, host_id: &str) -> Option<Arc<RemoteSession>> {
        let sid = host_id.strip_prefix("remote:server:")?;
        self.sessions
            .lock()
            .await
            .values()
            .find(|s| s.source_server_id == sid)
            .cloned()
    }

    async fn project_host_json(&self, host_id: &str) -> Option<J> {
        let d = self.projects.lock().await;
        d.hosts
            .iter()
            .find(|h| h.get("id").and_then(|v| v.as_str()) == Some(host_id))
            .cloned()
    }

    pub async fn project_read_directory(&self) -> J {
        let online: Vec<String> = {
            let sessions = self.sessions.lock().await;
            sessions
                .values()
                .map(|s| Self::host_id_for(&s.source_server_id))
                .collect()
        };
        let d = self.projects.lock().await;
        let hosts: Vec<J> = d
            .hosts
            .iter()
            .map(|h| {
                let mut h = h.clone();
                let id = h
                    .get("id")
                    .and_then(|v| v.as_str())
                    .unwrap_or("")
                    .to_string();
                let status = if online.contains(&id) {
                    "online"
                } else {
                    "offline"
                };
                h["connectionStatus"] = J::String(status.into());
                h["lastConnectionStatus"] = J::String(status.into());
                h
            })
            .collect();
        json!({"hosts": hosts, "entries": d.entries})
    }

    pub async fn project_save_host(&self, input: &J) -> J {
        let id = input
            .get("id")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let target = input.get("target").cloned().unwrap_or(J::Null);
        let mut d = self.projects.lock().await;
        let existing = d
            .hosts
            .iter()
            .find(|h| h.get("id").and_then(|v| v.as_str()) == Some(id.as_str()))
            .cloned();
        let membership = existing
            .as_ref()
            .and_then(|h| {
                h.get("membershipId")
                    .and_then(|v| v.as_str())
                    .map(String::from)
            })
            .unwrap_or_else(|| stable_uuid(&format!("remote-project-host:{id}")));
        let position = existing
            .as_ref()
            .and_then(|h| h.get("position").and_then(|v| v.as_i64()))
            .unwrap_or(d.hosts.len() as i64);
        let display_name = input
            .get("displayName")
            .and_then(|v| v.as_str())
            .map(str::trim)
            .filter(|name| !name.is_empty())
            .map(|name| name.to_string())
            .or_else(|| {
                existing
                    .as_ref()
                    .and_then(|h| h.get("displayName").and_then(|v| v.as_str()))
                    .map(|name| name.to_string())
            });
        let mut host = json!({
            "id": id,
            "membershipId": membership,
            "kind": "ssh",
            "target": target,
            "position": position,
        });
        if let Some(name) = display_name {
            host["displayName"] = J::String(name);
        }
        d.hosts
            .retain(|h| h.get("id").and_then(|v| v.as_str()) != Some(id.as_str()));
        d.hosts.push(host.clone());
        drop(d);
        self.persist().await;
        host
    }

    pub async fn project_bind_host(&self, input: &J) -> J {
        let id = input
            .get("id")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let resolved = input
            .get("resolvedId")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let expected = input
            .get("membershipId")
            .and_then(|v| v.as_str())
            .unwrap_or("");
        let mut d = self.projects.lock().await;
        let Some(source) = d
            .hosts
            .iter()
            .find(|h| {
                h.get("id").and_then(|v| v.as_str()) == Some(id.as_str())
                    && h.get("membershipId").and_then(|v| v.as_str()) == Some(expected)
            })
            .cloned()
        else {
            return J::Null;
        };
        if resolved.is_empty() || resolved == id {
            return source;
        }
        if d.hosts
            .iter()
            .any(|h| h.get("id").and_then(|v| v.as_str()) == Some(resolved.as_str()))
        {
            return d
                .hosts
                .iter()
                .find(|h| h.get("id").and_then(|v| v.as_str()) == Some(resolved.as_str()))
                .cloned()
                .unwrap_or(J::Null);
        }
        d.hosts
            .retain(|h| h.get("id").and_then(|v| v.as_str()) != Some(id.as_str()));
        for e in d.entries.iter_mut() {
            if e.get("hostId").and_then(|v| v.as_str()) == Some(id.as_str()) {
                e["hostId"] = J::String(resolved.clone());
            }
        }
        let mut host = source;
        host["id"] = J::String(resolved.clone());
        d.hosts.push(host.clone());
        drop(d);
        self.persist().await;
        host
    }

    pub async fn project_add_entry(&self, input: &J) -> J {
        let host_id = input
            .get("hostId")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let project = input.get("project").cloned().unwrap_or(J::Null);
        let project_id = project
            .get("projectId")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let mut d = self.projects.lock().await;
        let existing = d
            .entries
            .iter()
            .find(|e| {
                e.get("hostId").and_then(|v| v.as_str()) == Some(host_id.as_str())
                    && e.get("projectId").and_then(|v| v.as_str()) == Some(project_id.as_str())
            })
            .cloned();
        let entry_id = existing
            .as_ref()
            .and_then(|e| e.get("id").and_then(|v| v.as_str()).map(String::from))
            .unwrap_or_else(|| {
                stable_uuid(&format!("remote-project-entry:{host_id}:{project_id}"))
            });
        let entry = json!({
            "id": entry_id,
            "hostId": host_id,
            "projectId": project_id,
            "name": project.get("name").cloned().unwrap_or(J::String("Project".into())),
            "roots": project.get("roots").cloned().unwrap_or(json!([])),
            "legacyWorkspace": J::Null,
            "lastSyncedAt": now_ms(),
            "deleted": project.get("deleted").and_then(|v| v.as_bool()).unwrap_or(false),
        });
        d.entries.retain(|e| {
            e.get("id").and_then(|v| v.as_str()) != entry.get("id").and_then(|v| v.as_str())
        });
        d.entries.push(entry.clone());
        drop(d);
        self.persist().await;
        entry
    }

    pub async fn project_refresh_entry(&self, input: &J) -> J {
        let entry_id = input.get("entryId").and_then(|v| v.as_str()).unwrap_or("");
        let project = input.get("project").cloned().unwrap_or(J::Null);
        let mut d = self.projects.lock().await;
        let mut changed = false;
        if let Some(e) = d
            .entries
            .iter_mut()
            .find(|e| e.get("id").and_then(|v| v.as_str()) == Some(entry_id))
        {
            if e.get("name") != project.get("name") || e.get("roots") != project.get("roots") {
                changed = true;
            }
            e["name"] = project.get("name").cloned().unwrap_or(J::Null);
            e["roots"] = project.get("roots").cloned().unwrap_or(json!([]));
            e["lastSyncedAt"] = json!(now_ms());
            if let Some(del) = project.get("deleted").and_then(|v| v.as_bool()) {
                e["deleted"] = json!(del);
            }
        }
        drop(d);
        self.persist().await;
        json!({"applied": true, "changed": changed})
    }

    pub async fn project_remove_entry(&self, entry_id: &str) -> J {
        let mut d = self.projects.lock().await;
        d.entries
            .retain(|e| e.get("id").and_then(|v| v.as_str()) != Some(entry_id));
        drop(d);
        self.persist().await;
        json!({})
    }

    pub async fn project_remove_host(&self, host_id: &str) -> J {
        let mut d = self.projects.lock().await;
        d.hosts
            .retain(|h| h.get("id").and_then(|v| v.as_str()) != Some(host_id));
        d.entries
            .retain(|e| e.get("hostId").and_then(|v| v.as_str()) != Some(host_id));
        drop(d);
        self.persist().await;
        json!({})
    }

    // ---- Domain RPC surface (`remote.*`) -------------------------------------------------
    //
    // These are the stable, UI-agnostic entry points used by `zcode-hostd` and the Avalonia
    // client. They wrap the renderer-oriented `project_*` helpers so both hosts share one
    // implementation of persistence, validation and state transitions.

    /// `remote.listHosts`: saved SSH devices, their projects and the startup-reconnect pref.
    pub async fn list_hosts(&self) -> J {
        let directory = self.project_read_directory().await;
        let auto_reconnect = self.auto_reconnect_enabled().await;
        json!({
            "hosts": directory.get("hosts").cloned().unwrap_or_else(|| json!([])),
            "entries": directory.get("entries").cloned().unwrap_or_else(|| json!([])),
            "autoReconnect": auto_reconnect,
        })
    }

    /// `remote.saveHost`: validate an SSH target, then persist (create or update) the device.
    pub async fn save_host(&self, input: &J) -> Result<J, String> {
        let id = input
            .get("id")
            .and_then(|v| v.as_str())
            .map(str::trim)
            .filter(|id| !id.is_empty())
            .ok_or_else(|| "remote.saveHost: id is required".to_string())?
            .to_string();
        let target = input.get("target").cloned().unwrap_or(J::Null);
        // Reject ambiguous/injectable targets before anything is stored or spawned.
        SshSpec::from_target(&target)?;
        let sanitized = sanitize_target(&target);
        let display_name = input
            .get("displayName")
            .and_then(|v| v.as_str())
            .map(str::trim)
            .filter(|name| !name.is_empty());
        Ok(self
            .project_save_host(&json!({
                "id": id,
                "target": sanitized,
                "displayName": display_name,
            }))
            .await)
    }

    /// `remote.removeHost`: forget a device and its cached remote projects.
    pub async fn remove_host(self: &Arc<Self>, host_id: &str) -> Result<J, String> {
        if host_id.trim().is_empty() {
            return Err("remote.removeHost: hostId is required".into());
        }
        if let Some(session) = self.session_by_host_id(host_id).await {
            self.disconnect_source(&session.source_server_id).await;
        }
        let _ = self.project_remove_host(host_id).await;
        Ok(json!({"removed": host_id, "hosts": self.list_hosts().await["hosts"].clone()}))
    }

    /// `remote.readDirectory`: hosts + cached projects with live online/offline status.
    pub async fn read_directory(&self) -> J {
        self.project_read_directory().await
    }

    /// `remote.addProject`: cache one remote project under a device.
    pub async fn add_project(&self, input: &J) -> Result<J, String> {
        let host_id = input
            .get("hostId")
            .and_then(|v| v.as_str())
            .map(str::trim)
            .filter(|id| !id.is_empty())
            .ok_or_else(|| "remote.addProject: hostId is required".to_string())?;
        if self.project_host_json(host_id).await.is_none() {
            return Err(format!("remote.addProject: unknown host {host_id}"));
        }
        if input.get("project").is_none() {
            return Err("remote.addProject: project is required".into());
        }
        Ok(self.project_add_entry(input).await)
    }

    /// `remote.removeProject`: drop one cached remote project entry.
    pub async fn remove_project(&self, entry_id: &str) -> Result<J, String> {
        if entry_id.trim().is_empty() {
            return Err("remote.removeProject: entryId is required".into());
        }
        let _ = self.project_remove_entry(entry_id).await;
        Ok(json!({"removed": entry_id}))
    }

    /// `remote.status`: connection state for every device (no SSH side effects).
    pub async fn status(&self) -> J {
        self.list_hosts().await
    }

    /// `remote.connect`: open (or reuse) the SSH tunnel for a saved device.
    pub async fn connect_host(self: &Arc<Self>, host_id: &str) -> Result<J, String> {
        self.project_connect_host(host_id).await
    }

    /// `remote.disconnect`: close this process's tunnel(s) for a device, keeping the remote core.
    pub async fn disconnect_host(self: &Arc<Self>, host_id: &str) -> Result<J, String> {
        let Some(session) = self.session_by_host_id(host_id).await else {
            return Ok(json!({
                "hostId": host_id,
                "connectionStatus": "offline",
                "alreadyDisconnected": true,
            }));
        };
        self.disconnect_source(&session.source_server_id).await;
        Ok(json!({
            "hostId": host_id,
            "connectionStatus": "offline",
            "alreadyDisconnected": false,
        }))
    }

    /// The persisted `remoteStartupAutoReconnectEnabled` preference (defaults to enabled).
    pub async fn auto_reconnect_enabled(&self) -> bool {
        self.auto_reconnect.lock().await.unwrap_or(true)
    }

    /// Persist the startup auto-reconnect preference (called by `remote.setAutoReconnect`).
    pub async fn set_auto_reconnect(&self, enabled: bool) -> J {
        *self.auto_reconnect.lock().await = Some(enabled);
        self.persist().await;
        json!({"autoReconnect": enabled})
    }

    /// On cold start, reconnect recently-online devices when the preference allows it. Safe to
    /// call repeatedly: only the first call with a runtime does anything.
    pub async fn maybe_startup_reconnect(self: &Arc<Self>) {
        if !self.auto_reconnect_enabled().await {
            return;
        }
        if self
            .auto_reconnect_started
            .swap(true, std::sync::atomic::Ordering::SeqCst)
        {
            return;
        }
        let me = self.clone();
        self.port
            .spawn(Box::pin(async move { me.auto_connect().await }));
    }

    /// Create a new window session for one workspace on an already-connected host, sharing the
    /// SSH tunnel/daemon (the remote core is per source server, not per workspace).
    pub async fn ensure_workspace_session(
        self: &Arc<Self>,
        host_id: &str,
        workspace_path: &str,
    ) -> Option<(Arc<RemoteSession>, bool)> {
        let base = self.session_by_host_id(host_id).await?;
        let identity = format!("remote:server:{}:{}", base.source_server_id, workspace_path);
        if let Some(existing) = self
            .sessions
            .lock()
            .await
            .values()
            .find(|s| s.workspace_identity == identity)
            .cloned()
        {
            return Some((existing, false));
        }
        let seq = {
            let mut s = self.seq.lock().await;
            let v = *s;
            *s += 1;
            v
        };
        let session = Arc::new(RemoteSession {
            id: format!("remote-{}-{}", now_nanos(), seq),
            source_server_id: base.source_server_id.clone(),
            workspace_path: workspace_path.to_string(),
            workspace_identity: identity,
            target: base.target.clone(),
            daemon: base.daemon.clone(),
            ssh: base.ssh.clone(),
            remote_home: base.remote_home.clone(),
            remote_pid: None,
            mode: base.mode.clone(),
            profile_id: base.profile_id.clone(),
            display_name: base.display_name.clone(),
            remote_version: base.remote_version.clone(),
            tunnel: Mutex::new(None),
        });
        self.sessions
            .lock()
            .await
            .insert(session.id.clone(), session.clone());
        Some((session, true))
    }

    /// Hand a scoped service port for an already-connected workspace to the renderer.
    pub async fn offer_scoped_port(&self, session: &Arc<RemoteSession>, attachment_id: &str) {
        self.attachments
            .lock()
            .await
            .insert(attachment_id.to_string(), session.clone());
        let payload = json!({
            "attachmentId": attachment_id,
            "sessionId": session.id,
            "sourceServerId": session.source_server_id,
            "target": session.target,
            "workspacePath": session.workspace_path,
            "workspaceIdentity": session.workspace_identity,
        });
        self.port
            .emit_host_event("zshim-offer-scoped-port", &payload);
        eprintln!(
            "[remote] offered scoped port {} for {}",
            attachment_id, session.workspace_identity
        );
    }

    pub async fn project_connect_host(self: &Arc<Self>, host_id: &str) -> Result<J, String> {
        let host = self
            .project_host_json(host_id)
            .await
            .ok_or_else(|| "remote-project.host-not-found".to_string())?;
        if self.session_by_host_id(host_id).await.is_some() {
            let mut host = host;
            host["connectionStatus"] = J::String("online".into());
            host["lastConnectionStatus"] = J::String("online".into());
            return Ok(host);
        }
        let target = host
            .get("target")
            .cloned()
            .ok_or_else(|| "remote-project.host-not-found".to_string())?;
        let request_id = format!("host-connect-{:x}", now_nanos());
        let attachment = format!("host-attach-{:x}", now_nanos());
        let res = self
            .connect(target, request_id, json!({}), attachment)
            .await;
        if res.get("success").and_then(|v| v.as_bool()) != Some(true) {
            return Err(res
                .get("error")
                .and_then(|v| v.as_str())
                .unwrap_or("remote connect failed")
                .to_string());
        }
        let mut host = self
            .project_host_json(host_id)
            .await
            .ok_or_else(|| "remote-project.host-not-found".to_string())?;
        host["connectionStatus"] = J::String("online".into());
        host["lastConnectionStatus"] = J::String("online".into());
        Ok(host)
    }

    /// The renderer's `setting.get`/`setting.update` payloads expose the startup auto-reconnect
    /// preference. Remember it (persisted) and, on the first settings load of a run, reconnect the
    /// devices that were online recently — the renderer only owns the toggle UI; the actual
    /// startup reconnect is a host responsibility.
    pub async fn observe_settings(self: &Arc<Self>, v: &J) {
        let field = v
            .get("remoteStartupAutoReconnectEnabled")
            .or_else(|| v.get("settings")?.get("remoteStartupAutoReconnectEnabled"))
            .and_then(|x| x.as_bool());
        let mut pref = self.auto_reconnect.lock().await;
        let previous = *pref;
        let enabled = field.unwrap_or_else(|| previous.unwrap_or(true));
        let changed = field.is_some() && previous != field;
        if let Some(f) = field {
            *pref = Some(f);
        }
        let first = !self
            .auto_reconnect_started
            .swap(true, std::sync::atomic::Ordering::SeqCst);
        drop(pref);
        if changed {
            self.persist().await;
        }
        if first && enabled {
            let me = self.clone();
            self.port
                .spawn(Box::pin(async move { me.auto_connect().await }));
        }
    }

    async fn auto_connect(self: &Arc<Self>) {
        let now = now_ms();
        let cutoff = 7 * 24 * 60 * 60 * 1000;
        let mut targets: Vec<(String, J)> = Vec::new();
        {
            let d = self.directory.lock().await;
            for p in &d.profiles {
                if p.get("lifecycleState").and_then(|x| x.as_str()) == Some("retired") {
                    continue;
                }
                let last = p
                    .get("lastConnectedAt")
                    .and_then(|x| x.as_i64())
                    .unwrap_or(0);
                if last > 0 && now.saturating_sub(last) > cutoff {
                    continue;
                }
                let (Some(pid), Some(target)) = (
                    p.get("profileId").and_then(|x| x.as_str()),
                    p.get("target").cloned(),
                ) else {
                    continue;
                };
                if target.get("kind").and_then(|x| x.as_str()) != Some("ssh") {
                    continue;
                }
                targets.push((pid.to_string(), target));
            }
        }
        if targets.is_empty() {
            return;
        }
        self.log(
            "auto-reconnect",
            "info",
            format!("startup reconnect: {} device(s)", targets.len()),
        );
        for (pid, target) in targets {
            if self
                .sessions
                .lock()
                .await
                .values()
                .any(|s| s.profile_id == pid)
            {
                continue;
            }
            let request_id = format!("auto-{pid}");
            let attachment = format!("auto-attach-{:x}", now_nanos());
            let v = self
                .connect(target, request_id.clone(), json!({}), attachment)
                .await;
            if v.get("success").and_then(|x| x.as_bool()) == Some(true) {
                self.log(&request_id, "info", "startup reconnect ok");
            } else {
                self.log(
                    &request_id,
                    "warn",
                    format!(
                        "startup reconnect failed: {}",
                        trunc(
                            &v.get("error")
                                .and_then(|x| x.as_str())
                                .map(String::from)
                                .unwrap_or_else(|| v.to_string()),
                            200
                        )
                    ),
                );
            }
        }
    }

    /// An already-connected SSH target can serve any workspace on the same source server: reuse
    /// its daemon instead of probing/opening a second tunnel.
    async fn find_reusable_session(
        &self,
        spec: &SshSpec,
        workspace_path: Option<&str>,
    ) -> Option<Arc<RemoteSession>> {
        let sessions = self.sessions.lock().await;
        let mut matching: Vec<Arc<RemoteSession>> = sessions
            .values()
            .filter(|s| s.ssh == *spec)
            .cloned()
            .collect();
        if let Some(p) = workspace_path {
            if let Some(s) = matching.iter().find(|s| s.workspace_path == p) {
                return Some(s.clone());
            }
        }
        matching.sort_by(|a, b| a.workspace_identity.cmp(&b.workspace_identity));
        matching.into_iter().next()
    }

    /// Window session for another workspace sharing an existing source-server connection.
    async fn shared_session(
        &self,
        base: &Arc<RemoteSession>,
        workspace_path: &str,
    ) -> Arc<RemoteSession> {
        let identity = format!("remote:server:{}:{}", base.source_server_id, workspace_path);
        let seq = {
            let mut s = self.seq.lock().await;
            let v = *s;
            *s += 1;
            v
        };
        let session = Arc::new(RemoteSession {
            id: format!("remote-{}-{}", now_nanos(), seq),
            source_server_id: base.source_server_id.clone(),
            workspace_path: workspace_path.to_string(),
            workspace_identity: identity,
            target: base.target.clone(),
            daemon: base.daemon.clone(),
            ssh: base.ssh.clone(),
            remote_home: base.remote_home.clone(),
            remote_pid: None,
            mode: base.mode.clone(),
            profile_id: base.profile_id.clone(),
            display_name: base.display_name.clone(),
            remote_version: base.remote_version.clone(),
            tunnel: Mutex::new(None),
        });
        self.sessions
            .lock()
            .await
            .insert(session.id.clone(), session.clone());
        session
    }

    /// User-initiated disconnect: close the WS/tunnel for every window session of a source server,
    /// mark the device offline, but leave the remote core running for the next connect.
    pub async fn disconnect_source(self: &Arc<Self>, source_server_id: &str) {
        let removed: Vec<Arc<RemoteSession>> = {
            let mut sessions = self.sessions.lock().await;
            let ids: Vec<String> = sessions
                .values()
                .filter(|s| s.source_server_id == source_server_id)
                .map(|s| s.id.clone())
                .collect();
            ids.iter().filter_map(|id| sessions.remove(id)).collect()
        };
        self.attachments
            .lock()
            .await
            .retain(|_, s| s.source_server_id != source_server_id);
        for s in &removed {
            if let Some(mut child) = s.tunnel.lock().await.take() {
                let _ = child.start_kill();
            }
            self.mgmt_offline(s).await;
            self.emit_closed(&s.id, "disconnected");
            self.port.emit_host_event(
                "zshim-remote-closed",
                &json!({"remoteSessionId": s.id, "reason": "disconnected"}),
            );
        }
        self.persist().await;
        self.log(
            "disconnect-source",
            "info",
            format!(
                "disconnected {} session(s) for {source_server_id}",
                removed.len()
            ),
        );
    }

    pub async fn mgmt_add_listener(&self, event: &str, renderer_id: u32) {
        let mut lists = self.mgmt_listeners.lock().await;
        let ids = lists.entry(event.to_string()).or_default();
        if !ids.contains(&renderer_id) {
            ids.push(renderer_id);
        }
    }

    pub async fn mgmt_remove_listener(&self, renderer_id: u32) {
        for ids in self.mgmt_listeners.lock().await.values_mut() {
            ids.retain(|id| *id != renderer_id);
        }
    }

    pub async fn mgmt_snapshot(&self) -> J {
        let d = self.directory.lock().await;
        json!({
            "generation": d.generation,
            "profiles": d.profiles,
            "servers": d.servers,
            "workspaceHistory": d.history,
            "states": d.states,
            "failedPathCount": 0,
            "abandonedPathCount": 0,
            "migrationCounts": d.servers.iter().map(|s| json!({
                "sourceServerId": s.get("sourceServerId").cloned().unwrap_or(J::Null),
                "status": "available",
                "failedPathCount": 0,
                "abandonedPathCount": 0,
            })).collect::<Vec<_>>(),
        })
    }

    async fn mgmt_emit(&self, event: &str, payload: &J) {
        let ids = self
            .mgmt_listeners
            .lock()
            .await
            .get(event)
            .cloned()
            .unwrap_or_default();
        for id in ids {
            self.port
                .emit_legacy("source-server-management", event, id, payload);
        }
    }

    async fn mgmt_register(&self, s: &RemoteSession) {
        let now = now_ms();
        // Keep privateKeyPath in the profile target: the renderer's reconnect flow uses it to
        // decide whether a usable key credential exists (passwords are not persisted here).
        let target = s.target.clone();
        let host = target
            .get("host")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let user = target
            .get("username")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let version = s.remote_version.clone().unwrap_or_default();
        let mut state = json!({
            "profileId": s.profile_id,
            "sourceServerId": s.source_server_id,
            "state": "online",
            "updateAvailability": "none",
            "updatedAt": now,
        });
        if !version.is_empty() {
            state["currentVersion"] = J::String(version.clone());
        }
        let profile = json!({
            "profileId": s.profile_id,
            "sourceServerId": s.source_server_id,
            "displayName": s.display_name,
            "createdAt": now,
            "lastConnectedAt": now,
            "lifecycleState": "active",
            "transport": "ssh",
            "target": target,
        });
        let server = json!({
            "sourceServerId": s.source_server_id,
            "displayName": s.display_name,
            "osUser": user,
            "hostname": host,
            "lastSeenVersion": version,
            "lastOnlineAt": now,
            "preferredProfileId": s.profile_id,
            "installState": "installed",
            "declaredWorkspaces": [],
        });
        let host_id = Self::host_id_for(&s.source_server_id);
        let host_target = {
            let mut t = json!({"kind": "ssh"});
            if let Some(obj) = target.as_object() {
                for k in [
                    "host",
                    "username",
                    "port",
                    "sshConfigAlias",
                    "privateKeyPath",
                ] {
                    if let Some(v) = obj.get(k) {
                        t[k] = v.clone();
                    }
                }
            }
            t
        };
        {
            let mut p = self.projects.lock().await;
            let membership = p
                .hosts
                .iter()
                .find(|h| h.get("id").and_then(|v| v.as_str()) == Some(host_id.as_str()))
                .and_then(|h| {
                    h.get("membershipId")
                        .and_then(|v| v.as_str())
                        .map(String::from)
                })
                .unwrap_or_else(|| stable_uuid(&format!("remote-project-host:{host_id}")));
            let position = p.hosts.len() as i64;
            p.hosts
                .retain(|h| h.get("id").and_then(|v| v.as_str()) != Some(host_id.as_str()));
            p.hosts.push(json!({
                "id": host_id,
                "membershipId": membership,
                "kind": "ssh",
                "target": host_target,
                "position": position,
            }));
        }
        let mut d = self.directory.lock().await;
        d.generation += 1;
        d.profiles
            .retain(|p| p.get("profileId").and_then(|v| v.as_str()) != Some(s.profile_id.as_str()));
        d.profiles.push(profile);
        d.servers.retain(|p| {
            p.get("sourceServerId").and_then(|v| v.as_str()) != Some(s.source_server_id.as_str())
        });
        d.servers.push(server);
        d.states
            .retain(|p| p.get("profileId").and_then(|v| v.as_str()) != Some(s.profile_id.as_str()));
        d.states.push(state.clone());
        d.history.retain(|h| {
            h.get("workspaceIdentity").and_then(|v| v.as_str())
                != Some(s.workspace_identity.as_str())
        });
        d.history.push(json!({
            "workspacePath": s.workspace_path,
            "workspaceIdentity": s.workspace_identity,
            "profileId": s.profile_id,
            "sourceServerId": s.source_server_id,
            "lastOpenedAt": now,
        }));
        let generation = d.generation;
        drop(d);
        self.mgmt_emit(
            "onDidChangeState",
            &json!({"generation": generation, "state": state}),
        )
        .await;
        self.mgmt_emit("onDidChangeDirectory", &json!({"generation": generation}))
            .await;
        self.emit_status(&state);
        self.persist().await;
        self.notify_change();
    }

    async fn mgmt_offline(&self, s: &RemoteSession) {
        let mut d = self.directory.lock().await;
        d.generation += 1;
        let mut state = json!({
            "profileId": s.profile_id,
            "sourceServerId": s.source_server_id,
            "state": "offline",
            "updatedAt": now_ms(),
        });
        if let Some(v) = &s.remote_version {
            state["currentVersion"] = J::String(v.clone());
        }
        d.states
            .retain(|p| p.get("profileId").and_then(|v| v.as_str()) != Some(s.profile_id.as_str()));
        d.states.push(state.clone());
        let generation = d.generation;
        drop(d);
        self.mgmt_emit(
            "onDidChangeState",
            &json!({"generation": generation, "state": state}),
        )
        .await;
        self.mgmt_emit("onDidChangeDirectory", &json!({"generation": generation}))
            .await;
        self.emit_status(&state);
        self.persist().await;
        self.notify_change();
    }

    fn log(&self, request_id: &str, level: &str, message: impl Into<String>) {
        let message = message.into();
        eprintln!("[remote] {message}");
        self.port.emit_host_event(
            "zshim-remote-log",
            &json!({"requestId": request_id, "level": level, "message": message}),
        );
    }

    async fn is_cancelled(&self, request_id: &str) -> bool {
        self.cancelled.lock().await.contains(request_id)
    }

    pub async fn cancel(&self, request_id: &str) {
        self.cancelled.lock().await.insert(request_id.to_string());
    }

    pub async fn session_for_attachment(&self, attachment_id: &str) -> Option<Arc<RemoteSession>> {
        self.attachments.lock().await.get(attachment_id).cloned()
    }

    pub async fn bind(
        &self,
        remote_session_id: &str,
        workspace_path: &str,
        requested_identity: &str,
    ) -> Result<J, String> {
        let old = self
            .sessions
            .lock()
            .await
            .get(remote_session_id)
            .cloned()
            .ok_or_else(|| format!("remote session not found: {remote_session_id}"))?;
        let path = if workspace_path.trim().is_empty() {
            old.workspace_path.clone()
        } else {
            workspace_path.trim().to_string()
        };
        let identity = format!("remote:server:{}:{}", old.source_server_id, path);
        let mut out = json!({
            "sourceServerId": old.source_server_id,
            "target": old.target,
            "workspacePath": path,
            "workspaceIdentity": identity,
        });
        if !requested_identity.trim().is_empty() && requested_identity != identity {
            out["previousWorkspaceIdentity"] = J::String(requested_identity.to_string());
        }
        if old.workspace_identity == identity && old.workspace_path == path {
            // The session was already offered to the renderer with exactly this identity (e.g. the
            // addEntry / saveProject scoped port), so the renderer's session registry already has a
            // matching entry. Nothing else to refresh.
            eprintln!(
                "[remote] bind {} unchanged ({})",
                remote_session_id, identity
            );
            return Ok(out);
        }
        // Re-key the session to the bound workspace. The renderer's `findSession(identity)` lookup
        // runs right after bind resolves, and the official host refreshes the renderer's scoped
        // session (same sessionId, new workspace identity) as part of bind. Replace the session
        // object so later host-side offers/ensures see the bound path, and carry the live tunnel
        // over to the replacement.
        let tunnel = old.tunnel.lock().await.take();
        let session = std::sync::Arc::new(RemoteSession {
            id: old.id.clone(),
            source_server_id: old.source_server_id.clone(),
            workspace_path: path.clone(),
            workspace_identity: identity.clone(),
            target: old.target.clone(),
            daemon: old.daemon.clone(),
            ssh: old.ssh.clone(),
            remote_home: old.remote_home.clone(),
            remote_pid: old.remote_pid,
            mode: old.mode.clone(),
            profile_id: old.profile_id.clone(),
            display_name: old.display_name.clone(),
            remote_version: old.remote_version.clone(),
            tunnel: Mutex::new(tunnel),
        });
        self.sessions
            .lock()
            .await
            .insert(remote_session_id.to_string(), session.clone());
        // A fresh scoped port attachment is handed back to the shim so the renderer can replace its
        // stored session entry with one that carries the bound identity.
        let attachment_id = format!("bind-{:x}", now_nanos());
        {
            let mut atts = self.attachments.lock().await;
            atts.retain(|_, s| s.id != remote_session_id);
            atts.insert(attachment_id.clone(), session.clone());
        }
        out["attachmentId"] = J::String(attachment_id.clone());
        eprintln!(
            "[remote] bind re-keyed {} -> {} (attachment {})",
            remote_session_id, identity, attachment_id
        );
        Ok(out)
    }

    /// Full teardown (tunnel + remote core). The renderer dispose path calls [`Self::detach`]
    /// instead so a later project flow can reuse the connection; this stays available for
    /// explicit teardown from tests or future UI.
    #[allow(dead_code)]
    pub async fn dispose(&self, remote_session_id: &str) {
        let session = self.sessions.lock().await.remove(remote_session_id);
        self.attachments
            .lock()
            .await
            .retain(|_, s| s.id != remote_session_id);
        if let Some(s) = session {
            self.mgmt_offline(&s).await;
            self.cleanup(&s).await;
            self.emit_closed(remote_session_id, "disposed");
            self.port.emit_host_event(
                "zshim-remote-closed",
                &json!({"remoteSessionId": remote_session_id, "reason": "disposed"}),
            );
        }
    }

    /// The renderer releases its temporary window session after the device-management handshake,
    /// but the SSH connection itself is the host's persistent source-server connection. Keep the
    /// tunnel/daemon alive and only drop the scoped attachment (a later project flow reuses it).
    pub async fn detach(&self, remote_session_id: &str) {
        self.attachments
            .lock()
            .await
            .retain(|_, s| s.id != remote_session_id);
        let keep = self.sessions.lock().await.contains_key(remote_session_id);
        eprintln!("[remote] detach session={remote_session_id} kept={keep}");
    }

    async fn cleanup(&self, s: &RemoteSession) {
        if let Some(mut child) = s.tunnel.lock().await.take() {
            let _ = child.start_kill();
        }
        if let Some(pid) = s.remote_pid {
            let _ = ssh_exec(
                &s.ssh,
                &format!("kill {} 2>/dev/null || true", pid),
                Duration::from_secs(5),
            )
            .await;
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn connect(
        self: &Arc<Self>,
        target: J,
        request_id: String,
        context: J,
        attachment_id: String,
    ) -> J {
        match self
            .do_connect(target, &request_id, context, &attachment_id)
            .await
        {
            Ok(v) => v,
            Err(e) => {
                self.log(&request_id, "error", e.clone());
                json!({"success": false, "error": e})
            }
        }
    }

    async fn do_connect(
        self: &Arc<Self>,
        target: J,
        request_id: &str,
        context: J,
        attachment_id: &str,
    ) -> Result<J, String> {
        let spec = SshSpec::from_target(&target)?;
        self.log(
            request_id,
            "info",
            format!("SSH connecting to {}", spec.destination),
        );
        if self.is_cancelled(request_id).await {
            return Err("cancelled".into());
        }

        // Reuse an existing source-server connection for this SSH target instead of probing and
        // opening another tunnel. A new window session shares the daemon; the same workspace
        // reuses the session object itself.
        let requested_ws = context
            .get("workspacePath")
            .and_then(|v| v.as_str())
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty());
        if let Some(base) = self
            .find_reusable_session(&spec, requested_ws.as_deref())
            .await
        {
            let path = requested_ws
                .clone()
                .unwrap_or_else(|| base.remote_home.clone());
            let session = if base.workspace_path == path && !path.is_empty() {
                base.clone()
            } else {
                self.shared_session(&base, &path).await
            };
            self.attachments
                .lock()
                .await
                .insert(attachment_id.to_string(), session.clone());
            self.mgmt_register(&session).await;
            self.log(
                request_id,
                "info",
                format!(
                    "reusing SSH connection {} ({}) for {}",
                    base.id, base.mode, session.workspace_identity
                ),
            );
            return Ok(json!({
                "success": true,
                "sessionId": session.id,
                "sourceServerId": session.source_server_id,
                "workspacePath": session.workspace_path,
                "workspaceIdentity": session.workspace_identity,
                "target": session.target,
                "reusedConnectionTarget": base.target,
                "reusedConnection": true,
            }));
        }

        let probe_script = r#"printf 'OS=%s\n' "$(uname -s)"
printf 'ARCH=%s\n' "$(uname -m)"
printf 'HOME=%s\n' "$HOME"
Z=$(command -v zcode 2>/dev/null || true); printf 'ZCODE=%s\n' "$Z"
case "$(uname -m)" in
  x86_64|amd64) TAG=x64 ;;
  aarch64|arm64) TAG=arm64 ;;
  *) TAG=unknown ;;
esac
R=$(ls -d "$HOME"/.zcode/server/releases/*-linux-$TAG-*/runtime/server-core.js 2>/dev/null | tail -n 1); printf 'RELEASE=%s\n' "$R""#;
        let probe_out = ssh_exec(&spec, probe_script, Duration::from_secs(30)).await?;
        let probe = parse_probe(&probe_out);
        self.log(
            request_id,
            "info",
            format!(
                "remote {} {} home={} zcode={:?} release={:?}",
                probe.os, probe.arch, probe.home, probe.zcode, probe.release_core
            ),
        );
        let supported_arch = matches!(probe.arch.as_str(), "x86_64" | "aarch64" | "arm64");
        if probe.os != "Linux" || !supported_arch {
            return Err(format!(
                "unsupported remote platform {}-{} (supported: Linux x86_64/aarch64)",
                probe.os, probe.arch
            ));
        }
        if probe.home.is_empty() {
            return Err("remote $HOME is empty".into());
        }

        let workspace_path = context
            .get("workspacePath")
            .and_then(|v| v.as_str())
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| probe.home.clone());
        eprintln!("[remote] requested workspace path: {workspace_path}");

        let hash = {
            let mut h: u64 = 0xcbf2_9ce4_8422_2325;
            for b in format!("{}:{}", spec.destination, spec.port.unwrap_or(22)).bytes() {
                h ^= b as u64;
                h = h.wrapping_mul(0x100_0000_01b3);
            }
            format!("{h:016x}")
        };

        let token: String;
        let (remote_port, mode, url_path, _headers, remote_pid) = if let Some(core) =
            probe.release_core.clone()
        {
            // Mode A: the remote already has the desktop Source Server release layout. Run the
            // core against a dedicated server root so we get /ws/host + capability like a local
            // desktop daemon. Reuse the running core if the pid file is still alive.
            let release_root = core
                .strip_suffix("/runtime/server-core.js")
                .unwrap_or(&core)
                .to_string();
            let runtime = format!("{release_root}/runtime");
            let node_bin = format!("{runtime}/node");
            let release_id = release_root
                .rsplit('/')
                .next()
                .unwrap_or("zcode-server")
                .to_string();
            let app_version = release_id
                .split("-linux-")
                .next()
                .unwrap_or("0.0.0")
                .to_string();
            let state = format!("{}/.zcode/gui-remote/{}", probe.home, hash);
            self.log(
                request_id,
                "info",
                format!("starting remote core in {state}"),
            );
            // server-core announces {type:"ready",host,port} over the Node IPC channel; a plain
            // nohup launch never receives it. This tiny supervisor keeps the IPC channel and
            // mirrors ready/fatal/exit into run/remote-ready.json / run/remote-exit.json.
            let launcher = r#"const { spawn } = require("node:child_process");
const fs = require("node:fs");
const path = require("node:path");
const [nodeBin, core, state, generation] = process.argv.slice(2);
const run = path.join(state, "run");
fs.mkdirSync(run, { recursive: true });
const readyFile = path.join(run, "remote-ready.json");
const exitFile = path.join(run, "remote-exit.json");
try { fs.unlinkSync(readyFile); } catch {}
try { fs.unlinkSync(exitFile); } catch {}
const write = (file, value) => { try { fs.writeFileSync(file, JSON.stringify(value)); } catch (e) { console.error("[launcher] write failed", e); } };
const child = spawn(nodeBin, [core, String(generation)], { stdio: ["ignore", "inherit", "inherit", "ipc"], env: process.env });
child.on("message", (message) => {
  if (!message || typeof message !== "object") return;
  if (message.type === "ready") write(readyFile, message);
  if (message.type === "fatal" || message.type === "exit") write(exitFile, message);
});
child.on("exit", (code, signal) => { write(exitFile, { type: "exit", code, signal }); process.exit(0); });
const stop = () => { try { child.kill("SIGTERM"); } catch {} };
process.on("SIGTERM", stop);
process.on("SIGINT", stop);
setInterval(() => {}, 1 << 30);
"#;
            let script = format!(
                r#"STATE={state}
RELEASE={release}
NODE={node}
RUNTIME={runtime}
RELEASE_ID={release_id}
APP_VERSION={app_version}
mkdir -p "$STATE/run"
if [ ! -f "$STATE/install.json" ]; then
  REAL=$(CDPATH= cd -- "$STATE" && pwd -P)
  "$NODE" -e 'const c=require("crypto"),fs=require("fs");const root=process.argv[1];fs.writeFileSync(root+"/install.json",JSON.stringify({{product:"zcode-server",schemaVersion:1,canonicalServerRoot:root,installationId:c.randomUUID(),installedAt:Date.now()}}))' "$REAL" || true
fi
cat > "$STATE/launcher.cjs" <<'ZCODE_LAUNCHER'
{launcher}ZCODE_LAUNCHER
if [ -f "$STATE/pid" ] && kill -0 "$(cat "$STATE/pid")" 2>/dev/null; then
  echo REUSED
else
  rm -f "$STATE/run/remote-ready.json" "$STATE/run/remote-exit.json"
  cd "$RELEASE/runtime"
  export HOME ZCODE_SERVER_ROOT="$STATE" ZCODE_DATA_BASE_DIR="$HOME"
  export ZCODE_BUILTIN_PROVIDER_CONFIG_FILE="$RUNTIME/provider/zcode-builtin.json"
  if [ -f "$HOME/.zcode/v2/provider_config.json" ]; then
    export ZCODE_PERSONAL_PROVIDER_CONFIG_FILE="$HOME/.zcode/v2/provider_config.json"
  fi
  export ZCODE_APP_VERSION="$APP_VERSION" ZCODE_SERVER_RELEASE_ID="$RELEASE_ID"
  export ZCODE_SERVER_RUNTIME_ROOT="$RUNTIME"
  export ZCODE_AGENT_SERVER_COMMAND="$NODE"
  export ZCODE_AGENT_SERVER_ARGS_JSON="[\"$RUNTIME/zcode.cjs\",\"app-server\",\"--stdio\"]"
  export ZCODE_RUNTIME_ENV=production ZCODE_SERVER_CREDENTIAL_FORMAT=2
  nohup "$NODE" "$STATE/launcher.cjs" "$NODE" "$RUNTIME/server-core.js" "$STATE" 0 >"$STATE/server.log" 2>&1 &
  echo $! > "$STATE/pid"
  echo STARTED
fi"#,
                state = shq(&state),
                release = shq(&release_root),
                node = shq(&node_bin),
                runtime = shq(&runtime),
                release_id = shq(&release_id),
                app_version = shq(&app_version),
                launcher = launcher,
            );
            let start_out = ssh_exec(&spec, &script, Duration::from_secs(30)).await?;
            self.log(
                request_id,
                "info",
                format!("remote core: {}", start_out.trim()),
            );

            let mut port = 0u16;
            let mut ingress = String::new();
            let mut last_exit = String::new();
            for _ in 0..60 {
                if self.is_cancelled(request_id).await {
                    return Err("cancelled".into());
                }
                tokio::time::sleep(Duration::from_millis(500)).await;
                let wait = format!(
                    r#"printf 'READY='; cat {state}/run/remote-ready.json 2>/dev/null || true
printf '\nEXIT='; cat {state}/run/remote-exit.json 2>/dev/null || true
printf '\nTOKEN='; cat {state}/run/ingress-token 2>/dev/null || true
printf '\n'"#,
                    state = shq(&state),
                );
                let out = ssh_exec(&spec, &wait, Duration::from_secs(15)).await?;
                let mut ready = String::new();
                for line in out.lines() {
                    if let Some(v) = line.strip_prefix("READY=") {
                        ready = v.trim().to_string();
                    } else if let Some(v) = line.strip_prefix("EXIT=") {
                        last_exit = v.trim().to_string();
                    } else if let Some(v) = line.strip_prefix("TOKEN=") {
                        ingress = v.trim().to_string();
                    }
                }
                if !ready.is_empty() {
                    if let Ok(v) = serde_json::from_str::<J>(&ready) {
                        port = v.get("port").and_then(|p| p.as_u64()).unwrap_or(0) as u16;
                    }
                }
                if port > 0 && !ingress.is_empty() {
                    break;
                }
                if !last_exit.is_empty() {
                    let tail = ssh_exec(
                        &spec,
                        &format!(
                            "tail -n 30 {} 2>/dev/null || true",
                            shq(&format!("{state}/server.log"))
                        ),
                        Duration::from_secs(10),
                    )
                    .await
                    .unwrap_or_default();
                    return Err(format!(
                        "remote core failed: {} {}",
                        trunc(&last_exit, 300),
                        trunc(tail.trim(), 500)
                    ));
                }
            }
            if port == 0 || ingress.is_empty() {
                let tail = ssh_exec(
                    &spec,
                    &format!(
                        "tail -n 30 {} 2>/dev/null || true",
                        shq(&format!("{state}/server.log"))
                    ),
                    Duration::from_secs(10),
                )
                .await
                .unwrap_or_default();
                return Err(format!(
                    "remote core did not become ready (no port/ingress token); log: {}",
                    trunc(tail.trim(), 500)
                ));
            }
            token = ingress;
            let pid = ssh_exec(
                &spec,
                &format!("cat {}/pid 2>/dev/null || true", shq(&state)),
                Duration::from_secs(10),
            )
            .await
            .ok()
            .and_then(|s| s.trim().parse::<u32>().ok());
            (
                port,
                "host".to_string(),
                "/ws/host".to_string(),
                Vec::<(String, String)>::new(),
                pid,
            )
        } else if let Some(zcode) = probe.zcode.clone() {
            // Mode B: `zcode --web` starts the HTTP/WS server. `/ws` is terminal-client; it still
            // exposes the full service collection.
            let state = format!("{}/.zcode/gui-remote/{}-web", probe.home, hash);
            token = format!("{}{}", now_nanos(), std::process::id());
            self.log(
                request_id,
                "info",
                format!("starting remote web server in {state}"),
            );
            let script = format!(
                r#"STATE={state}
mkdir -p "$STATE"
if [ -f "$STATE/pid" ] && kill -0 "$(cat "$STATE/pid")" 2>/dev/null; then
  echo REUSED
else
  cd {workspace}
  HOME="$HOME" nohup {zcode} --web --host 127.0.0.1 --no-open --token {token} --workspace {workspace} >"$STATE/server.log" 2>&1 &
  echo $! > "$STATE/pid"
  echo STARTED
fi"#,
                state = shq(&state),
                workspace = shq(&workspace_path),
                zcode = shq(&zcode),
                token = shq(&token),
            );
            let start_out = ssh_exec(&spec, &script, Duration::from_secs(30)).await?;
            self.log(
                request_id,
                "info",
                format!("remote web: {}", start_out.trim()),
            );
            let mut port = 0u16;
            for _ in 0..60 {
                if self.is_cancelled(request_id).await {
                    return Err("cancelled".into());
                }
                tokio::time::sleep(Duration::from_millis(500)).await;
                let out = ssh_exec(
                    &spec,
                    &format!(
                        "grep -oE 'http://127\\.0\\.0\\.1:[0-9]+' {} 2>/dev/null | tail -n 1",
                        shq(&format!("{state}/server.log"))
                    ),
                    Duration::from_secs(10),
                )
                .await?;
                if let Some(p) = out
                    .trim()
                    .rsplit(':')
                    .next()
                    .and_then(|s| s.parse::<u16>().ok())
                {
                    port = p;
                    break;
                }
            }
            if port == 0 {
                let tail = ssh_exec(
                    &spec,
                    &format!(
                        "tail -n 30 {} 2>/dev/null || true",
                        shq(&format!("{state}/server.log"))
                    ),
                    Duration::from_secs(10),
                )
                .await
                .unwrap_or_default();
                return Err(format!(
                    "remote web server did not start: {}",
                    trunc(tail.trim(), 500)
                ));
            }
            let pid = ssh_exec(
                &spec,
                &format!("cat {}/pid 2>/dev/null || true", shq(&state)),
                Duration::from_secs(10),
            )
            .await
            .ok()
            .and_then(|s| s.trim().parse::<u32>().ok());
            (port, "web".to_string(), "/ws".to_string(), vec![], pid)
        } else {
            return Err(
                "remote has no ZCode server: install ZCode CLI (zcode) or the desktop server release"
                    .into(),
            );
        };

        if self.is_cancelled(request_id).await {
            return Err("cancelled".into());
        }

        // Local tunnel: ssh -N -L 127.0.0.1:<local>:127.0.0.1:<remote>.
        let local_port = free_local_port()?;
        let mut tunnel = spec.ssh();
        tunnel
            .arg("-N")
            .arg("-L")
            .arg(format!("127.0.0.1:{local_port}:127.0.0.1:{remote_port}"))
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null());
        let mut tunnel_child = tunnel
            .spawn()
            .map_err(|e| format!("ssh tunnel spawn: {e}"))?;
        self.log(
            request_id,
            "info",
            format!("tunnel 127.0.0.1:{local_port} -> remote {remote_port}"),
        );
        let mut tunnel_ok = false;
        for _ in 0..50 {
            if tokio::net::TcpStream::connect(("127.0.0.1", local_port))
                .await
                .is_ok()
            {
                tunnel_ok = true;
                break;
            }
            tokio::time::sleep(Duration::from_millis(200)).await;
        }
        if !tunnel_ok {
            let _ = tunnel_child.start_kill();
            return Err("ssh tunnel did not come up".into());
        }

        // Fetch server identity + capability through the tunnel.
        let info = http_json(local_port, "/api/server-info", &token)
            .await
            .unwrap_or_else(|_| json!({}));
        let source_server_id = info
            .get("serverId")
            .and_then(|v| v.as_str())
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| spec.destination.clone());
        let remote_version = info
            .get("version")
            .and_then(|v| v.as_str())
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty());
        self.log(
            request_id,
            "info",
            format!("source server: {source_server_id}"),
        );

        let mut headers = vec![];
        if mode == "host" {
            let (status, body) = http_request(
                local_port,
                "POST",
                "/api/rpc-host-capability",
                &[("authorization".to_string(), format!("Bearer {token}"))],
            )
            .await?;
            if status != 200 {
                let _ = tunnel_child.start_kill();
                return Err(format!("capability HTTP {status}: {}", trunc(&body, 200)));
            }
            let cap: J =
                serde_json::from_str(body.trim()).map_err(|e| format!("capability json: {e}"))?;
            let cap = cap
                .get("capability")
                .and_then(|v| v.as_str())
                .ok_or_else(|| "capability missing".to_string())?;
            headers.push(("authorization".to_string(), format!("Bearer {token}")));
            headers.push(("x-zcode-rpc-host-capability".to_string(), cap.to_string()));
        } else {
            headers.push(("authorization".to_string(), format!("Bearer {token}")));
        }

        let client_id = format!("remote-shim-{:x}", now_nanos());
        let url = format!("ws://127.0.0.1:{local_port}{url_path}");
        self.log(request_id, "info", format!("connecting {url_path}"));
        let daemon = daemon::connect(&url, &headers, client_id.clone())
            .await
            .map_err(|e| format!("daemon connect: {e}"))?;
        let daemon = Arc::new(daemon);
        if let Err(e) = daemon.bootstrap_hello().await {
            let _ = tunnel_child.start_kill();
            return Err(format!("remote hello: {e}"));
        }

        let seq = {
            let mut s = self.seq.lock().await;
            let v = *s;
            *s += 1;
            v
        };
        let remote_session_id = format!("remote-{}-{}", now_nanos(), seq);
        let workspace_identity = format!("remote:server:{}:{}", source_server_id, workspace_path);
        let sanitized_target = sanitize_target(&target);
        let profile_id = stable_uuid(&format!(
            "ssh:{}:{}:{}:{}",
            spec.destination,
            spec.port.unwrap_or(22),
            target
                .get("username")
                .and_then(|v| v.as_str())
                .unwrap_or(""),
            target.get("host").and_then(|v| v.as_str()).unwrap_or(""),
        ));
        let display_name = sanitized_target
            .get("sshConfigAlias")
            .and_then(|v| v.as_str())
            .filter(|s| !s.trim().is_empty())
            .map(|s| s.to_string())
            .unwrap_or_else(|| spec.destination.clone());
        let session = Arc::new(RemoteSession {
            id: remote_session_id.clone(),
            source_server_id: source_server_id.clone(),
            workspace_path: workspace_path.clone(),
            workspace_identity: workspace_identity.clone(),
            target: sanitized_target.clone(),
            daemon: daemon.clone(),
            ssh: spec.clone(),
            remote_home: probe.home.clone(),
            remote_pid,
            mode: mode.clone(),
            profile_id,
            display_name,
            remote_version,
            tunnel: Mutex::new(Some(tunnel_child)),
        });
        self.sessions
            .lock()
            .await
            .insert(remote_session_id.clone(), session.clone());
        self.attachments
            .lock()
            .await
            .insert(attachment_id.to_string(), session.clone());
        self.mgmt_register(&session).await;
        self.log(
            request_id,
            "info",
            format!("remote workspace ready ({mode}) {remote_session_id}"),
        );
        Ok(json!({
            "success": true,
            "sessionId": remote_session_id,
            "sourceServerId": source_server_id,
            "workspacePath": workspace_path,
            "workspaceIdentity": workspace_identity,
            "target": sanitized_target,
        }))
    }
}

fn sanitize_target(target: &J) -> J {
    let mut t = target.clone();
    if let Some(obj) = t.as_object_mut() {
        for k in ["password", "privateKeyPassphrase"] {
            obj.remove(k);
        }
    }
    t
}

pub fn ssh_config_aliases() -> Vec<String> {
    let path = crate::pathutil::home_dir().join(".ssh").join("config");
    let Ok(text) = std::fs::read_to_string(path) else {
        return vec![];
    };
    let mut out = Vec::new();
    for line in text.lines() {
        let line = line.trim();
        if line.starts_with('#') {
            continue;
        }
        let mut parts = line.split_whitespace();
        if parts
            .next()
            .map(|k| k.eq_ignore_ascii_case("host"))
            .unwrap_or(false)
        {
            for alias in parts {
                if alias != "*" && !alias.contains('?') && !alias.contains('!') {
                    out.push(alias.to_string());
                }
            }
        }
    }
    out.sort();
    out.dedup();
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::event::NullSink;
    use std::sync::Arc;

    fn temp_state(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "zcode-remote-{name}-{}-{}",
            std::process::id(),
            now_nanos()
        ));
        dir.join("remote-state.json")
    }

    fn manager(state: PathBuf) -> Arc<RemoteManager> {
        RemoteManager::new(
            Arc::new(NullSink),
            Arc::new(HeadlessPort),
            Some(state),
        )
    }

    #[test]
    fn ssh_target_rejects_option_injection_and_whitespace() {
        let bad = json!({"host": "-oProxyCommand=touch /tmp/pwn"});
        assert!(SshSpec::from_target(&bad).is_err());
        let spaced = json!({"host": "example.com extra"});
        assert!(SshSpec::from_target(&spaced).is_err());
        let user_inject = json!({"host": "example.com", "username": "-oX=y"});
        assert!(SshSpec::from_target(&user_inject).is_err());
        let alias_inject = json!({"sshConfigAlias": "prod;rm -rf ~"});
        assert!(SshSpec::from_target(&alias_inject).is_err());
        let key_inject = json!({"host": "example.com", "privateKeyPath": "-oProxyCommand=id"});
        assert!(SshSpec::from_target(&key_inject).is_err());
    }

    #[test]
    fn ssh_target_rejects_password_and_bad_ports() {
        assert!(SshSpec::from_target(&json!({"host": "h", "password": "secret"})).is_err());
        assert!(SshSpec::from_target(&json!({"host": "h", "port": 0})).is_err());
        assert!(SshSpec::from_target(&json!({"host": "h", "port": 70000})).is_err());
        let ok = SshSpec::from_target(&json!({
            "host": "example.com",
            "username": "deploy",
            "port": 2222,
            "privateKeyPath": "C:/Users/me/.ssh/id_ed25519",
        }))
        .unwrap();
        assert_eq!(ok.destination, "deploy@example.com");
        assert_eq!(ok.port, Some(2222));
        assert_eq!(ok.key.as_deref(), Some("C:/Users/me/.ssh/id_ed25519"));
    }

    #[tokio::test]
    async fn save_list_and_remove_host_persist_to_disk() {
        let state = temp_state("hosts");
        let mgr = manager(state.clone());

        let saved = mgr
            .save_host(&json!({
                "id": "host-a",
                "displayName": "Dev box",
                "target": {"host": "dev.example.com", "username": "deploy", "port": 22},
            }))
            .await
            .unwrap();
        assert_eq!(saved["id"], "host-a");
        assert_eq!(saved["displayName"], "Dev box");

        let listed = mgr.list_hosts().await;
        assert_eq!(listed["hosts"].as_array().unwrap().len(), 1);
        assert_eq!(listed["hosts"][0]["connectionStatus"], "offline");
        assert_eq!(listed["autoReconnect"], true);

        // Persisted payload is a real file and survives a reload.
        let text = std::fs::read_to_string(&state).unwrap();
        assert!(text.contains("host-a"));
        let reloaded = manager(state.clone());
        assert_eq!(reloaded.list_hosts().await["hosts"].as_array().unwrap().len(), 1);

        let removed = mgr.remove_host("host-a").await.unwrap();
        assert_eq!(removed["removed"], "host-a");
        assert!(mgr.list_hosts().await["hosts"].as_array().unwrap().is_empty());
        assert!(!std::fs::read_to_string(&state).unwrap().contains("host-a"));
        std::fs::remove_dir_all(state.parent().unwrap()).ok();
    }

    #[tokio::test]
    async fn save_host_rejects_injectable_target_before_persisting() {
        let state = temp_state("reject");
        let mgr = manager(state.clone());
        let err = mgr
            .save_host(&json!({
                "id": "evil",
                "target": {"host": "-oProxyCommand=touch /tmp/pwn"},
            }))
            .await
            .unwrap_err();
        assert!(err.contains("must not start with '-'"), "{err}");
        assert!(mgr.list_hosts().await["hosts"].as_array().unwrap().is_empty());
        std::fs::remove_dir_all(state.parent().unwrap()).ok();
    }

    #[tokio::test]
    async fn add_and_remove_remote_project_requires_known_host() {
        let state = temp_state("projects");
        let mgr = manager(state.clone());
        mgr.save_host(&json!({
            "id": "host-p",
            "target": {"host": "dev.example.com", "username": "deploy"},
        }))
        .await
        .unwrap();

        let missing = mgr
            .add_project(&json!({"hostId": "nope", "project": {"projectId": "x"}}))
            .await
            .unwrap_err();
        assert!(missing.contains("unknown host"), "{missing}");

        let entry = mgr
            .add_project(&json!({
                "hostId": "host-p",
                "project": {"projectId": "proj-1", "name": "Remote", "roots": [{"rootPath": "/srv/app"}]},
            }))
            .await
            .unwrap();
        let entry_id = entry["id"].as_str().unwrap().to_string();
        assert_eq!(mgr.read_directory().await["entries"].as_array().unwrap().len(), 1);

        mgr.remove_project(&entry_id).await.unwrap();
        assert!(mgr.read_directory().await["entries"].as_array().unwrap().is_empty());
        std::fs::remove_dir_all(state.parent().unwrap()).ok();
    }

    #[tokio::test]
    async fn auto_reconnect_preference_round_trips() {
        let state = temp_state("prefs");
        let mgr = manager(state.clone());
        assert!(mgr.auto_reconnect_enabled().await);
        mgr.set_auto_reconnect(false).await;
        assert!(!mgr.auto_reconnect_enabled().await);
        let reloaded = manager(state.clone());
        assert!(!reloaded.auto_reconnect_enabled().await);
        assert_eq!(reloaded.status().await["autoReconnect"], false);
        std::fs::remove_dir_all(state.parent().unwrap()).ok();
    }

    #[tokio::test]
    async fn disconnect_unknown_host_is_a_noop_offline() {
        let state = temp_state("disconnect");
        let mgr = manager(state.clone());
        let out = mgr.disconnect_host("remote:server:none").await.unwrap();
        assert_eq!(out["connectionStatus"], "offline");
        assert_eq!(out["alreadyDisconnected"], true);
        std::fs::remove_dir_all(state.parent().unwrap()).ok();
    }
}
