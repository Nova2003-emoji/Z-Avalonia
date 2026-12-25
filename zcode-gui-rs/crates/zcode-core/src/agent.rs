//! Official ZCode agent client — newline-delimited JSON over stdin/stdout.
//!
//! This is the local backend for the "host stdio" mode (no server daemon): the official
//! desktop window host launches `zcode.cjs app-server --stdio --surface desktop` and talks
//! JSON-RPC to it. Phase 0 validated the protocol (docs/host-protocol-notes.md):
//!   - `startup/storageState` notifications gate every request (phase `ready`);
//!   - requests are `{id,method,params}` / responses `{id,result|error}`;
//!   - notifications are `{method,params}`;
//!   - the agent also sends server→client requests (runtime preferences, official MCP auth,
//!     reply language) that the host must answer or the agent times out.
//!
//! The renderer-facing v4 API is mapped onto the agent in `channelserver.rs`.
use serde_json::{json, Value as J};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Weak};
use std::time::Duration;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::sync::{broadcast, mpsc, oneshot, watch, Mutex};

#[derive(Debug, Clone)]
pub struct AgentError {
    pub message: String,
    /// RPC error code from the agent. Kept for diagnostics; `Display` shows only `message`
    /// so renderer-facing errors stay unchanged.
    #[allow(dead_code)]
    pub code: Option<String>,
}

impl std::fmt::Display for AgentError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}", self.message)
    }
}

impl std::error::Error for AgentError {}

type Pending = Mutex<HashMap<u64, oneshot::Sender<Result<J, AgentError>>>>;

#[cfg(target_os = "windows")]
type AgentJob = crate::winjob::JobHandle;
#[cfg(not(target_os = "windows"))]
struct AgentJob;

/// Keep at most this many bytes of agent stderr for diagnostics.
const STDERR_TAIL_LIMIT: usize = 16_000;
/// When the tail grows past [`STDERR_TAIL_LIMIT`], keep this many of the most recent bytes.
const STDERR_TAIL_KEEP: usize = 12_000;

/// Trim `tail` to roughly [`STDERR_TAIL_KEEP`] bytes without splitting a UTF-8 character.
///
/// The cut point is moved forward to the next char boundary, so the result is always valid
/// UTF-8 and at most [`STDERR_TAIL_KEEP`] bytes long. `split_off` at an arbitrary byte offset
/// used to panic on non-ASCII stderr larger than [`STDERR_TAIL_LIMIT`].
fn truncate_stderr_tail(tail: &mut String) {
    if tail.len() <= STDERR_TAIL_LIMIT {
        return;
    }
    let mut cut = tail.len() - STDERR_TAIL_KEEP;
    while !tail.is_char_boundary(cut) {
        cut += 1;
    }
    tail.drain(..cut);
}

/// Force-kill the agent and, on Unix, everything left in its process group.
///
/// The group must be signalled *before* the direct child is reaped: the child's pid doubles
/// as the group id (we spawn with `process_group(0)`), and once `wait()` reaps it that pid
/// may be reused by an unrelated process, making `kill(-pgid)` dangerous.
fn kill_agent_tree(child: &mut tokio::process::Child, process_group: Option<u32>) {
    #[cfg(unix)]
    if let Some(pgid) = process_group {
        // SAFETY: plain syscall; a stale/empty group just yields ESRCH, which we ignore.
        unsafe {
            libc::kill(-(pgid as libc::pid_t), libc::SIGKILL);
        }
    }
    #[cfg(not(unix))]
    let _ = process_group;
    let _ = child.start_kill();
}

/// Whether the child has exited but has *not* been reaped yet, so its pid — and therefore the
/// process-group id it leads — is still reserved by the kernel.
///
/// `try_wait()` would reap the child, and once that happens `kill(-pgid)` may hit an unrelated
/// process that reused the pid. `waitid(.., WNOWAIT)` peeks at the exit without consuming it,
/// which gives the caller one last safe chance to signal the group this child leads.
#[cfg(unix)]
fn child_exited_unreaped(child: &tokio::process::Child) -> bool {
    let Some(pid) = child.id() else { return false };
    let mut info: libc::siginfo_t = unsafe { std::mem::zeroed() };
    // SAFETY: `info` is a valid, properly aligned `siginfo_t`; WNOHANG|WNOWAIT neither blocks
    // nor reaps the child.
    let rc = unsafe {
        libc::waitid(
            libc::P_PID,
            pid as libc::id_t,
            &mut info,
            libc::WEXITED | libc::WNOHANG | libc::WNOWAIT,
        )
    };
    // With WNOHANG, rc == 0 also covers "still running"; the kernel reports that case by
    // leaving `si_pid` zero.
    rc == 0 && siginfo_child_pid(&info) == pid as libc::pid_t
}

/// Read `si_pid` from a `siginfo_t` filled in by `waitid(P_PID, ..)`.
///
/// glibc/musl expose it as an accessor method; Apple's binding is a plain field.
#[cfg(all(unix, target_vendor = "apple"))]
fn siginfo_child_pid(info: &libc::siginfo_t) -> libc::pid_t {
    info.si_pid
}

#[cfg(all(unix, not(target_vendor = "apple")))]
fn siginfo_child_pid(info: &libc::siginfo_t) -> libc::pid_t {
    // SAFETY: the caller passes a `siginfo_t` that `waitid` has just filled in.
    unsafe { info.si_pid() }
}

/// Reap the agent if it has exited, after signalling its process group.
///
/// On Unix the group is signalled *before* the child is reaped: the child's pid doubles as the
/// group id (`process_group(0)`), and once it is reaped that pid may be reused by an unrelated
/// process, making `kill(-pgid)` dangerous (see [`kill_agent_tree`]). `waitid(WNOWAIT)` lets us
/// observe the exit without consuming it, so MCP servers/tools the agent left behind in the
/// group are killed while `-pgid` is still guaranteed to name that group.
fn try_wait_after_group_cleanup(
    child: &mut tokio::process::Child,
    process_group: Option<u32>,
) -> std::io::Result<Option<std::process::ExitStatus>> {
    #[cfg(unix)]
    {
        // `waitid(WNOWAIT)` is the only probe that may conclude "exited": it leaves the child
        // unreaped, so `kill(-pgid)` still names our group. If it reports the child as running,
        // do NOT fall through to `try_wait()`: the child may exit between the two syscalls,
        // `try_wait` would reap it, and the group signal below would be skipped — leaving the
        // MCP servers/tools it spawned alive. Return `None` instead and let the caller poll.
        if child.id().is_some() {
            if !child_exited_unreaped(child) {
                return Ok(None);
            }
            if let Some(pgid) = process_group {
                // SAFETY: the child is not reaped yet (`child_exited_unreaped`), so `pgid` still
                // names our group; a stale/empty group just yields ESRCH, which we ignore.
                unsafe {
                    libc::kill(-(pgid as libc::pid_t), libc::SIGKILL);
                }
            }
        }
        // `child.id()` is `None` once the child has been reaped; `try_wait` then reports the
        // cached status. After the branch above it consumes the zombie we just observed.
    }
    #[cfg(not(unix))]
    let _ = process_group;
    child.try_wait()
}

struct Inner {
    tx: mpsc::UnboundedSender<J>,
    /// Signals the stdin writer to stop and drop the pipe (agent's normal exit boundary).
    close: watch::Sender<bool>,
    next_id: AtomicU64,
    pending: Pending,
    notifications: broadcast::Sender<J>,
    /// Server→client JSON-RPC requests (permission, user input, runtime preferences, …).
    /// Kept separate from notifications so hostd can surface interactions without teaching the
    /// legacy renderer path a new frame type.
    requests: broadcast::Sender<J>,
    pid: u32,
    child: Mutex<Option<tokio::process::Child>>,
    /// Unix process group id of the agent (equal to its pid; `None` on Windows, where the
    /// kill-on-close job object covers the tree).
    process_group: Option<u32>,
    stderr_tail: Mutex<String>,
    /// Windows kill-on-close job for the agent process tree.
    _job: Option<AgentJob>,
    pub client_id: String,
    pub connection_id: String,
    pub workspace_path: PathBuf,
    model_settings: Mutex<J>,
    capabilities: Mutex<J>,
}

impl Drop for Inner {
    fn drop(&mut self) {
        // Best-effort: kill the agent and its process group without waiting. `try_lock`
        // keeps this non-blocking even if a task currently owns the child guard.
        if let Ok(mut guard) = self.child.try_lock() {
            if let Some(child) = guard.as_mut() {
                kill_agent_tree(child, self.process_group);
            }
        }
    }
}

#[derive(Clone)]
pub struct AgentHandle {
    inner: Arc<Inner>,
}

/// Every agent spawned by this process that may still be running, including one whose
/// `spawn()` has not returned yet.
///
/// `main` only stores a finished handle in the Router, and `spawn()` may take minutes before it
/// returns (storage readiness up to 120s, then runtime/session probes). A Ctrl-C/SIGTERM in that
/// window would otherwise find nothing to stop, while the agent sits in its own process group
/// (`process_group(0)`) and never receives the terminal's signal. Entries are `Weak` so a
/// failed or abandoned spawn does not keep its `Inner` (and `Child`) alive on its own.
static SPAWNED_AGENTS: std::sync::Mutex<Vec<Weak<Inner>>> = std::sync::Mutex::new(Vec::new());

/// Set once an app-exit path has started reclaiming agents; never cleared outside tests.
///
/// `spawn()` and `shutdown_all_agents` can run on different runtime threads. The pre-spawn
/// check and the post-registration re-check are not mutually exclusive with the exit path on
/// their own, so [`SPAWN_GATE`] serialises the whole check → `cmd.spawn()` → registration
/// span against the flag store and registry snapshot. `process::exit` runs no destructors, so
/// a child that fell between the two checks would become an orphan (it sits in its own process
/// group via `process_group(0)` and no longer gets the terminal's signal).
static SHUTTING_DOWN: AtomicBool = AtomicBool::new(false);

/// Serialises a spawn's check → `cmd.spawn()` → registration against
/// `shutdown_all_agents` publishing [`SHUTTING_DOWN`] and snapshotting the registry.
///
/// Without it a spawn thread can pass the pre-spawn check, get descheduled before
/// `cmd.spawn()`, and let the exit path set the flag, snapshot an empty registry and
/// `process::exit` before the new child is ever registered (the post-registration re-check
/// never runs because the process is already gone). Holding this from the check through
/// registration makes the two outcomes exhaustive: either the exit path snapshots the
/// registry after the entry is published, or the check observes the flag.
///
/// A tokio mutex (rather than `std::sync::Mutex`) keeps a waiting exit path from blocking a
/// runtime worker. The guard is only held across synchronous code in both paths;
/// `shutdown_all_agents` releases it before awaiting any `shutdown`, so the two sides cannot
/// deadlock on each other.
static SPAWN_GATE: Mutex<()> = Mutex::const_new(());

async fn lock_spawn_gate() -> tokio::sync::MutexGuard<'static, ()> {
    SPAWN_GATE.lock().await
}

/// Whether an app-exit path has begun reclaiming agents.
///
/// The agent-start retry loop in `main` checks this to stop retrying: spawning after the exit
/// snapshot can only race the reclaim, never produce a usable agent.
pub fn is_shutting_down() -> bool {
    SHUTTING_DOWN.load(Ordering::SeqCst)
}

/// Decide whether a new agent may be launched.
///
/// Split out of `spawn()` so the exit-race policy is testable without starting an agent.
fn ensure_spawn_allowed(shutting_down: &AtomicBool) -> Result<(), String> {
    if shutting_down.load(Ordering::SeqCst) {
        Err("agent spawn refused: process is shutting down".to_string())
    } else {
        Ok(())
    }
}

fn register_spawned_agent(inner: &Arc<Inner>) {
    let mut guard = match SPAWNED_AGENTS.lock() {
        Ok(guard) => guard,
        Err(poisoned) => poisoned.into_inner(),
    };
    guard.retain(|weak| weak.strong_count() > 0);
    guard.push(Arc::downgrade(inner));
}

/// Stop every spawned agent that is still alive, including one that is still inside `spawn()`.
///
/// Called from the app-exit paths (normal `RunEvent::Exit`, the signal handler's 10s fallback,
/// and the second-signal escalation). Marks the process as shutting down first; `shutdown` is
/// idempotent, and the registry is only snapshotted (never drained), so repeated calls — e.g.
/// the fallback after the Exit handler already ran — still see the same agents.
pub async fn shutdown_all_agents(grace: Duration) {
    // Hold the spawn gate across "publish the exit state + snapshot": a `spawn()` that is
    // between its pre-spawn check and registration is not in the registry yet, so the snapshot
    // must not run until it either registered or observed the flag and aborted. The gate is
    // released before any `shutdown().await`, so a shutting-down agent cannot deadlock spawn.
    let handles: Vec<AgentHandle> = {
        let _spawn_gate = lock_spawn_gate().await;
        // Publish the exit state before reading the registry: a concurrent `spawn()` that
        // registers after this snapshot will see the flag and abort itself.
        SHUTTING_DOWN.store(true, Ordering::SeqCst);
        let mut guard = match SPAWNED_AGENTS.lock() {
            Ok(guard) => guard,
            Err(poisoned) => poisoned.into_inner(),
        };
        // Snapshot instead of `take`: the Exit handler may still be working through the list
        // when the 10s fallback calls in, and a drained registry would make the fallback exit
        // the process with agents still running.
        guard.retain(|weak| weak.strong_count() > 0);
        guard
            .iter()
            .filter_map(|weak| weak.upgrade())
            .map(|inner| AgentHandle { inner })
            .collect()
    };
    for handle in handles {
        handle.shutdown(grace).await;
    }
}

#[derive(Debug, Clone)]
pub struct AgentConfig {
    /// Node-compatible executable. `None` means run `entry` directly.
    pub node: Option<PathBuf>,
    pub entry: PathBuf,
    pub args: Vec<String>,
    pub cwd: PathBuf,
    pub home: Option<PathBuf>,
    pub workspace_path: PathBuf,
    pub env: Vec<(String, String)>,
    /// Windows Electron binary acting as Node (`ELECTRON_RUN_AS_NODE=1`).
    pub electron_as_node: bool,
}

/// The host's provider service always reads `<home>/.zcode/v2/provider_config.json`. Pin the
/// agent to the same file instead of inheriting `ZCODE_PERSONAL_PROVIDER_CONFIG_FILE` from the
/// launching shell, which may belong to another profile and produce `modelUnavailable`.
fn personal_provider_config_env(home: &Path) -> (String, String) {
    (
        "ZCODE_PERSONAL_PROVIDER_CONFIG_FILE".to_string(),
        home.join(".zcode/v2/provider_config.json")
            .to_string_lossy()
            .to_string(),
    )
}

impl AgentConfig {
    /// Resolve the agent from env overrides first, then an agent bundled next to this
    /// executable (SEA build of the official open-source CLI), then the official install
    /// (`resources/glm/zcode-agent.exe`, else `resources/glm/zcode.cjs`) or, on Linux, the
    /// installed release layout `~/.zcode/server/releases/<ver>/runtime/{zcode.cjs,node}`.
    pub fn discover(home: &Path, workspace_path: PathBuf) -> Result<Self, String> {
        let entry_env = std::env::var("ZCODE_AGENT_ENTRY")
            .ok()
            .filter(|v| !v.is_empty());
        let node_env = std::env::var("ZCODE_AGENT_NODE")
            .ok()
            .filter(|v| !v.is_empty());
        // An explicit ZCODE_AGENT_NODE always wins; only automatic resolution consults the
        // official install layout (W2).
        let node_explicit = node_env.is_some();
        let mut node = node_env.map(PathBuf::from);
        let mut electron_as_node = truthy_env("ZCODE_AGENT_ELECTRON");
        let mut args = vec![
            "app-server".to_string(),
            "--stdio".to_string(),
            "--surface".to_string(),
            "desktop".to_string(),
        ];
        #[cfg_attr(not(target_os = "windows"), allow(unused_mut))]
        let mut extra_env: Vec<(String, String)> = vec![personal_provider_config_env(home)];
        #[cfg(target_os = "windows")]
        let mut builtin = std::env::var("ZCODE_BUILTIN_PROVIDER_CONFIG_FILE")
            .ok()
            .filter(|v| !v.is_empty())
            .map(PathBuf::from);

        let mut bundled = false;
        let entry = if let Some(e) = entry_env {
            PathBuf::from(e)
        } else if let Some(agent) = bundled_agent() {
            bundled = true;
            eprintln!("[zcode-agent] bundled agent: {}", agent.display());
            agent
        } else {
            #[cfg(target_os = "windows")]
            {
                match crate::wininstall::discover_windows_install(home) {
                    Some(install) => {
                        eprintln!("[zcode-agent] windows install: {}", install.describe());
                        builtin = builtin.or_else(|| install.builtin_provider_config.clone());
                        match install.runtime {
                            crate::wininstall::AgentRuntime::NativeExe => {
                                node = None;
                                // Official descriptor spawnArgs: ["app-server", "--stdio"].
                                args = vec!["app-server".to_string(), "--stdio".to_string()];
                            }
                            crate::wininstall::AgentRuntime::NodeBundle => {
                                node = install.app_exe.clone();
                                electron_as_node = node.is_some();
                            }
                        }
                        install.agent
                    }
                    None => find_installed_agent(home).ok_or_else(|| {
                        "agent not found: official ZCode installation not found; set \
                         ZCODE_INSTALL_DIR, ZCODE_AGENT_ENTRY or install the ZCode CLI/server release"
                            .to_string()
                    })?,
                }
            }
            #[cfg(not(target_os = "windows"))]
            {
                find_installed_agent(home).ok_or_else(|| {
                    "agent not found: set ZCODE_AGENT_ENTRY or install the ZCode CLI/server release"
                        .to_string()
                })?
            }
        };

        // Env-supplied Windows layouts: derive the bundled provider config next to the entry.
        #[cfg(target_os = "windows")]
        if builtin.is_none() {
            builtin = builtin_near_entry(&entry);
        }
        #[cfg(target_os = "windows")]
        {
            if let Some(path) = builtin.clone() {
                extra_env.push((
                    "ZCODE_BUILTIN_PROVIDER_CONFIG_FILE".to_string(),
                    path.to_string_lossy().to_string(),
                ));
            } else if !bundled {
                // A bundled SEA embeds the builtin provider config; only the official
                // node-bundle layout needs the explicit path.
                eprintln!(
                    "[zcode-agent] WARN: zcode-builtin.json not found under the install; \
                     the node agent may exit with provider-config error"
                );
            }
            eprintln!(
                "[zcode-agent] provider env: builtin={} personal={}",
                builtin
                    .as_ref()
                    .map(|p| p.display().to_string())
                    .unwrap_or_else(|| "<none>".into()),
                extra_env
                    .iter()
                    .find(|(k, _)| k == "ZCODE_PERSONAL_PROVIDER_CONFIG_FILE")
                    .map(|(_, v)| v.clone())
                    .unwrap_or_else(|| "<inherited>".into()),
            );
        }

        // Env-supplied Windows layouts: ZCode.exe as node / native zcode-agent.exe.
        if !electron_as_node {
            if let Some(n) = &node {
                if n.file_name()
                    .and_then(|v| v.to_str())
                    .map(|v| v.eq_ignore_ascii_case("zcode.exe"))
                    .unwrap_or(false)
                {
                    electron_as_node = true;
                }
            }
        }
        let entry_name = entry
            .file_name()
            .and_then(|v| v.to_str())
            .unwrap_or("")
            .to_ascii_lowercase();
        if !bundled
            && entry
                .extension()
                .and_then(|e| e.to_str())
                .map(|e| e.eq_ignore_ascii_case("exe"))
                == Some(true)
            && entry_name.contains("zcode-agent")
        {
            node = None;
            args = vec!["app-server".to_string(), "--stdio".to_string()];
        }

        if looks_like_script(&entry) && node.is_none() && !node_explicit {
            // W2: the official `resources/glm/zcode.cjs` requires the Electron-bundled Node v24
            // in `ZCode.exe` (or `resources/glm/node-runtime/node.exe`). Falling back to a
            // system `node.exe` (often v22) makes the agent exit with "SQLite migration
            // initialization failed". Prefer the install's own runtime before PATH.
            if let Some(runtime) = script_runtime_for_entry(&entry) {
                node = Some(runtime.node);
                electron_as_node |= runtime.electron_as_node;
            }
        }
        if looks_like_script(&entry) && node.is_none() {
            let sibling = entry
                .parent()
                .map(|p| p.join(if cfg!(windows) { "node.exe" } else { "node" }))
                .filter(|p| p.is_file());
            node = sibling.or_else(|| {
                std::env::var_os("PATH").and_then(|paths| {
                    std::env::split_paths(&paths)
                        .map(|p| p.join(if cfg!(windows) { "node.exe" } else { "node" }))
                        .find(|p| p.is_file())
                })
            });
            if node.is_none() {
                return Err(format!(
                    "node executable not found next to {}; set ZCODE_AGENT_NODE",
                    entry.display()
                ));
            }
        }
        let agent_home = std::env::var("ZCODE_AGENT_HOME")
            .ok()
            .filter(|v| !v.is_empty())
            .map(PathBuf::from);
        Ok(Self {
            node,
            entry,
            args,
            cwd: workspace_path.clone(),
            home: agent_home,
            workspace_path,
            env: extra_env,
            electron_as_node,
        })
    }
}

/// Agent shipped inside the app package: a single-file SEA build of the official
/// open-source CLI. Portable layouts keep it next to the GUI executable so the app
/// does not depend on an installed official ZCode desktop.
fn bundled_agent() -> Option<PathBuf> {
    let exe = std::env::current_exe().ok()?;
    bundled_agent_in(exe.parent()?)
}

fn bundled_agent_in(dir: &Path) -> Option<PathBuf> {
    let name = if cfg!(windows) {
        "zcode-agent.exe"
    } else {
        "zcode-agent"
    };
    [
        dir.join("agent").join(name),
        dir.join(name),
        dir.join("resources").join("agent").join(name),
    ]
    .into_iter()
    .find(|path| path.is_file())
}

fn truthy_env(name: &str) -> bool {
    matches!(
        std::env::var(name).ok().as_deref(),
        Some("1") | Some("true") | Some("yes") | Some("on") | Some("TRUE") | Some("True")
    )
}

/// Startup diagnostics without dumping environment values (they can contain secrets).
fn launch_summary(cfg: &AgentConfig) -> String {
    let node = cfg
        .node
        .as_ref()
        .map(|p| p.display().to_string())
        .unwrap_or_else(|| "<direct>".into());
    format!(
        "node={} entry={} args={:?} cwd={} home={} workspace={} electron_as_node={}",
        node,
        cfg.entry.display(),
        cfg.args,
        cfg.cwd.display(),
        cfg.home
            .as_ref()
            .map(|p| p.display().to_string())
            .unwrap_or_else(|| "<inherited>".into()),
        cfg.workspace_path.display(),
        cfg.electron_as_node,
    )
}

fn looks_like_script(entry: &Path) -> bool {
    matches!(
        entry.extension().and_then(|e| e.to_str()),
        Some("cjs") | Some("js") | Some("mjs")
    )
}

/// Node-compatible runtime resolved from the install that owns a script entry.
#[derive(Debug, Clone, PartialEq, Eq)]
struct ScriptRuntime {
    node: PathBuf,
    /// `true` means `node` is the Electron app binary and needs `ELECTRON_RUN_AS_NODE=1`.
    electron_as_node: bool,
}

/// Official-install precedence for a script entry (`.../resources/glm/zcode.cjs`):
///   1. `ZCode.exe` in an enclosing install directory (Electron's bundled Node v24);
///   2. `<entry-dir>/node-runtime/node[.exe]` (the official node bundle);
///   3. a sibling `node[.exe]`.
///
/// The PATH lookup stays in the caller: an install-owned runtime must never lose to an old
/// system Node (W2: Win11 picked `C:\Program Files\nodejs\node.exe` v22 and the SQLite
/// migration failed).
fn script_runtime_for_entry(entry: &Path) -> Option<ScriptRuntime> {
    let directory = entry.parent()?;
    // Check both spellings: unit tests build Windows layouts on Unix, and portable installs
    // sometimes carry `node` without the extension.
    let node_names: [&str; 2] = ["node.exe", "node"];
    let app_names: [&str; 3] = ["ZCode.exe", "zcode.exe", "ZCode GUI.exe"];

    // `entry` normally lives at `<install>/resources/glm/`; stop after a few ancestors so an
    // unrelated `ZCode.exe` higher up the tree is never adopted.
    for ancestor in directory.ancestors().skip(1).take(4) {
        for name in app_names {
            let candidate = ancestor.join(name);
            if candidate.is_file() {
                return Some(ScriptRuntime {
                    node: candidate,
                    electron_as_node: true,
                });
            }
        }
    }

    for name in node_names {
        for candidate in [directory.join("node-runtime").join(name), directory.join(name)] {
            if candidate.is_file() {
                return Some(ScriptRuntime {
                    node: candidate,
                    electron_as_node: false,
                });
            }
        }
    }
    None
}

/// Windows installs put the CLI builtin provider config at
/// `<resources>/config/provider/zcode-builtin.json`; the agent's own fallback also checks
/// `<entry-dir>/provider/zcode-builtin.json`. Used when the entry came from an env override.
#[cfg(target_os = "windows")]
fn builtin_near_entry(entry: &Path) -> Option<PathBuf> {
    let dir = entry.parent()?;
    let mut candidates = vec![dir.join("provider/zcode-builtin.json")];
    if let Some(resources) = dir.parent() {
        candidates.push(resources.join("config/provider/zcode-builtin.json"));
        candidates.push(resources.join("provider/zcode-builtin.json"));
    }
    candidates.into_iter().find(|p| p.is_file())
}

fn find_installed_agent(home: &Path) -> Option<PathBuf> {
    let releases = home.join(".zcode/server/releases");
    let mut candidates: Vec<(std::time::SystemTime, PathBuf)> = std::fs::read_dir(&releases)
        .ok()?
        .filter_map(|e| e.ok())
        .filter_map(|e| {
            let p = e.path().join("runtime/zcode.cjs");
            let modified = std::fs::metadata(&p).ok()?.modified().ok()?;
            Some((modified, p))
        })
        .collect();
    candidates.sort_by_key(|a| std::cmp::Reverse(a.0));
    candidates.into_iter().next().map(|(_, p)| p)
}

fn agent_error_from(v: &J) -> AgentError {
    let err = v.get("error").cloned().unwrap_or(J::Null);
    let message = err
        .get("message")
        .and_then(|m| m.as_str())
        .map(String::from)
        .or_else(|| err.as_str().map(String::from))
        .unwrap_or_else(|| "agent error".to_string());
    let code = err.get("code").map(|c| match c {
        J::String(s) => s.clone(),
        other => other.to_string(),
    });
    AgentError { message, code }
}

fn now_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

fn workspace_shape(path: &Path) -> J {
    let p = path.to_string_lossy().to_string();
    json!({"workspacePath": p, "workspaceKey": p})
}

impl AgentHandle {
    pub fn client_id(&self) -> &str {
        &self.inner.client_id
    }

    pub fn connection_id(&self) -> &str {
        &self.inner.connection_id
    }

    pub fn workspace_path(&self) -> &Path {
        &self.inner.workspace_path
    }

    pub fn workspace(&self) -> J {
        workspace_shape(&self.inner.workspace_path)
    }

    pub fn subscribe(&self) -> broadcast::Receiver<J> {
        self.inner.notifications.subscribe()
    }

    /// Server→client requests from the agent. Used by hostd to surface permission and
    /// AskUserQuestion prompts as `evt.interaction.requested`.
    pub fn subscribe_requests(&self) -> broadcast::Receiver<J> {
        self.inner.requests.subscribe()
    }

    pub fn pid(&self) -> u32 {
        self.inner.pid
    }

    pub fn model_settings(&self) -> J {
        self.inner
            .model_settings
            .try_lock()
            .map(|v| v.clone())
            .unwrap_or(J::Null)
    }

    fn send(&self, v: J) -> Result<(), AgentError> {
        self.inner.tx.send(v).map_err(|_| AgentError {
            message: "agent stdin closed".into(),
            code: None,
        })
    }

    /// Graceful stop mirroring the official stdio transport: close stdin (app-server's
    /// normal exit boundary is EOF), give the agent `grace` to flush, then kill the child.
    /// Safe to call more than once; later calls return immediately once the child is gone.
    ///
    /// If the agent exits on its own during the grace period, its process group is still
    /// signalled (before the leader is reaped) so MCP servers/tools it left behind die too.
    pub async fn shutdown(&self, grace: Duration) {
        let _ = self.inner.close.send(true);
        let deadline = tokio::time::Instant::now() + grace;
        loop {
            {
                let mut guard = self.inner.child.lock().await;
                let Some(child) = guard.as_mut() else { return };
                match try_wait_after_group_cleanup(child, self.inner.process_group) {
                    Ok(Some(_)) => {
                        // The agent exited on its own during the grace period. The helper has
                        // already killed whatever it left in its process group; clear the slot
                        // so `Inner::drop` never signals the (possibly reused) pgid again.
                        *guard = None;
                        return;
                    }
                    Ok(None) => {}
                    Err(_) => break,
                }
            }
            if tokio::time::Instant::now() >= deadline {
                break;
            }
            tokio::time::sleep(Duration::from_millis(50)).await;
        }
        let mut guard = self.inner.child.lock().await;
        if let Some(mut child) = guard.take() {
            eprintln!("[zcode-agent] shutdown grace elapsed; killing child");
            // Signal the whole group before `wait()` reaps the direct child (see
            // `kill_agent_tree`), so agent-spawned MCP servers/tool processes die too.
            kill_agent_tree(&mut child, self.inner.process_group);
            let _ = tokio::time::timeout(Duration::from_secs(2), child.wait()).await;
        }
    }

    pub async fn request(&self, method: &str, params: J) -> Result<J, AgentError> {
        self.request_timeout(method, params, 60).await
    }

    pub async fn request_timeout(
        &self,
        method: &str,
        params: J,
        timeout_secs: u64,
    ) -> Result<J, AgentError> {
        let id = self.inner.next_id.fetch_add(1, Ordering::SeqCst) + 1;
        let (tx, rx) = oneshot::channel();
        self.inner.pending.lock().await.insert(id, tx);
        if let Err(e) = self.send(json!({"id": id, "method": method, "params": params})) {
            self.inner.pending.lock().await.remove(&id);
            return Err(e);
        }
        match tokio::time::timeout(Duration::from_secs(timeout_secs), rx).await {
            Ok(Ok(res)) => res,
            _ => {
                self.inner.pending.lock().await.remove(&id);
                Err(AgentError {
                    message: format!("agent timeout: {method}"),
                    code: None,
                })
            }
        }
    }

    /// v4 command envelope expected by the agent: top-level envelope fields plus the
    /// workspace/connection context.
    pub async fn command(&self, envelope: &J) -> Result<J, AgentError> {
        let mut params = envelope.clone();
        if let J::Object(map) = &mut params {
            map.insert("clientId".into(), J::String(self.client_id().to_string()));
            map.insert(
                "connectionId".into(),
                J::String(self.connection_id().to_string()),
            );
            map.insert("inputOrigin".into(), J::String("desktop".into()));
            map.entry("workspace").or_insert_with(|| self.workspace());
        }
        self.request("v4/command", params).await
    }

    /// Subscribe to a conversation, sessions-index or workspace-config topic. `extra` carries
    /// renderer-provided protocol fields (base/visibility/...) plus the trusted connection id.
    pub async fn conversation_subscribe(
        &self,
        topic: &str,
        extra: Option<&J>,
    ) -> Result<J, AgentError> {
        let mut params = json!({
            "topic": topic,
            "connectionId": self.connection_id(),
            "clientMode": "desktop-continuous",
            "workspace": self.workspace(),
        });
        if let (Some(J::Object(extra)), Some(target)) = (extra, params.as_object_mut()) {
            for (key, value) in extra {
                target.insert(key.clone(), value.clone());
            }
        }
        if let Some(map) = params.as_object_mut() {
            if !map.contains_key("base") {
                map.entry("historyFirst").or_insert(json!(true));
            }
        }
        self.request("v4/conversation/subscribe", params).await
    }

    pub async fn conversation_unsubscribe(
        &self,
        topic: &str,
        subscription_id: &str,
        connection_id: Option<&str>,
    ) -> Result<J, AgentError> {
        self.request(
            "v4/conversation/unsubscribe",
            json!({
                "topic": topic,
                "subscriptionId": subscription_id,
                "connectionId": connection_id.unwrap_or_else(|| self.connection_id()),
            }),
        )
        .await
    }
}

/// Spawn the agent, wait for storage readiness, then cache capabilities + the model list.
pub async fn spawn(cfg: AgentConfig) -> Result<AgentHandle, String> {
    let mut cmd = if let Some(node) = &cfg.node {
        let mut c = tokio::process::Command::new(node);
        c.arg(&cfg.entry);
        c
    } else {
        tokio::process::Command::new(&cfg.entry)
    };
    cmd.args(&cfg.args)
        .current_dir(&cfg.cwd)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .kill_on_drop(true);
    if let Some(home) = &cfg.home {
        cmd.env("HOME", home);
        cmd.env("USERPROFILE", home);
    }
    for (k, v) in &cfg.env {
        cmd.env(k, v);
    }
    // Windows desktop's ZCode.exe is an Electron binary; ELECTRON_RUN_AS_NODE makes it execute
    // the bundled zcode.cjs instead of opening another app window.
    if cfg.electron_as_node {
        cmd.env("ELECTRON_RUN_AS_NODE", "1");
    }
    // Put the agent in its own process group (Unix) so exit/crash cleanup can signal the
    // whole tree it spawns (MCP servers, tool subprocesses) at once. Windows has no process
    // groups in this sense; the kill-on-close job object below covers the tree there.
    #[cfg(unix)]
    cmd.process_group(0);
    // Refuse to launch once an exit path has started: the retry loop in `main` keeps calling
    // this every 2s during shutdown, and a child spawned after the exit snapshot would never
    // be reclaimed. Holding the gate from this check through registration means the exit path
    // either sets the flag before the check (spawn refused) or snapshots after the entry is
    // published (agent reclaimed); there are no `await`s in that span, so a child cannot be
    // in-flight but unregistered while an exit snapshot runs.
    let spawn_gate = lock_spawn_gate().await;
    ensure_spawn_allowed(&SHUTTING_DOWN)?;
    eprintln!("[zcode-agent] launch: {}", launch_summary(&cfg));
    let mut child = cmd.spawn().map_err(|e| {
        format!(
            "spawn agent {}: {e}",
            cfg.node
                .as_ref()
                .map(|n| format!("{} {}", n.display(), cfg.entry.display()))
                .unwrap_or_else(|| cfg.entry.display().to_string())
        )
    })?;
    let pid = child.id().unwrap_or(0);
    eprintln!("[zcode-agent] spawned pid={pid}");
    // `process_group(0)` makes the child's pid the group id.
    #[cfg(unix)]
    let process_group = (pid != 0).then_some(pid);
    #[cfg(not(unix))]
    let process_group: Option<u32> = None;
    #[cfg(target_os = "windows")]
    let job = match crate::winjob::JobHandle::assign(&child) {
        Ok(job) => {
            eprintln!("[zcode-agent] job object assigned (kill-on-close)");
            Some(job)
        }
        Err(e) => {
            eprintln!("[zcode-agent] job object unavailable: {e}");
            None
        }
    };
    #[cfg(not(target_os = "windows"))]
    let job: Option<AgentJob> = None;
    let stdin = child.stdin.take().ok_or("agent stdin unavailable")?;
    let stdout = child.stdout.take().ok_or("agent stdout unavailable")?;
    let stderr = child.stderr.take().ok_or("agent stderr unavailable")?;

    // Official desktop-managed execution delegates credential encryption/decryption to the
    // host over `interaction/requestCredentialCipher`; the agent never touches the key.
    let credential_home = cfg.home.clone().unwrap_or_else(crate::pathutil::home_dir);
    let credentials =
        std::sync::Arc::new(crate::credsec::CredentialStore::resolve(&credential_home));
    let (tx, mut rx) = mpsc::unbounded_channel::<J>();
    let (close, mut close_rx) = watch::channel(false);
    let (notifications, _) = broadcast::channel::<J>(4096);
    let (requests, _) = broadcast::channel::<J>(1024);
    let (ready_tx, ready_rx) = watch::channel(false);
    let client_id = format!("tauri-host-{:x}", now_ms());
    let connection_id = format!("host-conn-{:x}", now_ms());
    let inner = Arc::new(Inner {
        tx,
        close,
        next_id: AtomicU64::new(0),
        pending: Mutex::new(HashMap::new()),
        notifications: notifications.clone(),
        requests: requests.clone(),
        pid,
        child: Mutex::new(Some(child)),
        process_group,
        stderr_tail: Mutex::new(String::new()),
        _job: job,
        client_id,
        connection_id,
        workspace_path: cfg.workspace_path.clone(),
        model_settings: Mutex::new(J::Null),
        capabilities: Mutex::new(J::Null),
    });

    // writer
    let mut stdin = stdin;
    let inner_w = inner.clone();
    tokio::spawn(async move {
        loop {
            tokio::select! {
                // App shutdown: drop stdin so app-server sees EOF and flushes its own state.
                changed = close_rx.changed() => {
                    if changed.is_err() || *close_rx.borrow() {
                        break;
                    }
                }
                msg = rx.recv() => {
                    let Some(msg) = msg else { break };
                    let line = match serde_json::to_string(&msg) {
                        Ok(l) => l,
                        Err(e) => {
                            eprintln!("[zcode-agent] serialize failed: {e}");
                            continue;
                        }
                    };
                    if stdin.write_all(line.as_bytes()).await.is_err()
                        || stdin.write_all(b"\n").await.is_err()
                        || stdin.flush().await.is_err()
                    {
                        eprintln!("[zcode-agent] stdin write failed");
                        break;
                    }
                }
            }
        }
        drop(stdin);
        let _ = &inner_w;
    });

    // stderr (tail kept for spawn/ready errors)
    let inner_e = inner.clone();
    tokio::spawn(async move {
        let mut lines = BufReader::new(stderr).lines();
        while let Ok(Some(line)) = lines.next_line().await {
            eprintln!("[zcode-agent] {line}");
            let mut tail = inner_e.stderr_tail.lock().await;
            tail.push_str(&line);
            tail.push('\n');
            truncate_stderr_tail(&mut tail);
        }
    });

    // reader: responses, server requests, notifications
    let inner_r = inner.clone();
    let ready_r = ready_tx.clone();
    let credentials_r = credentials.clone();
    tokio::spawn(async move {
        let mut lines = BufReader::new(stdout).lines();
        while let Ok(Some(line)) = lines.next_line().await {
            if line.trim().is_empty() {
                continue;
            }
            let msg: J = match serde_json::from_str(&line) {
                Ok(v) => v,
                Err(e) => {
                    eprintln!("[zcode-agent] bad json line: {e}");
                    continue;
                }
            };
            let has_id = msg.get("id").is_some();
            let has_result = msg.get("result").is_some();
            let has_error = msg.get("error").is_some();
            if has_id && (has_result || has_error) {
                let id = msg.get("id").and_then(|v| v.as_u64()).unwrap_or(0);
                let res = if has_error {
                    Err(agent_error_from(&msg))
                } else {
                    Ok(msg.get("result").cloned().unwrap_or(J::Null))
                };
                if let Some(tx) = inner_r.pending.lock().await.remove(&id) {
                    let _ = tx.send(res);
                }
                continue;
            }
            let method = msg.get("method").and_then(|m| m.as_str()).unwrap_or("");
            if method.is_empty() {
                continue;
            }
            if has_id {
                // Mirror server requests to hostd before the legacy decision below. The legacy
                // renderer path still defers permission/user-input to v4 `resolveInteraction`;
                // hostd uses this stream only to *observe* and emit its own event.
                let _ = inner_r.requests.send(msg.clone());
                // Permission and user-input prompts are resolved through the v4
                // `resolveInteraction` command produced by the renderer's projection store.
                // Answering the legacy server request here would race that command (or deny it
                // with -32601), so leave the request pending and let the v4 path settle it.
                if matches!(
                    method,
                    "interaction/requestPermission" | "interaction/requestUserInput"
                ) {
                    eprintln!("[zcode-agent] defer {method} to renderer resolveInteraction");
                    continue;
                }
                // server → client request: answer with the host-side defaults Phase 0 validated
                let id = msg.get("id").cloned().unwrap_or(J::Null);
                let params = msg.get("params").cloned().unwrap_or(J::Null);
                let (result, error): (Option<J>, Option<J>) = match method {
                    "session/requestRuntimePreferences" => (
                        Some(json!({
                            "askUserQuestionAutoResolutionEnabled": true,
                            "nativeSearchEnhancementsEnabled": true,
                            "memoryEnabled": false,
                            "subagentRuntimeConfigEnabled": false,
                            "appControlEnabled": false
                        })),
                        None,
                    ),
                    "interaction/requestOfficialMcpAuthHeaders" => (
                        Some(json!({"ok": false, "reason": "official_auth_unavailable"})),
                        None,
                    ),
                    "interaction/requestCredentialCipher" => {
                        let operation = params.get("operation").and_then(J::as_str).unwrap_or("");
                        let value = params.get("value").and_then(J::as_str);
                        match (operation, value) {
                            ("encrypt", Some(value)) => {
                                let reply = match credentials_r.encrypt(value) {
                                    Ok(sealed) => json!({"ok": true, "value": sealed}),
                                    Err(error) => json!({
                                        "ok": false,
                                        "error": {"code": error.code, "message": error.message}
                                    }),
                                };
                                (Some(reply), None)
                            }
                            ("decrypt", Some(value)) => {
                                let reply = match credentials_r.decrypt(value) {
                                    Ok(plain) => json!({"ok": true, "value": plain}),
                                    Err(error) => json!({
                                        "ok": false,
                                        "error": {"code": error.code, "message": error.message}
                                    }),
                                };
                                (Some(reply), None)
                            }
                            _ => (
                                None,
                                Some(json!({
                                    "code": -32602,
                                    "message": "Invalid credential cipher request"
                                })),
                            ),
                        }
                    }
                    "interaction/requestProviderRuntimeHeaders" => (
                        None,
                        Some(json!({
                            "code": -32602,
                            "message": "Provider runtime headers are unavailable"
                        })),
                    ),
                    "session/readReplyLanguage" => (Some(json!({"language": "zh-CN"})), None),
                    _ => {
                        eprintln!(
                            "[zcode-agent] unhandled server request {method} params={}",
                            params.to_string().chars().take(400).collect::<String>()
                        );
                        (
                            None,
                            Some(
                                json!({"code": -32601, "message": format!("host has no handler for {method}")}),
                            ),
                        )
                    }
                };
                let reply = match (result, error) {
                    (Some(r), _) => json!({"id": id, "result": r}),
                    (_, Some(e)) => json!({"id": id, "error": e}),
                    _ => continue,
                };
                let _ = inner_r.tx.send(reply);
                continue;
            }
            if method == "startup/storageState" {
                let phase = msg
                    .get("params")
                    .and_then(|p| p.get("phase"))
                    .and_then(|p| p.as_str())
                    .unwrap_or("");
                if phase == "ready" {
                    let _ = ready_r.send(true);
                } else if phase == "failed" {
                    eprintln!(
                        "[zcode-agent] storage startup failed: {}",
                        msg.get("params").cloned().unwrap_or(J::Null)
                    );
                }
            }
            let _ = notifications.send(msg);
        }
        eprintln!("[zcode-agent] stdout closed");
        let _ = ready_r.send(true); // unblock waiters; request() will fail if really dead
    });

    // Runtime exit diagnostics: keep the child in Inner (so Drop can kill it) and poll try_wait.
    let inner_x = inner.clone();
    tokio::spawn(async move {
        loop {
            tokio::time::sleep(Duration::from_millis(750)).await;
            let mut guard = inner_x.child.lock().await;
            let Some(child) = guard.as_mut() else { break };
            match try_wait_after_group_cleanup(child, inner_x.process_group) {
                Ok(Some(status)) => {
                    let tail = inner_x.stderr_tail.lock().await.clone();
                    eprintln!(
                        "[zcode-agent] exited: {status}{}",
                        if tail.is_empty() {
                            String::new()
                        } else {
                            format!(
                                "; stderr tail: {}",
                                tail.lines()
                                    .rev()
                                    .take(6)
                                    .map(|s| s.to_string())
                                    .collect::<Vec<_>>()
                                    .join(" | ")
                            )
                        }
                    );
                    *guard = None;
                    let _ = inner_x.notifications.send(json!({
                        "method": "agent/exited",
                        "params": {"status": status.to_string(), "code": status.code()}
                    }));
                    break;
                }
                Ok(None) => {}
                Err(e) => {
                    eprintln!("[zcode-agent] try_wait failed: {e}");
                    break;
                }
            }
        }
    });

    let handle = AgentHandle { inner };
    // Make the agent reachable by the process-exit paths before any startup probe `await`s:
    // the caller only sees the handle once all of them finish, which can take minutes.
    register_spawned_agent(&handle.inner);
    // The entry is published while the gate is still held, so an exit path that was waiting on
    // it snapshots (and reclaims) this agent. Release before the startup probes below, which
    // can take minutes; holding the gate across them would block every exit path.
    drop(spawn_gate);
    // Defense in depth: if an exit path begins right after the gate is released it snapshots
    // this entry and kills it; the re-check lets this side bail out instead of proceeding to
    // startup probes for an agent that is already being reclaimed (`shutdown` is idempotent).
    if is_shutting_down() {
        eprintln!("[zcode-agent] spawn aborted: process is shutting down");
        handle.shutdown(Duration::ZERO).await;
        return Err("agent spawn aborted: process is shutting down".to_string());
    }
    let mut ready = ready_rx;
    let deadline = tokio::time::Instant::now() + Duration::from_secs(120);
    loop {
        if *ready.borrow() {
            break;
        }
        match tokio::time::timeout_at(deadline, ready.changed()).await {
            Ok(Ok(())) => continue,
            _ => {
                let tail = handle.inner.stderr_tail.lock().await.clone();
                // Do not leave this half-started instance (and its process group) behind: the
                // caller retries, and a second agent would then race the first for the profile
                // DB. `shutdown` is also what the signal path would have done.
                handle.shutdown(Duration::ZERO).await;
                return Err(format!(
                    "agent storage not ready within 120s{}",
                    if tail.is_empty() {
                        String::new()
                    } else {
                        format!(
                            "; stderr: {}",
                            tail.lines()
                                .rev()
                                .take(8)
                                .map(|s| s.to_string())
                                .collect::<Vec<_>>()
                                .join(" | ")
                        )
                    }
                ));
            }
        }
    }
    // The agent may have died while we waited for `storageState: ready`. Reap it here (the
    // helper also kills whatever it left in its process group), then clear the child slot:
    // `Inner::drop` must not signal a process group whose leader has already been reaped,
    // because that pid — and with it the pgid — may have been reused by then.
    let startup_exit = {
        let mut guard = handle.inner.child.lock().await;
        match guard
            .as_mut()
            .map(|child| try_wait_after_group_cleanup(child, handle.inner.process_group))
        {
            Some(Ok(Some(status))) => {
                *guard = None;
                Some(status)
            }
            _ => None,
        }
    };
    if let Some(status) = startup_exit {
        // Wake the stdin writer so the background tasks can finish and `Inner` can drop; the
        // agent is gone, so there is nothing left to flush.
        let _ = handle.inner.close.send(true);
        let tail = handle.inner.stderr_tail.lock().await.clone();
        return Err(format!(
            "agent exited during startup ({status}){}",
            if tail.is_empty() {
                String::new()
            } else {
                format!(
                    "; stderr: {}",
                    tail.lines()
                        .rev()
                        .take(8)
                        .map(|s| s.to_string())
                        .collect::<Vec<_>>()
                        .join(" | ")
                )
            }
        ));
    }

    match handle
        .request_timeout("runtime/capabilities", json!({}), 30)
        .await
    {
        Ok(caps) => *handle.inner.capabilities.lock().await = caps,
        Err(e) => eprintln!("[zcode-agent] runtime/capabilities failed: {e}"),
    }

    // A deferred session materializes the provider registry without persisting a visible task;
    // closing it leaves the sessions-index untouched (Phase 0 probe #7). This is the same model
    // list the renderer's model picker expects.
    let probe_sid = format!("sess_hostboot_{}", now_ms());
    let created = handle
        .request_timeout(
            "session/create",
            json!({
                "workspace": handle.workspace(),
                "persistence": "deferred",
                "titleGenerationEnabled": false,
                "sessionId": probe_sid,
            }),
            60,
        )
        .await;
    match created {
        Ok(created) => {
            if let Some(model) = created.get("settings").and_then(|s| s.get("model")) {
                *handle.inner.model_settings.lock().await = model.clone();
            }
            let sid = created
                .get("session")
                .and_then(|s| s.get("sessionId"))
                .and_then(|s| s.as_str())
                .unwrap_or(&probe_sid)
                .to_string();
            let _ = handle
                .request_timeout("session/close", json!({"sessionId": sid}), 20)
                .await;
        }
        Err(e) => eprintln!("[zcode-agent] model bootstrap session failed: {e}"),
    }

    // Diagnostics must never touch stdout: hostd reserves it for NDJSON frames, and the reader
    // treats a non-JSON line as a protocol violation.
    eprintln!(
        "[zcode-agent] ready (client {}, workspace {})",
        handle.client_id(),
        handle.workspace_path().display()
    );
    Ok(handle)
}

#[cfg(test)]
mod host_stdio_tests {
    use super::*;

    /// Process-wide serialisation for tests that touch [`SPAWNED_AGENTS`] / [`SHUTTING_DOWN`].
    ///
    /// The crate has a single test binary and tests run in parallel by default. A shutdown test
    /// snapshots the global registry and sets the flag, so running it next to any test that
    /// spawns an agent would kill that agent and make its `spawn()` fail the "shutting down"
    /// gate. Every spawn/shutdown test in this module takes this lock first; the flag is
    /// restored by [`ShutdownFlagGuard`] even on panic.
    ///
    /// `projectdata.rs`'s ignored real-agent test lives in another module and cannot be wired
    /// here (out of this change's file scope), so running it concurrently with these tests via
    /// `--ignored` is still racy. Run it alone.
    /// An async-aware lock: these tests hold it across `await`s, which a `std::sync::Mutex`
    /// guard may not do (and clippy rejects).
    static TEST_LOCK: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());

    async fn serial_test_lock() -> tokio::sync::MutexGuard<'static, ()> {
        TEST_LOCK.lock().await
    }

    /// Resets the global shutdown flag for a test and always clears it again on drop, so a
    /// failed assertion or panic cannot leave the flag set for the rest of the test binary.
    struct ShutdownFlagGuard;

    impl ShutdownFlagGuard {
        fn new() -> Self {
            SHUTTING_DOWN.store(false, Ordering::SeqCst);
            Self
        }
    }

    impl Drop for ShutdownFlagGuard {
        fn drop(&mut self) {
            SHUTTING_DOWN.store(false, Ordering::SeqCst);
        }
    }

    #[cfg(target_os = "linux")]
    fn test_inner(child: tokio::process::Child, pgid: u32) -> Arc<Inner> {
        let (tx, _rx) = mpsc::unbounded_channel();
        let (close, _close_rx) = watch::channel(false);
        let (notifications, _) = broadcast::channel(4);
        let (requests, _) = broadcast::channel(4);
        Arc::new(Inner {
            tx,
            close,
            next_id: AtomicU64::new(0),
            pending: Mutex::new(HashMap::new()),
            notifications,
            requests,
            pid: 0,
            child: Mutex::new(Some(child)),
            process_group: Some(pgid),
            stderr_tail: Mutex::new(String::new()),
            _job: None,
            client_id: "test-client".into(),
            connection_id: "test-connection".into(),
            workspace_path: PathBuf::from("/tmp"),
            model_settings: Mutex::new(J::Null),
            capabilities: Mutex::new(J::Null),
        })
    }

    /// W2: an installed `resources/glm/zcode.cjs` must use the install's Electron runtime, not
    /// whatever Node happens to be on PATH.
    #[test]
    fn official_install_runtime_prefers_zcode_exe_over_node_runtime() {
        let root = std::env::temp_dir().join(format!(
            "zcode-agent-runtime-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        let glm = root.join("resources/glm");
        std::fs::create_dir_all(glm.join("node-runtime")).unwrap();
        std::fs::write(root.join("ZCode.exe"), b"").unwrap();
        std::fs::write(glm.join("zcode.cjs"), b"").unwrap();
        std::fs::write(glm.join("node-runtime/node.exe"), b"").unwrap();

        let runtime = script_runtime_for_entry(&glm.join("zcode.cjs")).expect("runtime");
        assert_eq!(runtime.node, root.join("ZCode.exe"));
        assert!(runtime.electron_as_node);

        // Without the desktop binary the bundled node-runtime wins over a sibling/PATH node.
        std::fs::remove_file(root.join("ZCode.exe")).unwrap();
        std::fs::write(glm.join("node.exe"), b"").unwrap();
        let runtime = script_runtime_for_entry(&glm.join("zcode.cjs")).expect("runtime");
        assert_eq!(runtime.node, glm.join("node-runtime/node.exe"));
        assert!(!runtime.electron_as_node);

        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn script_entry_without_install_layout_falls_back_to_sibling_node() {
        let root = std::env::temp_dir().join(format!(
            "zcode-agent-sibling-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        std::fs::create_dir_all(&root).unwrap();
        std::fs::write(root.join("agent.cjs"), b"").unwrap();
        assert_eq!(script_runtime_for_entry(&root.join("agent.cjs")), None);
        let node = root.join(if cfg!(windows) { "node.exe" } else { "node" });
        std::fs::write(&node, b"").unwrap();
        let runtime = script_runtime_for_entry(&root.join("agent.cjs")).expect("sibling node");
        assert_eq!(runtime.node, node);
        assert!(!runtime.electron_as_node);
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn discover_pins_personal_provider_config_to_host_home() {
        let home = std::env::temp_dir().join(format!(
            "zcode-agent-provider-pin-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        std::fs::create_dir_all(&home).unwrap();
        let entry = home.join("fake-agent.exe");
        std::fs::write(&entry, b"").unwrap();
        let wrong = home.join("wrong-provider-config.json");

        let previous_entry = std::env::var_os("ZCODE_AGENT_ENTRY");
        let previous_personal = std::env::var_os("ZCODE_PERSONAL_PROVIDER_CONFIG_FILE");
        std::env::set_var("ZCODE_AGENT_ENTRY", &entry);
        std::env::set_var("ZCODE_PERSONAL_PROVIDER_CONFIG_FILE", &wrong);

        let config = AgentConfig::discover(&home, home.join("ws")).expect("discover");

        match previous_entry {
            Some(value) => std::env::set_var("ZCODE_AGENT_ENTRY", value),
            None => std::env::remove_var("ZCODE_AGENT_ENTRY"),
        }
        match previous_personal {
            Some(value) => std::env::set_var("ZCODE_PERSONAL_PROVIDER_CONFIG_FILE", value),
            None => std::env::remove_var("ZCODE_PERSONAL_PROVIDER_CONFIG_FILE"),
        }

        let expected = home
            .join(".zcode/v2/provider_config.json")
            .to_string_lossy()
            .to_string();
        assert!(
            config
                .env
                .iter()
                .any(|(key, value)| key == "ZCODE_PERSONAL_PROVIDER_CONFIG_FILE"
                    && value == &expected),
            "agent must use the host profile, got {:?}",
            config.env
        );
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn truncate_stderr_tail_leaves_short_tail_untouched() {
        let mut tail = "ready 世界\n".to_string();
        let original = tail.clone();
        truncate_stderr_tail(&mut tail);
        assert_eq!(tail, original);
    }

    #[test]
    fn truncate_stderr_tail_does_not_split_multibyte_char() {
        // `中` occupies bytes 5_000..5_003, so the old cut point `len - 12_000 == 5_001`
        // fell inside it and `split_off` panicked.
        let mut tail = String::new();
        tail.push_str(&"a".repeat(5_000));
        tail.push('中');
        tail.push_str(&"b".repeat(11_998));
        assert_eq!(tail.len(), 17_001);
        assert!(!tail.is_char_boundary(tail.len() - STDERR_TAIL_KEEP));

        truncate_stderr_tail(&mut tail);

        assert!(
            tail.len() <= STDERR_TAIL_KEEP,
            "tail too long: {}",
            tail.len()
        );
        assert_eq!(tail, "b".repeat(11_998));
    }

    #[test]
    fn truncate_stderr_tail_keeps_recent_multibyte_lines() {
        let mut tail = String::new();
        for i in 0..3_000 {
            tail.push_str(&format!("第{i}行 stderr 输出\n"));
        }
        assert!(tail.len() > STDERR_TAIL_LIMIT);

        truncate_stderr_tail(&mut tail);

        assert!(tail.len() <= STDERR_TAIL_KEEP);
        assert!(tail.ends_with("第2999行 stderr 输出\n"));
    }

    /// The group must be signalled while the leader's pid is still reserved; `waitid(WNOWAIT)`
    /// is what makes that possible. If it reaped the child instead, `child.id()` would already
    /// be `None` and a group signal would race a reused pgid.
    #[cfg(unix)]
    #[tokio::test]
    async fn child_exited_unreaped_peeks_without_reaping() {
        let mut child = tokio::process::Command::new("sh")
            .arg("-c")
            .arg("exit 3")
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .expect("spawn sh");

        let mut observed = false;
        for _ in 0..250 {
            if child_exited_unreaped(&child) {
                observed = true;
                break;
            }
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
        assert!(observed, "child exit was never observed");
        assert!(
            child.id().is_some(),
            "waitid(WNOWAIT) must not reap the child"
        );
        assert_eq!(child.try_wait().unwrap().unwrap().code(), Some(3));
    }

    /// When the agent exits on its own, MCP servers/tool subprocesses it spawned stay in its
    /// process group. The exit path must signal that group before reaping the leader.
    #[cfg(target_os = "linux")]
    #[tokio::test]
    async fn try_wait_cleanup_kills_leftover_group_members() {
        use tokio::io::AsyncBufReadExt;

        let mut child = tokio::process::Command::new("sh")
            .arg("-c")
            // `sleep` inherits the process group; the shell then exits and leaves it behind.
            .arg("sleep 30 & echo $!; exit 7")
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::piped())
            .stderr(std::process::Stdio::null())
            .process_group(0)
            .spawn()
            .expect("spawn sh");
        let pgid = child.id().expect("child id");
        let stdout = child.stdout.take().expect("stdout");
        let mut lines = tokio::io::BufReader::new(stdout).lines();
        let sleeper: i32 = lines
            .next_line()
            .await
            .expect("read pid line")
            .expect("pid line present")
            .trim()
            .parse()
            .expect("sleep pid");

        let status = loop {
            match try_wait_after_group_cleanup(&mut child, Some(pgid)) {
                Ok(Some(status)) => break status,
                Ok(None) => tokio::time::sleep(Duration::from_millis(20)).await,
                Err(e) => panic!("try_wait failed: {e}"),
            }
        };
        assert_eq!(status.code(), Some(7), "agent exit status");

        // The orphaned `sleep` must be dead; a zombie counts as dead (it no longer runs).
        let mut killed = false;
        for _ in 0..250 {
            match process_state(sleeper) {
                None | Some('Z') => {
                    killed = true;
                    break;
                }
                _ => tokio::time::sleep(Duration::from_millis(20)).await,
            }
        }
        assert!(
            killed,
            "leftover group member {sleeper} survived the cleanup"
        );
    }

    /// `try_wait_after_group_cleanup` must not reap a child that `waitid` reports as running.
    /// Falling through to `try_wait()` there would race the group signal: the child can exit
    /// between the two syscalls, `try_wait` reaps it, and the MCP servers it left behind are
    /// never signalled. The helper therefore reports `None` and the caller polls again.
    #[cfg(unix)]
    #[tokio::test]
    async fn try_wait_cleanup_does_not_reap_running_child() {
        let mut child = tokio::process::Command::new("sh")
            .arg("-c")
            .arg("sleep 30")
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .process_group(0)
            .spawn()
            .expect("spawn sh");
        let pgid = child.id().expect("child id");

        for _ in 0..5 {
            assert!(
                try_wait_after_group_cleanup(&mut child, Some(pgid))
                    .expect("probe")
                    .is_none(),
                "a running child must be reported as not exited"
            );
            assert!(child.id().is_some(), "the child must not be reaped");
            tokio::time::sleep(Duration::from_millis(20)).await;
        }

        kill_agent_tree(&mut child, Some(pgid));
        let _ = tokio::time::timeout(Duration::from_secs(2), child.wait()).await;
    }

    /// The exit path must reclaim an agent that was registered by `spawn()` but never stored in
    /// the Router — the window where startup probing (storageState) keeps `spawn()` from
    /// returning while the agent already lives in its own process group.
    #[cfg(target_os = "linux")]
    #[tokio::test]
    async fn shutdown_all_agents_reclaims_agent_not_yet_in_router() {
        let _test_lock = serial_test_lock().await;
        let _reset_flag = ShutdownFlagGuard::new();
        let child = tokio::process::Command::new("sh")
            .arg("-c")
            .arg("sleep 30")
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .process_group(0)
            .spawn()
            .expect("spawn sh");
        let pgid = child.id().expect("child id");
        let inner = test_inner(child, pgid);
        register_spawned_agent(&inner);
        // Model `spawn()` still awaiting `storageState`: nobody holds this as `AgentHandle`.
        shutdown_all_agents(Duration::from_millis(50)).await;

        let mut reclaimed = false;
        for _ in 0..250 {
            match process_state(pgid as i32) {
                None | Some('Z') => {
                    reclaimed = true;
                    break;
                }
                _ => tokio::time::sleep(Duration::from_millis(20)).await,
            }
        }
        assert!(reclaimed, "agent {pgid} survived the exit-path shutdown");
    }

    /// `spawn()` and the exit path run on different runtime threads, so the decision to launch
    /// is guarded by a process-wide flag that is set before the registry snapshot. Once it is
    /// set, every retry of the 2s start loop in `main` must be refused: a child launched after
    /// the snapshot would never be reclaimed (`process::exit` runs no destructors).
    #[test]
    fn spawn_gate_refuses_after_shutdown_begins_and_on_every_retry() {
        let shutting_down = AtomicBool::new(false);
        assert!(ensure_spawn_allowed(&shutting_down).is_ok());
        shutting_down.store(true, Ordering::SeqCst);
        for _ in 0..5 {
            let err = ensure_spawn_allowed(&shutting_down)
                .expect_err("a spawn retry during shutdown must be refused");
            assert!(err.contains("shutting down"), "unexpected error: {err}");
        }
    }

    /// The Exit handler and the 10s signal fallback both call `shutdown_all_agents`. Draining
    /// the registry in the first call would make the fallback exit the process while agents it
    /// never saw are still running, so repeated calls must see the same entries and be harmless.
    #[cfg(target_os = "linux")]
    #[tokio::test]
    async fn shutdown_all_agents_is_repeatable_and_keeps_handles() {
        let _test_lock = serial_test_lock().await;
        let _reset_flag = ShutdownFlagGuard::new();
        let child = tokio::process::Command::new("sh")
            .arg("-c")
            .arg("sleep 30")
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .process_group(0)
            .spawn()
            .expect("spawn sh");
        let pgid = child.id().expect("child id");
        let inner = test_inner(child, pgid);
        register_spawned_agent(&inner);

        shutdown_all_agents(Duration::from_millis(50)).await;
        {
            let guard = SPAWNED_AGENTS.lock().unwrap_or_else(|e| e.into_inner());
            assert!(
                guard
                    .iter()
                    .any(|weak| weak.ptr_eq(&Arc::downgrade(&inner))),
                "shutdown_all_agents must snapshot the registry, not drain it"
            );
        }
        shutdown_all_agents(Duration::from_millis(50)).await;
        assert!(
            inner.child.lock().await.is_none(),
            "the child slot must be cleared by the first pass"
        );

        let mut dead = false;
        for _ in 0..250 {
            match process_state(pgid as i32) {
                None | Some('Z') => {
                    dead = true;
                    break;
                }
                _ => tokio::time::sleep(Duration::from_millis(20)).await,
            }
        }
        assert!(dead, "agent {pgid} survived the repeatable shutdown");
    }

    /// `spawn()` publishes its registry entry while holding [`SPAWN_GATE`]. An exit path that
    /// starts while the child already exists but is not registered yet must wait for the gate
    /// instead of snapshotting an empty registry — otherwise `process::exit` kills the spawn
    /// thread before it can register (or re-check), orphaning the agent in its own group.
    #[cfg(target_os = "linux")]
    #[tokio::test]
    async fn shutdown_all_agents_waits_for_in_flight_spawn() {
        let _test_lock = serial_test_lock().await;
        let _reset_flag = ShutdownFlagGuard::new();

        // Model the in-flight spawn: `spawn()` is inside its critical section (gate held and
        // child forked) but has not reached `register_spawned_agent` yet.
        let spawn_gate = lock_spawn_gate().await;
        let child = tokio::process::Command::new("sh")
            .arg("-c")
            .arg("sleep 30")
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .process_group(0)
            .spawn()
            .expect("spawn sh");
        let pgid = child.id().expect("child id");
        let inner = test_inner(child, pgid);

        let shutdown = tokio::spawn(async move {
            shutdown_all_agents(Duration::from_millis(50)).await;
        });
        // The exit path can only be parked on the gate: its snapshot must not run yet.
        tokio::time::sleep(Duration::from_millis(200)).await;
        assert!(
            !shutdown.is_finished(),
            "shutdown_all_agents must wait for the in-flight spawn to register"
        );

        // Registration happens inside the gate, exactly like `spawn()`.
        register_spawned_agent(&inner);
        drop(spawn_gate);
        shutdown.await.expect("shutdown task");

        let mut reclaimed = false;
        for _ in 0..250 {
            match process_state(pgid as i32) {
                None | Some('Z') => {
                    reclaimed = true;
                    break;
                }
                _ => tokio::time::sleep(Duration::from_millis(20)).await,
            }
        }
        assert!(
            reclaimed,
            "in-flight agent {pgid} survived the exit-path shutdown"
        );
    }

    #[cfg(target_os = "linux")]
    fn process_state(pid: i32) -> Option<char> {
        let stat = std::fs::read_to_string(format!("/proc/{pid}/stat")).ok()?;
        // Field 3 is the state; `comm` (field 2) may contain spaces and parentheses, so parse
        // past its last `)`.
        let rest = stat.get(stat.rfind(')')? + 1..)?;
        rest.split_whitespace().next()?.chars().next()
    }

    /// End-to-end transport test against the real installed agent. Manual run:
    ///   ZCODE_TEST_AGENT=1 ZCODE_AGENT_ENTRY=... ZCODE_AGENT_NODE=... \
    ///   ZCODE_TEST_HOME=/tmp/zcode-host-home ZCODE_TEST_WORKSPACE=/tmp/zcode-host-ws \
    ///   cargo test host_stdio_streams_reply -- --ignored --nocapture
    #[tokio::test(flavor = "multi_thread", worker_threads = 4)]
    #[ignore]
    async fn host_stdio_streams_reply() {
        if std::env::var("ZCODE_TEST_AGENT").ok().as_deref() != Some("1") {
            eprintln!("set ZCODE_TEST_AGENT=1 to run the real-agent test");
            return;
        }
        // `shutdown_all_agents` in the other tests would reclaim this real agent mid-run.
        let _test_lock = serial_test_lock().await;
        let _reset_flag = ShutdownFlagGuard::new();
        let home =
            std::env::var("ZCODE_TEST_HOME").unwrap_or_else(|_| "/tmp/zcode-host-home".into());
        let workspace =
            std::env::var("ZCODE_TEST_WORKSPACE").unwrap_or_else(|_| "/tmp/zcode-host-ws".into());
        let workspace = PathBuf::from(workspace);
        std::fs::create_dir_all(&workspace).unwrap();
        let mut cfg = AgentConfig::discover(Path::new(&home), workspace.clone())
            .expect("agent discovery (set ZCODE_AGENT_ENTRY/ZCODE_AGENT_NODE)");
        cfg.home = Some(PathBuf::from(&home));
        cfg.cwd = workspace.clone();
        let agent = spawn(cfg).await.expect("agent spawn");
        let mut rx = agent.subscribe();
        let sid = format!("sess_rusttest_{}", now_ms());
        let create = agent
            .command(&json!({
                "commandId": format!("rt-create-{}", now_ms()),
                "sessionId": J::Null,
                "type": "createSession",
                "payload": {"workspaceId": workspace.to_string_lossy(), "sessionId": sid},
                "issuedAt": now_ms(),
            }))
            .await
            .expect("createSession");
        assert_eq!(create["status"], "accepted", "create ack: {create}");
        let sid = create["result"]["sessionId"]
            .as_str()
            .expect("sessionId")
            .to_string();
        agent
            .conversation_subscribe(&format!("conversation/{sid}"), None)
            .await
            .expect("subscribe");
        let send = agent
            .command(&json!({
                "commandId": format!("rt-send-{}", now_ms()),
                "sessionId": sid,
                "type": "sendText",
                "payload": {"text": "用三个字回答：你好吗"},
                "issuedAt": now_ms(),
            }))
            .await
            .expect("sendText");
        assert_eq!(send["status"], "accepted", "send ack: {send}");

        let mut assistant_text = String::new();
        let deadline = tokio::time::Instant::now() + Duration::from_secs(90);
        while tokio::time::Instant::now() < deadline {
            let msg = match tokio::time::timeout_at(deadline, rx.recv()).await {
                Ok(Ok(m)) => m,
                _ => break,
            };
            if msg.get("method").and_then(|v| v.as_str()) != Some("v4/conversation/frame") {
                continue;
            }
            let params = msg.get("params").cloned().unwrap_or(J::Null);
            if !params
                .get("topic")
                .and_then(|v| v.as_str())
                .map(|t| t == format!("conversation/{sid}"))
                .unwrap_or(false)
            {
                continue;
            }
            let text = params.to_string();
            if text.contains("assistantText") {
                assistant_text.push_str(&text);
            }
            if text.contains("turn.completed") || text.contains("\"phase\":\"completedSuccess\"") {
                break;
            }
        }
        println!(
            "[rust host test] session={sid} capturedAssistantBytes={}",
            assistant_text.len()
        );
        assert!(
            !assistant_text.is_empty(),
            "no assistantText row arrived through the Rust stdio transport"
        );
        let _ = agent
            .request("session/close", json!({"sessionId": sid}))
            .await;
    }

    #[test]
    fn bundled_agent_prefers_agent_subdirectory() {
        let dir = std::env::temp_dir().join(format!(
            "zcode-bundled-agent-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        std::fs::create_dir_all(dir.join("agent")).unwrap();
        let name = if cfg!(windows) {
            "zcode-agent.exe"
        } else {
            "zcode-agent"
        };
        let path = dir.join("agent").join(name);
        std::fs::write(&path, b"").unwrap();
        assert_eq!(bundled_agent_in(&dir), Some(path.clone()));
        std::fs::remove_file(&path).unwrap();
        assert_eq!(bundled_agent_in(&dir), None);
        let _ = std::fs::remove_dir_all(dir);
    }
}
