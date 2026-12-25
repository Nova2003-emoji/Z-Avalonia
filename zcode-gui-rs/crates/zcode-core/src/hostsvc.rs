//! Minimal host-side services for the stdio backend.
//!
//! The official desktop window host owns the project registry, task index, settings and
//! provider/model presentation. On Windows there is no local server daemon, so the Tauri host
//! has to provide those services itself while the official agent provides sessions/conversations.
//!
//! This module is deliberately the smallest useful slice for the MVP:
//!   - settings: read/merge/write `~/.zcode/v2/setting.json`;
//!   - projects/tasks: read `~/.zcode/v2/tasks-index.sqlite` (read-only) and merge live sessions
//!     from the agent (sessions are not written back to the index yet);
//!   - model selection: projected from the deferred bootstrap session's `settings.model`.
use rusqlite::{Connection, OpenFlags};
use serde_json::{json, Map, Value as J};
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicI64, AtomicU32, AtomicU64, Ordering};
use std::sync::Mutex;
use std::time::{Duration, Instant};

use crate::pathutil::path_within;

fn now_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

/// A panic in another thread must not wedge settings/provider reads for the rest of the
/// process (the guarded values are plain JSON snapshots).
fn lock_unpoisoned<T>(mutex: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    mutex
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

// --- Cross-process file locking -------------------------------------------------------------
//
// The official host/CLI serialize read-modify-write of `setting.json` and
// `provider_config.json` with `acquireFileLock` from
// `packages/shared/src/node/atomicFileLock.ts`: the lock is the directory `<file>.lock` holding
// exactly one `owner-<token>.json` file (`pid` + `createdAt`). A stale directory is reclaimed
// only when its owner pid is dead, or when it has no owner metadata (or no owner at all) and is
// older than a short grace period. Implementing the same on-disk format is what makes the Rust
// host mutually exclusive with the official agent/CLI, not just with itself.

const LOCK_RETRY_DELAYS_MS: [u64; 5] = [25, 50, 100, 200, 400];
const LOCK_MAX_WAIT_MS: u64 = 8_000;
/// Mirrors `DEFAULT_LOCK_OWNERLESS_GRACE_MS` in atomicFileUtils.ts: a directory that has existed
/// for longer than this without a valid owner is treated as abandoned.
const LOCK_OWNERLESS_GRACE_MS: u64 = 100;
/// Owner timestamps far in the future are invalid (`MAX_LOCK_METADATA_CLOCK_SKEW_MS`).
const LOCK_MAX_METADATA_CLOCK_SKEW_MS: u64 = 5 * 60_000;

static TMP_SEQUENCE: AtomicU64 = AtomicU64::new(0);

fn system_time_ms(time: std::time::SystemTime) -> Option<u64> {
    time.duration_since(std::time::UNIX_EPOCH)
        .ok()
        .map(|d| d.as_millis() as u64)
}

fn path_with_suffix(path: &Path, suffix: &str) -> PathBuf {
    let mut os = path.as_os_str().to_os_string();
    os.push(suffix);
    PathBuf::from(os)
}

/// True when `pid` names a live process.
///
/// Linux checks `/proc` (cheap, no extra crate). Other Unix systems fall back to `kill -0`.
/// Windows opens the process with `PROCESS_QUERY_LIMITED_INFORMATION` and asks for its exit
/// code (`STILL_ACTIVE` = alive). An access-denied open still proves the process exists, so a
/// live writer owned by another user is never mistaken for a crashed one.
#[cfg(target_os = "linux")]
fn process_alive(pid: u32) -> bool {
    Path::new("/proc").join(pid.to_string()).exists()
}

#[cfg(all(unix, not(target_os = "linux")))]
fn process_alive(pid: u32) -> bool {
    std::process::Command::new("kill")
        .args(["-0", &pid.to_string()])
        .status()
        .map(|s| s.success())
        .unwrap_or(true)
}

#[cfg(windows)]
fn process_alive(pid: u32) -> bool {
    use windows_sys::Win32::Foundation::{
        CloseHandle, GetLastError, ERROR_ACCESS_DENIED, STILL_ACTIVE,
    };
    use windows_sys::Win32::System::Threading::{
        GetExitCodeProcess, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
    };

    if pid == 0 {
        return false;
    }
    let handle = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if handle.is_null() {
        // A live process we are not allowed to query still exists; anything else (invalid or
        // reused-but-gone pid) means the recorded owner is dead and the lock is reclaimable.
        return unsafe { GetLastError() } == ERROR_ACCESS_DENIED;
    }
    let mut exit_code: u32 = 0;
    let ok = unsafe { GetExitCodeProcess(handle, &mut exit_code) };
    unsafe { CloseHandle(handle) };
    ok != 0 && exit_code == STILL_ACTIVE as u32
}

fn lock_owner_files(lock_dir: &Path) -> Vec<PathBuf> {
    let Ok(entries) = fs::read_dir(lock_dir) else {
        return Vec::new();
    };
    entries
        .filter_map(|entry| entry.ok())
        .filter(|entry| {
            let name = entry.file_name();
            let name = name.to_string_lossy();
            name.starts_with("owner-") && name.ends_with(".json")
        })
        .map(|entry| entry.path())
        .collect()
}

/// Owner metadata from an `owner-*.json` file, with the same validation the official lock uses:
/// only a positive safe-integer pid counts as an owner, and implausible/future timestamps are
/// ignored. Falls back to the file mtime when `createdAt` is unusable.
fn owner_metadata(owner: &Path, observed_at: u64) -> (Option<u32>, Option<u64>) {
    let raw = fs::read_to_string(owner).unwrap_or_default();
    let parsed: Option<J> = serde_json::from_str(&raw).ok();
    let pid = parsed
        .as_ref()
        .and_then(|v| v.get("pid"))
        .and_then(J::as_u64)
        .filter(|pid| *pid > 0 && *pid <= u32::MAX as u64)
        .map(|pid| pid as u32);
    let created_at = parsed
        .as_ref()
        .and_then(|v| v.get("createdAt"))
        .and_then(J::as_u64)
        .filter(|ts| *ts <= observed_at.saturating_add(LOCK_MAX_METADATA_CLOCK_SKEW_MS))
        .or_else(|| {
            fs::metadata(owner)
                .ok()
                .and_then(|meta| meta.modified().ok())
                .and_then(system_time_ms)
                .filter(|ts| *ts <= observed_at.saturating_add(LOCK_MAX_METADATA_CLOCK_SKEW_MS))
        });
    (pid, created_at)
}

fn owner_reclaimable(owner: &Path, observed_at: u64) -> bool {
    let (pid, created_at) = owner_metadata(owner, observed_at);
    if let Some(pid) = pid {
        return !process_alive(pid);
    }
    if let Some(ts) = created_at {
        return observed_at.saturating_sub(ts) >= LOCK_OWNERLESS_GRACE_MS;
    }
    // Neither a usable pid nor a usable `createdAt`: fall back to the raw mtime (without the
    // future-clock filter) so an owner file whose metadata is merely unusable does not wedge
    // the lock forever. A future mtime still counts as "not old enough", because reclaiming
    // under an unknown clock could steal a live writer's lock.
    fs::metadata(owner)
        .ok()
        .and_then(|meta| meta.modified().ok())
        .and_then(system_time_ms)
        .map(|ts| observed_at.saturating_sub(ts) >= LOCK_OWNERLESS_GRACE_MS)
        .unwrap_or(false)
}

fn dir_timestamp_ms(dir: &Path) -> Option<u64> {
    fs::metadata(dir)
        .ok()
        .and_then(|meta| meta.modified().ok())
        .and_then(system_time_ms)
}

/// Whether the lock directory can be removed without stealing a live writer's lock.
fn lock_reclaimable(lock_dir: &Path, observed_at: u64) -> bool {
    let owners = lock_owner_files(lock_dir);
    if owners.is_empty() {
        return dir_timestamp_ms(lock_dir)
            .map(|ts| observed_at.saturating_sub(ts) >= LOCK_OWNERLESS_GRACE_MS)
            .unwrap_or(false);
    }
    owners
        .iter()
        .all(|owner| owner_reclaimable(owner, observed_at))
}

/// Remove a stale lock directory. Returns true only when this caller actually removed it, so
/// two waiters do not both proceed to claim ownership.
fn remove_reclaimable_lock(lock_dir: &Path, observed_at: u64) -> bool {
    match fs::metadata(lock_dir) {
        // Pre-upgrade official versions used a single JSON file as the lock; treat it the same
        // way (`pid`/`createdAt`, or the file mtime when the metadata is unusable).
        Ok(meta) if !meta.is_dir() => {
            if !owner_reclaimable(lock_dir, observed_at) {
                return false;
            }
            return fs::remove_file(lock_dir).is_ok();
        }
        Ok(_) => {}
        Err(_) => return false,
    }
    let owners = lock_owner_files(lock_dir);
    if owners.len() > 1 {
        // Corrupt multi-owner directory: leave it to timeout rather than guess ownership.
        return false;
    }
    if owners.is_empty() {
        if !lock_reclaimable(lock_dir, observed_at) {
            return false;
        }
        // A concurrent reclaimer may win; only remove when the directory is still empty.
        return fs::remove_dir(lock_dir).is_ok();
    }
    let owner = &owners[0];
    if !owner_reclaimable(owner, observed_at) {
        return false;
    }
    // Only the caller that actually deleted the owner file proceeds to rmdir. A concurrent
    // reclaimer gets NotFound and retries, avoiding a double-rmdir of a fresh lock directory.
    if fs::remove_file(owner).is_err() {
        return false;
    }
    let _ = fs::remove_dir(lock_dir);
    // Even if rmdir lost a race, the next loop iteration observes the new state.
    true
}

struct FileLock {
    dir: PathBuf,
    owner: PathBuf,
}

impl Drop for FileLock {
    fn drop(&mut self) {
        // Only remove our own uniquely named owner file; if the lock was somehow taken over the
        // directory is left intact for its new owner.
        let _ = fs::remove_file(&self.owner);
        let _ = fs::remove_dir(&self.dir);
    }
}

fn acquire_file_lock(file: &Path) -> Result<FileLock, String> {
    if let Some(parent) = file.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("lock.create-parent: {e}"))?;
    }
    let lock_dir = path_with_suffix(file, ".lock");
    let token = format!(
        "{}-{}-{}",
        std::process::id(),
        now_ms(),
        TMP_SEQUENCE.fetch_add(1, Ordering::Relaxed)
    );
    let owner = lock_dir.join(format!("owner-{token}.json"));
    let payload = json!({
        "pid": std::process::id(),
        "createdAt": now_ms(),
        "token": token,
    })
    .to_string();
    let started = Instant::now();
    let mut attempt = 0usize;
    loop {
        match fs::create_dir(&lock_dir) {
            Ok(()) => match OpenOptions::new()
                .write(true)
                .create_new(true)
                .open(&owner)
                .and_then(|mut f| f.write_all(payload.as_bytes()))
            {
                Ok(()) => {
                    let owners = lock_owner_files(&lock_dir);
                    if owners.len() == 1 && owners[0] == owner {
                        return Ok(FileLock {
                            dir: lock_dir,
                            owner,
                        });
                    }
                    // Ownership changed while we wrote the owner file; clean up and retry.
                    let _ = fs::remove_file(&owner);
                    let _ = fs::remove_dir(&lock_dir);
                }
                Err(err) if err.kind() == std::io::ErrorKind::NotFound => {
                    // A reclaimer removed the just-created directory; retry as contention.
                }
                Err(err) => {
                    let _ = fs::remove_file(&owner);
                    let _ = fs::remove_dir(&lock_dir);
                    return Err(format!("lock.create-owner: {err}"));
                }
            },
            Err(err) if err.kind() == std::io::ErrorKind::AlreadyExists => {}
            Err(err) => return Err(format!("lock.mkdir: {err}")),
        }

        let elapsed = started.elapsed().as_millis() as u64;
        if elapsed >= LOCK_MAX_WAIT_MS {
            return Err(format!(
                "lock.timeout: timed out after {elapsed}ms waiting for {}",
                lock_dir.display()
            ));
        }
        if remove_reclaimable_lock(&lock_dir, now_ms() as u64) {
            attempt = 0;
            continue;
        }
        let delay = LOCK_RETRY_DELAYS_MS[attempt.min(LOCK_RETRY_DELAYS_MS.len() - 1)];
        attempt += 1;
        let remaining = LOCK_MAX_WAIT_MS.saturating_sub(elapsed).max(1);
        std::thread::sleep(Duration::from_millis(delay.min(remaining)));
    }
}

/// Remove temp files left by writers that died between `write` and `rename`.
///
/// The official host cleans `setting.json.*.tmp` (atomicFileUtils.ts `cleanupStaleTempFiles`);
/// matching that prefix is why the temp name is not hidden. Files from a live pid are kept;
/// an old file is removed even when its pid was reused. The legacy leading-dot form written by
/// earlier builds of this host is cleaned too, since the official glob cannot see it.
fn cleanup_stale_temp_files(parent: &Path, name: &str) {
    let Ok(entries) = fs::read_dir(parent) else {
        return;
    };
    let prefix = format!("{name}.");
    let legacy_prefix = format!(".{prefix}");
    let now = now_ms() as u64;
    for entry in entries.flatten() {
        let file_name = entry.file_name();
        let file_name = file_name.to_string_lossy();
        let rest = if let Some(rest) = file_name.strip_prefix(&prefix) {
            rest
        } else if let Some(rest) = file_name.strip_prefix(&legacy_prefix) {
            rest
        } else {
            continue;
        };
        let Some(rest) = rest.strip_suffix(".tmp") else {
            continue;
        };
        let pid = match rest.split('.').next().and_then(|p| p.parse::<u32>().ok()) {
            Some(pid) => pid,
            None => continue,
        };
        let old = entry
            .metadata()
            .ok()
            .and_then(|meta| meta.modified().ok())
            .and_then(system_time_ms)
            .map(|ts| now.saturating_sub(ts) >= 60 * 60_000)
            .unwrap_or(false);
        if old || !process_alive(pid) {
            let _ = fs::remove_file(entry.path());
        }
    }
}

/// Write `path` through a uniquely named neighboring temp file and an atomic rename, with
/// 0600 permissions (these files contain plaintext API keys / user settings).
fn atomic_write_private(path: &Path, text: &str) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("write.create-parent: {e}"))?;
    }
    let parent = path.parent().unwrap_or_else(|| Path::new("."));
    let name = path
        .file_name()
        .map(|n| n.to_string_lossy().to_string())
        .unwrap_or_else(|| "file".to_string());
    cleanup_stale_temp_files(parent, &name);
    let tmp = parent.join(format!(
        "{name}.{}.{}.{}.tmp",
        std::process::id(),
        now_ms(),
        TMP_SEQUENCE.fetch_add(1, Ordering::Relaxed)
    ));

    let write = || -> std::io::Result<()> {
        let mut options = OpenOptions::new();
        options.write(true).create_new(true);
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            options.mode(0o600);
        }
        let mut file = options.open(&tmp)?;
        file.write_all(text.as_bytes())?;
        file.sync_all()?;
        drop(file);
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&tmp, fs::Permissions::from_mode(0o600))?;
        }
        // Windows antivirus/indexers may briefly hold the destination; retry those errors.
        let mut delay_ms = 50u64;
        let mut last = None;
        for attempt in 0..7 {
            match fs::rename(&tmp, path) {
                Ok(()) => return Ok(()),
                Err(err) => {
                    let retryable = matches!(err.kind(), std::io::ErrorKind::PermissionDenied)
                        || err.kind() == std::io::ErrorKind::WouldBlock;
                    last = Some(err);
                    if !retryable || attempt == 6 {
                        break;
                    }
                    std::thread::sleep(Duration::from_millis(delay_ms));
                    delay_ms = delay_ms.saturating_mul(2).min(3_200);
                }
            }
        }
        Err(last.unwrap_or_else(|| std::io::Error::other("rename failed")))
    };

    match write() {
        Ok(()) => Ok(()),
        Err(err) => {
            let _ = fs::remove_file(&tmp);
            Err(format!("write.atomic: {err}"))
        }
    }
}

fn empty_provider_config() -> J {
    json!({
        "schemaVersion": 1,
        "config": {
            "providerOrder": [],
            "providerConfigRules": {"providerRules": []},
            "modelConfigRules": {"providerModelRules": []}
        }
    })
}

/// Provider rules default to enabled; only an explicit `enabled: false` removes the provider
/// from the model picker. Provider settings still receive disabled providers via
/// `provider_settings_view` so the user can re-enable them.
fn provider_rule_enabled(rules: &Map<String, J>, provider_id: &str) -> bool {
    rules
        .get(provider_id)
        .and_then(|rule| rule.get("enabled"))
        .and_then(J::as_bool)
        .unwrap_or(true)
}

/// Model rules may store the switch either at `enabled` or `config.enabled` depending on the
/// dialog that wrote them. Missing flags mean enabled.
fn model_rule_enabled(configured: &J, provider_id: &str, model_id: &str) -> bool {
    let Some(rule) = configured
        .pointer("/config/modelConfigRules/providerModelRules")
        .and_then(J::as_array)
        .and_then(|rules| {
            rules.iter().find(|rule| {
                rule.get("providerId").and_then(J::as_str) == Some(provider_id)
                    && rule.get("modelId").and_then(J::as_str) == Some(model_id)
            })
        })
    else {
        return true;
    };
    rule.get("enabled")
        .and_then(J::as_bool)
        .or_else(|| {
            rule.get("config")
                .and_then(|config| config.get("enabled"))
                .and_then(J::as_bool)
        })
        .unwrap_or(true)
}

/// Last successfully parsed `setting.json` view plus the file identity it came from.
struct SettingsCache {
    value: J,
    /// `(mtime_ms, len)` of the file this value reflects, `None` when the file did not exist.
    stamp: Option<(u64, u64)>,
}

pub struct HostState {
    pub home: PathBuf,
    pub workspace: PathBuf,
    settings: Mutex<SettingsCache>,
    /// Whether an explicit host workspace was supplied at launch. The override is part of the
    /// base for writes (so an unrelated update cannot roll the pinned workspace back), but any
    /// workspace field the renderer writes is taken out of the override permanently.
    workspace_override: bool,
    /// Bitmask of `WORKSPACE_SETTING_KEYS` the renderer has written through `setting.update`.
    renderer_workspace_fields: AtomicU32,
    provider_write: Mutex<()>,
    /// Provider settings views are committed by revision by the renderer; an equal revision is
    /// ignored. The agent's model snapshot revision does not change when we write
    /// provider_config.json, so the host keeps its own monotonically increasing revision.
    provider_revision: AtomicI64,
}

/// Settings fields the launch workspace pins. A renderer write to one of them takes it out of
/// the override permanently (see `HostState::renderer_workspace_fields`).
const WORKSPACE_SETTING_KEYS: [&str; 3] = [
    "lastActiveWorkspace",
    "lastWorkspaceSession",
    "recentProjects",
];

fn apply_workspace_override(settings: &mut J, workspace: &Path) {
    let ws = workspace.to_string_lossy().to_string();
    settings["lastActiveWorkspace"] = json!({
        "kind": "local", "workspacePath": ws, "workspacePurpose": "project"
    });
    settings["lastWorkspaceSession"] = json!([{
        "kind": "local", "workspacePath": ws, "workspacePurpose": "project"
    }]);
    settings["recentProjects"] = json!([ws]);
}

fn apply_workspace_override_masked(settings: &mut J, workspace: &Path, skip: u32) {
    let mut overridden = settings.clone();
    apply_workspace_override(&mut overridden, workspace);
    for (index, key) in WORKSPACE_SETTING_KEYS.iter().enumerate() {
        if skip & (1 << index) != 0 {
            continue;
        }
        if let Some(value) = overridden.get(*key) {
            settings[*key] = value.clone();
        }
    }
}

/// Masks of the workspace fields set by a settings patch.
fn workspace_fields_in_patch(patch: &J) -> u32 {
    let mut mask = 0u32;
    for (index, key) in WORKSPACE_SETTING_KEYS.iter().enumerate() {
        if patch.get(*key).is_some() {
            mask |= 1 << index;
        }
    }
    mask
}

impl HostState {
    pub fn new(home: PathBuf, workspace: PathBuf) -> Self {
        let path = settings_path(&home);
        // Capture the stamp before reading: if a writer lands in between, the cache is marked
        // stale (value older than the stamp) and the next `settings()` re-reads.
        let stamp = settings_stamp(&path);
        let mut settings = load_settings(&home, &workspace);
        // An explicit host workspace (ZCODE_HOST_WORKSPACE / --workspace) is authoritative for
        // this launch: a stale lastActiveWorkspace from another machine/profile must not route
        // new drafts outside it (host-stdio verification and portable profiles). Reads and the
        // base of every write pin the workspace, except for fields the renderer has written;
        // replaying it unconditionally made `update` and the next `get` disagree and rolled
        // renderer workspace choices back on unrelated updates.
        let workspace_override = std::env::var_os("ZCODE_HOST_WORKSPACE").is_some();
        if workspace_override {
            apply_workspace_override(&mut settings, &workspace);
        }
        Self {
            home,
            workspace,
            settings: Mutex::new(SettingsCache {
                value: settings,
                stamp,
            }),
            workspace_override,
            renderer_workspace_fields: AtomicU32::new(0),
            provider_write: Mutex::new(()),
            provider_revision: AtomicI64::new(1),
        }
    }

    pub fn provider_revision(&self) -> i64 {
        self.provider_revision.load(Ordering::SeqCst)
    }

    pub fn bump_provider_revision(&self) -> i64 {
        self.provider_revision.fetch_add(1, Ordering::SeqCst) + 1
    }

    /// Current `setting.json` view (last good parse + defaults).
    ///
    /// The file is only re-read when its size/mtime changed, so per-RPC callers do not pay a
    /// read + parse + deep merge for unrelated requests. If another writer leaves the file
    /// temporarily unparsable, the last successfully parsed view is returned instead of factory
    /// defaults (the next call retries because the stamp is not adopted).
    pub fn settings(&self) -> J {
        let path = settings_path(&self.home);
        let stamp = settings_stamp(&path);
        let mut cache = lock_unpoisoned(&self.settings);
        if cache.stamp != stamp {
            match load_settings_checked(&self.home, &self.workspace) {
                Ok(mut value) => {
                    if self.workspace_override {
                        let pinned = self.renderer_workspace_fields.load(Ordering::Relaxed);
                        apply_workspace_override_masked(&mut value, &self.workspace, pinned);
                    }
                    cache.value = value;
                    cache.stamp = stamp;
                }
                Err(err) => {
                    eprintln!("[host-svc] setting.get keeps last good snapshot: {err}");
                }
            }
        }
        cache.value.clone()
    }

    /// Apply a settings patch as a locked read-merge-write transaction.
    ///
    /// The file is re-read under the official `<setting.json>.lock` directory lock, so a patch
    /// merged by this process cannot roll back fields written by the CLI/desktop since launch.
    /// An unreadable/corrupt file aborts the write (official `readJsonObjectFileForUpdate`
    /// semantics): rewriting it from defaults would silently drop every other setting. Write
    /// errors are returned instead of being dropped.
    pub fn try_update_settings(&self, patch: &J) -> Result<J, String> {
        let path = settings_path(&self.home);
        let _lock = acquire_file_lock(&path)?;
        let mut merged = load_settings_checked(&self.home, &self.workspace)
            .map_err(|e| format!("settings.unreadable: {e}"))?;
        if self.workspace_override {
            // Keep the launch workspace pinned for the fields the renderer has never written,
            // so an unrelated update does not write the stale on-disk workspace back. A field
            // the renderer patches (now or earlier) is its choice and wins.
            let pinned = self.renderer_workspace_fields.load(Ordering::Relaxed);
            apply_workspace_override_masked(&mut merged, &self.workspace, pinned);
        }
        let patched_workspace_fields = workspace_fields_in_patch(patch);
        merge_object(&mut merged, patch);
        let text = serde_json::to_string_pretty(&merged).map_err(|e| e.to_string())?;
        atomic_write_private(&path, &text)?;
        if patched_workspace_fields != 0 {
            self.renderer_workspace_fields
                .fetch_or(patched_workspace_fields, Ordering::Relaxed);
        }
        let stamp = settings_stamp(&path);
        let mut cache = lock_unpoisoned(&self.settings);
        cache.value = merged.clone();
        cache.stamp = stamp;
        Ok(merged)
    }

    /// Provider configuration rules keyed by provider id (used only for presentation).
    fn provider_rules(&self) -> Map<String, J> {
        let path = self.home.join(".zcode/v2/provider_config.json");
        let Ok(bytes) = std::fs::read(&path) else {
            return Map::new();
        };
        let Ok(v) = serde_json::from_slice::<J>(&bytes) else {
            return Map::new();
        };
        let mut out = Map::new();
        if let Some(rules) = v
            .get("config")
            .and_then(|c| c.get("providerConfigRules"))
            .and_then(|r| r.get("providerRules"))
            .and_then(|r| r.as_array())
        {
            for rule in rules {
                if let Some(id) = rule.get("providerId").and_then(|v| v.as_str()) {
                    out.insert(id.to_string(), rule.clone());
                }
            }
        }
        out
    }

    fn provider_config(&self) -> J {
        let path = self.home.join(".zcode/v2/provider_config.json");
        std::fs::read(&path)
            .ok()
            .and_then(|b| serde_json::from_slice::<J>(&b).ok())
            .filter(J::is_object)
            .unwrap_or_else(empty_provider_config)
    }

    /// Read `provider_config.json` for a write transaction. A file that exists but cannot be
    /// parsed is an error, never an empty config: writing that back would erase every provider
    /// and API key (official personal-provider repository: keep the invalid file untouched).
    fn provider_config_checked(&self) -> Result<J, String> {
        let path = self.home.join(".zcode/v2/provider_config.json");
        match std::fs::read(&path) {
            Ok(bytes) => {
                let value: J =
                    serde_json::from_slice(&bytes).map_err(|e| format!("provider.parse: {e}"))?;
                if !value.is_object() {
                    return Err("provider.parse: expected a JSON object".to_string());
                }
                Ok(value)
            }
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => Ok(empty_provider_config()),
            Err(err) => Err(format!("provider.read: {err}")),
        }
    }

    fn write_provider_config(&self, value: &J) -> Result<(), String> {
        let path = self.home.join(".zcode/v2/provider_config.json");
        let text = serde_json::to_string_pretty(value).map_err(|e| e.to_string())?;
        // The file contains plaintext API keys; `atomic_write_private` writes a neighboring
        // temp file with 0600 and renames it into place.
        atomic_write_private(&path, &text)
    }

    fn with_provider_config<T>(
        &self,
        f: impl FnOnce(&mut J) -> Result<T, String>,
    ) -> Result<T, String> {
        let _guard = self.provider_write.lock().map_err(|_| "provider.lock")?;
        let path = self.home.join(".zcode/v2/provider_config.json");
        // Same `<file>.lock` directory lock as the official provider-config repository. It must
        // cover the read as well as the write: reading outside the lock lets a concurrent
        // official writer's update be overwritten by our stale snapshot.
        let _lock = acquire_file_lock(&path)?;
        let mut value = self.provider_config_checked()?;
        let out = f(&mut value)?;
        self.write_provider_config(&value)?;
        Ok(out)
    }

    fn provider_rules_array(value: &mut J) -> Result<&mut Vec<J>, String> {
        value["config"]["providerConfigRules"]["providerRules"]
            .as_array_mut()
            .ok_or_else(|| "provider.invalid-config".to_string())
    }

    fn provider_rule<'a>(value: &'a mut J, provider_id: &str) -> Option<&'a mut J> {
        value["config"]["providerConfigRules"]["providerRules"]
            .as_array_mut()?
            .iter_mut()
            .find(|r| r.get("providerId").and_then(|v| v.as_str()) == Some(provider_id))
    }

    fn ensure_provider_order(value: &mut J, provider_id: &str) {
        let order = value["config"]["providerOrder"]
            .as_array_mut()
            .expect("providerOrder initialized");
        if !order.iter().any(|v| v.as_str() == Some(provider_id)) {
            order.push(json!(provider_id));
        }
    }

    /// Full provider-settings view: model-selection view plus every configured provider rule,
    /// including providers with zero currently-available models (e.g. just created).
    pub fn provider_settings_view(&self, model: &J) -> J {
        let mut view = self.model_view_inner(model, None, true);
        let rules = self.provider_rules();
        let configured = self.provider_config();
        let enabled_for = |id: &str| {
            rules
                .get(id)
                .and_then(|r| r.get("enabled"))
                .and_then(|v| v.as_bool())
                .unwrap_or(true)
        };
        let model_rule_config = |provider_id: &str, model_id: &str| -> Option<J> {
            configured
                .pointer("/config/modelConfigRules/providerModelRules")
                .and_then(|v| v.as_array())
                .and_then(|rules| {
                    rules.iter().find(|r| {
                        r.get("providerId").and_then(|v| v.as_str()) == Some(provider_id)
                            && r.get("modelId").and_then(|v| v.as_str()) == Some(model_id)
                    })
                })
                .and_then(|r| r.get("config"))
                .cloned()
        };
        let providers = view["providers"].as_array_mut().expect("providers array");
        for (id, rule) in &rules {
            let name = rule
                .get("providerName")
                .and_then(|v| v.as_str())
                .unwrap_or(id);
            let mut config = rule.get("config").cloned().unwrap_or_else(|| json!({}));
            // Models written by the Add/Edit model dialogs exist in provider_config.json but
            // are not in the agent's bootstrap `settings.model` snapshot until it restarts.
            // Merge them into the emitted provider so the settings page shows them immediately.
            let configured_ids = configured_model_ids(&configured, id);
            ensure_model_ids(&mut config, &configured_ids);
            if let Some(existing) = providers
                .iter_mut()
                .find(|p| p.get("providerId").and_then(|v| v.as_str()) == Some(id.as_str()))
            {
                existing["providerName"] = json!(name);
                existing["enabled"] = json!(enabled_for(id));
                if existing.get("effectiveConfig").is_none() {
                    existing["effectiveConfig"] = config.clone();
                }
                if existing.get("personalConfig").is_none() {
                    existing["personalConfig"] = config.clone();
                }
                for field in ["config", "effectiveConfig", "personalConfig"] {
                    if let Some(target) = existing.get_mut(field) {
                        ensure_model_ids(target, &configured_ids);
                    }
                }
                if let Some(models) = existing.get_mut("models").and_then(|m| m.as_array_mut()) {
                    for model_id in &configured_ids {
                        if models.iter().any(|m| {
                            m.get("modelId").and_then(|v| v.as_str()) == Some(model_id.as_str())
                        }) {
                            continue;
                        }
                        let raw = model_rule_config(id, model_id);
                        models.push(personal_model_json(
                            model_id,
                            personal_model_config(raw.as_ref()),
                        ));
                    }
                }
                continue;
            }
            let models: Vec<J> = configured_ids
                .iter()
                .map(|model_id| {
                    personal_model_json(
                        model_id,
                        personal_model_config(model_rule_config(id, model_id).as_ref()),
                    )
                })
                .collect();
            providers.push(json!({
                "providerId": id,
                "providerName": name,
                "templateId": J::Null,
                "config": config.clone(),
                "effectiveConfig": config.clone(),
                "personalConfig": config,
                "enabled": enabled_for(id),
                "executable": true,
                "issues": [],
                "mode": "personal",
                "models": models,
            }));
        }
        // Apply providerOrder for configured providers without disturbing built-ins.
        if let Some(order) = configured
            .get("config")
            .and_then(|c| c.get("providerOrder"))
            .and_then(|v| v.as_array())
        {
            let rank = |id: &str| {
                order
                    .iter()
                    .position(|v| v.as_str() == Some(id))
                    .unwrap_or(usize::MAX)
            };
            providers
                .sort_by_key(|p| rank(p.get("providerId").and_then(|v| v.as_str()).unwrap_or("")));
        }
        view
    }

    pub fn create_personal_provider(&self, provider_name: &str) -> Result<String, String> {
        let name = provider_name.trim();
        let name = if name.is_empty() {
            "New provider"
        } else {
            name
        };
        self.with_provider_config(|value| {
            let id = format!(
                "provider-{}-{}",
                now_ms(),
                stable_hash(&format!("{name}{}", now_ms()))
            );
            let rule = json!({
                "providerId": id,
                "providerName": name,
                "enabled": true,
                "config": {
                    "group": "standard-personal",
                    "access": {"type": "api-key", "apiKey": ""},
                    "api": {"type": "openai-chat-completions", "baseUrl": ""},
                    "personalModelIds": [],
                    "modelOrder": []
                }
            });
            Self::provider_rules_array(value)?.push(rule);
            Self::ensure_provider_order(value, &id);
            Ok(id)
        })
    }

    pub fn save_personal_provider_overlay(
        &self,
        provider_id: &str,
        config: &J,
        meta: &J,
    ) -> Result<(), String> {
        self.with_provider_config(|value| {
            if Self::provider_rule(value, provider_id).is_none() {
                Self::provider_rules_array(value)?.push(json!({
                    "providerId": provider_id,
                    "providerName": provider_id,
                    "enabled": true,
                    "config": {}
                }));
            }
            let rule = Self::provider_rule(value, provider_id)
                .ok_or_else(|| "provider.not-found".to_string())?;
            if let Some(name) = meta.get("providerName").and_then(|v| v.as_str()) {
                rule["providerName"] = json!(name);
            }
            if let Some(enabled) = meta.get("enabled").and_then(|v| v.as_bool()) {
                rule["enabled"] = json!(enabled);
            }
            if let Some(incoming) = config.as_object() {
                let target = rule
                    .as_object_mut()
                    .ok_or_else(|| "provider.invalid-config".to_string())?
                    .entry("config")
                    .or_insert_with(|| json!({}));
                if !target.is_object() {
                    *target = json!({});
                }
                for (k, v) in incoming {
                    target[k] = v.clone();
                }
            }
            Self::ensure_provider_order(value, provider_id);
            Ok(())
        })
    }

    pub fn delete_personal_provider(&self, provider_id: &str) -> Result<(), String> {
        self.with_provider_config(|value| {
            Self::provider_rules_array(value)?
                .retain(|r| r.get("providerId").and_then(|v| v.as_str()) != Some(provider_id));
            if let Some(order) = value["config"]["providerOrder"].as_array_mut() {
                order.retain(|v| v.as_str() != Some(provider_id));
            }
            if let Some(rules) =
                value["config"]["modelConfigRules"]["providerModelRules"].as_array_mut()
            {
                rules.retain(|r| r.get("providerId").and_then(|v| v.as_str()) != Some(provider_id));
            }
            Ok(())
        })
    }

    pub fn reorder_personal_providers(&self, ids: &[String]) -> Result<(), String> {
        self.with_provider_config(|value| {
            let order = value["config"]["providerOrder"]
                .as_array_mut()
                .ok_or_else(|| "provider.invalid-config".to_string())?;
            let mut next: Vec<String> = ids.to_vec();
            for existing in order.iter().filter_map(|v| v.as_str()) {
                if !next.iter().any(|id| id == existing) {
                    next.push(existing.to_string());
                }
            }
            *order = next.into_iter().map(J::String).collect();
            Ok(())
        })
    }

    fn upsert_model_rule(
        value: &mut J,
        provider_id: &str,
        model_id: &str,
        personal_config: Option<&J>,
        use_recommended: Option<bool>,
        enabled: Option<bool>,
    ) -> Result<(), String> {
        // The agent's personal model rule schema only accepts
        // {providerId, modelId, config}. Writing host-only keys such as top-level
        // `enabled`/`useRecommendedConfig` makes it reject the whole personal config, which
        // silently removes the provider from the runtime registry. Keep `enabled` inside
        // `config` and materialize recommended defaults instead of persisting the flag.
        let normalize = |base: Option<&J>| -> J {
            let mut config = base.cloned().unwrap_or_else(|| json!({}));
            if !config.is_object() {
                config = json!({});
            }
            if use_recommended == Some(true) {
                config = personal_model_config(Some(&config));
            }
            if let Some(v) = enabled {
                config["enabled"] = json!(v);
            }
            config
        };
        let rules = value["config"]["modelConfigRules"]["providerModelRules"]
            .as_array_mut()
            .ok_or_else(|| "provider.invalid-config".to_string())?;
        if let Some(existing) = rules.iter_mut().find(|r| {
            r.get("providerId").and_then(|v| v.as_str()) == Some(provider_id)
                && r.get("modelId").and_then(|v| v.as_str()) == Some(model_id)
        }) {
            if let Some(obj) = existing.as_object_mut() {
                obj.remove("enabled");
                obj.remove("useRecommendedConfig");
            }
            if personal_config.is_some() || use_recommended == Some(true) || enabled.is_some() {
                let base = personal_config.or_else(|| existing.get("config"));
                existing["config"] = normalize(base);
            }
            return Ok(());
        }
        let mut entry = json!({
            "providerId": provider_id,
            "modelId": model_id,
            "config": normalize(personal_config),
        });
        if !entry["config"].is_object() {
            entry["config"] = json!({});
        }
        rules.push(entry);
        Ok(())
    }

    fn set_model_ids(value: &mut J, provider_id: &str, ids: &[String]) -> Result<(), String> {
        let rule = Self::provider_rule(value, provider_id)
            .ok_or_else(|| "provider.not-found".to_string())?;
        let config = rule
            .as_object_mut()
            .ok_or_else(|| "provider.invalid-config".to_string())?
            .entry("config")
            .or_insert_with(|| json!({}));
        config["personalModelIds"] = json!(ids);
        config["modelOrder"] = json!(ids);
        Ok(())
    }

    fn provider_model_ids(value: &J, provider_id: &str) -> Vec<String> {
        value["config"]["providerConfigRules"]["providerRules"]
            .as_array()
            .and_then(|rules| {
                rules
                    .iter()
                    .find(|r| r.get("providerId").and_then(|v| v.as_str()) == Some(provider_id))
            })
            .and_then(|r| r.get("config"))
            .and_then(|c| c.get("modelOrder"))
            .and_then(|v| v.as_array())
            .map(|ids| {
                ids.iter()
                    .filter_map(|v| v.as_str().map(String::from))
                    .collect()
            })
            .unwrap_or_default()
    }

    pub fn add_personal_model(
        &self,
        provider_id: &str,
        model_id: &str,
        personal_config: Option<&J>,
        use_recommended: Option<bool>,
    ) -> Result<(), String> {
        self.with_provider_config(|value| {
            let mut ids = Self::provider_model_ids(value, provider_id);
            if !ids.iter().any(|id| id == model_id) {
                ids.push(model_id.to_string());
            }
            Self::upsert_model_rule(
                value,
                provider_id,
                model_id,
                personal_config,
                use_recommended,
                Some(true),
            )?;
            Self::set_model_ids(value, provider_id, &ids)
        })
    }

    pub fn rename_personal_model(
        &self,
        provider_id: &str,
        old_id: &str,
        new_id: &str,
        personal_config: Option<&J>,
    ) -> Result<(), String> {
        self.with_provider_config(|value| {
            if let Some(rules) =
                value["config"]["modelConfigRules"]["providerModelRules"].as_array_mut()
            {
                for r in rules.iter_mut() {
                    if r.get("providerId").and_then(|v| v.as_str()) == Some(provider_id)
                        && r.get("modelId").and_then(|v| v.as_str()) == Some(old_id)
                    {
                        r["modelId"] = json!(new_id);
                    }
                }
            }
            let mut ids = Self::provider_model_ids(value, provider_id);
            for id in &mut ids {
                if id == old_id {
                    *id = new_id.to_string();
                }
            }
            Self::upsert_model_rule(
                value,
                provider_id,
                new_id,
                personal_config,
                None,
                Some(true),
            )?;
            Self::set_model_ids(value, provider_id, &ids)
        })
    }

    pub fn delete_personal_model(&self, provider_id: &str, model_id: &str) -> Result<(), String> {
        self.with_provider_config(|value| {
            if let Some(rules) =
                value["config"]["modelConfigRules"]["providerModelRules"].as_array_mut()
            {
                rules.retain(|r| {
                    !(r.get("providerId").and_then(|v| v.as_str()) == Some(provider_id)
                        && r.get("modelId").and_then(|v| v.as_str()) == Some(model_id))
                });
            }
            let ids: Vec<String> = Self::provider_model_ids(value, provider_id)
                .into_iter()
                .filter(|id| id != model_id)
                .collect();
            Self::set_model_ids(value, provider_id, &ids)
        })
    }

    pub fn set_personal_model_enabled(
        &self,
        provider_id: &str,
        model_id: &str,
        enabled: bool,
    ) -> Result<(), String> {
        self.with_provider_config(|value| {
            Self::upsert_model_rule(value, provider_id, model_id, None, None, Some(enabled))
        })
    }

    pub fn save_personal_model_draft(
        &self,
        provider_id: &str,
        original_id: &str,
        next_id: &str,
        personal_config: &J,
        use_recommended: Option<bool>,
    ) -> Result<(), String> {
        self.with_provider_config(|value| {
            let mut ids = Self::provider_model_ids(value, provider_id);
            let mut changed = false;
            for id in &mut ids {
                if id == original_id {
                    *id = next_id.to_string();
                    changed = true;
                }
            }
            if !changed && !ids.iter().any(|id| id == next_id) {
                ids.push(next_id.to_string());
            }
            Self::upsert_model_rule(
                value,
                provider_id,
                next_id,
                Some(personal_config),
                use_recommended,
                Some(true),
            )?;
            if original_id != next_id {
                if let Some(rules) =
                    value["config"]["modelConfigRules"]["providerModelRules"].as_array_mut()
                {
                    rules.retain(|r| {
                        !(r.get("providerId").and_then(|v| v.as_str()) == Some(provider_id)
                            && r.get("modelId").and_then(|v| v.as_str()) == Some(original_id))
                    });
                }
            }
            Self::set_model_ids(value, provider_id, &ids)
        })
    }

    pub fn reorder_personal_models(&self, provider_id: &str, ids: &[String]) -> Result<(), String> {
        self.with_provider_config(|value| Self::set_model_ids(value, provider_id, ids))
    }

    /// Renderer-facing `model-selection.getView`. `model` is `settings.model` captured from the
    /// deferred bootstrap session in `agent.rs`.
    pub fn model_view(&self, model: &J, requested: Option<&J>) -> J {
        self.model_view_inner(model, requested, false)
    }

    /// `include_disabled` is used by provider settings: it must still show disabled providers
    /// and their models so the user can re-enable them. The composer catalog (`model_view`)
    /// stays filtered.
    fn model_view_inner(&self, model: &J, requested: Option<&J>, include_disabled: bool) -> J {
        let available = model
            .get("available")
            .and_then(|a| a.as_array())
            .cloned()
            .unwrap_or_default();
        let rules = self.provider_rules();
        let configured = self.provider_config();
        let model_rule_config = |provider_id: &str, model_id: &str| -> Option<J> {
            configured
                .pointer("/config/modelConfigRules/providerModelRules")
                .and_then(|v| v.as_array())
                .and_then(|rules| {
                    rules.iter().find(|r| {
                        r.get("providerId").and_then(|v| v.as_str()) == Some(provider_id)
                            && r.get("modelId").and_then(|v| v.as_str()) == Some(model_id)
                    })
                })
                .and_then(|r| r.get("config"))
                .cloned()
        };

        // Composer entries need both switches on. Provider settings (`include_disabled`) keeps
        // disabled providers/models so they can be re-enabled.
        let selectable = |item: &J| -> bool {
            if include_disabled {
                return true;
            }
            let Some(r) = item.get("ref") else {
                return false;
            };
            let Some(pid) = r.get("providerId").and_then(|v| v.as_str()) else {
                return false;
            };
            let mid = r.get("modelId").and_then(|v| v.as_str()).unwrap_or("");
            provider_rule_enabled(&rules, pid) && model_rule_enabled(&configured, pid, mid)
        };

        let mut providers: Vec<J> = Vec::new();
        let mut provider_index: std::collections::HashMap<String, usize> =
            std::collections::HashMap::new();
        for item in &available {
            let Some(r) = item.get("ref") else { continue };
            let Some(pid) = r.get("providerId").and_then(|v| v.as_str()) else {
                continue;
            };
            let mid = r.get("modelId").and_then(|v| v.as_str()).unwrap_or("");
            // The composer omits disabled providers entirely (an empty group still renders);
            // provider settings keeps them so the user can turn them back on.
            if !include_disabled && !provider_rule_enabled(&rules, pid) {
                continue;
            }
            let idx = *provider_index.entry(pid.to_string()).or_insert_with(|| {
                let rule = rules.get(pid);
                let provider_name = rule
                    .and_then(|r| r.get("providerName"))
                    .and_then(|v| v.as_str())
                    .or_else(|| item.get("providerLabel").and_then(|v| v.as_str()))
                    .unwrap_or(pid);
                // Provider settings builds the model list from config.modelOrder and indexes the
                // provider.models array by position. A configured model that the agent did not
                // expose (disabled / unavailable) would make that lookup undefined and crash the
                // section, so keep modelOrder/personalModelIds aligned with the models we emit.
                let available_ids: Vec<String> = available
                    .iter()
                    .filter(|m| {
                        m.get("ref")
                            .and_then(|r| r.get("providerId"))
                            .and_then(|v| v.as_str())
                            == Some(pid)
                    })
                    .filter_map(|m| {
                        m.get("ref")
                            .and_then(|r| r.get("modelId"))
                            .and_then(|v| v.as_str())
                            .map(String::from)
                    })
                    .collect();
                let mut config = rule
                    .and_then(|r| r.get("config"))
                    .cloned()
                    .unwrap_or_else(|| {
                        json!({
                            "group": "standard-personal",
                            "access": {"type": "api-key", "apiKey": ""},
                            "api": {"type": "openai-chat-completions", "baseUrl": ""},
                            "personalModelIds": available_ids.clone(),
                            "modelOrder": available_ids.clone(),
                        })
                    });
                for key in ["modelOrder", "personalModelIds"] {
                    let mut ordered: Vec<String> = config
                        .get(key)
                        .and_then(|v| v.as_array())
                        .map(|a| {
                            a.iter()
                                .filter_map(|v| v.as_str())
                                .filter(|id| available_ids.iter().any(|a| a == id))
                                .map(String::from)
                                .collect()
                        })
                        .unwrap_or_default();
                    for id in &available_ids {
                        if !ordered.iter().any(|x| x == id) {
                            ordered.push(id.clone());
                        }
                    }
                    config[key] = J::Array(ordered.into_iter().map(J::String).collect());
                }
                // Keep configured model IDs (including ones the agent has not exposed yet) so the
                // settings page can index provider.models by position without undefined entries.
                ensure_model_ids(&mut config, &configured_model_ids(&configured, pid));
                providers.push(json!({
                    "providerId": pid,
                    "providerName": provider_name,
                    "templateId": J::Null,
                    "config": config.clone(),
                    // Canonical provider-settings view fields. The renderer's K3n() maps
                    // effectiveConfig -> config for the provider and each model.
                    "effectiveConfig": config.clone(),
                    "personalConfig": config,
                    "enabled": provider_rule_enabled(&rules, pid),
                    "executable": true,
                    "issues": [],
                    "mode": "personal",
                    "models": [],
                }));
                providers.len() - 1
            });

            if !selectable(item) {
                continue;
            }

            let context_window = item
                .get("contextWindow")
                .and_then(|v| v.as_i64())
                .unwrap_or(200_000);
            let max_output = item.get("maxOutputTokens").and_then(|v| v.as_i64());
            let reasoning_values: Vec<J> = item
                .get("reasoning")
                .and_then(|r| r.get("levels"))
                .and_then(|l| l.as_array())
                .map(|levels| {
                    levels
                        .iter()
                        .filter_map(|l| {
                            l.get("value")
                                .cloned()
                                .or_else(|| l.as_str().map(|s| J::String(s.into())))
                        })
                        .collect()
                })
                .unwrap_or_else(|| vec![json!("low"), json!("high"), json!("max")]);
            let input_format = item
                .get("properties")
                .and_then(|p| p.get("inputFormat"))
                .cloned()
                .unwrap_or_else(|| {
                    json!({
                        "supportsText": true, "supportsImage": true,
                        "supportsVideo": false, "supportsAudio": false, "supportsPdf": false
                    })
                });
            let output_format = item
                .get("properties")
                .and_then(|p| p.get("outputFormat"))
                .cloned()
                .unwrap_or_else(|| json!({"supportsText": true}));
            let mut option_specs = json!({
                "reasoningLevel": { "values": reasoning_values },
            });
            if let Some(max) = max_output {
                option_specs["maxOutputTokens"] = json!({"max": max});
            }
            let model_config = json!({
                "enabled": true,
                "properties": {
                    "requiresMfjsToolSchema": false,
                    "contextWindow": context_window,
                    "inputFormat": input_format,
                    "outputFormat": output_format,
                    "supportsToolCall": true,
                    "supportsJsonSchemaOutput": true,
                    "supportsNativeWebSearch": false,
                    "supportsMidConversationSystem": true,
                },
                "optionSpecs": option_specs,
            });
            if let Some(models) = providers[idx]
                .get_mut("models")
                .and_then(|m| m.as_array_mut())
            {
                models.push(json!({
                    "modelId": mid,
                    "kind": "personal",
                    "builtin": false,
                    // Canonical names consumed by provider settings (K3n maps these into
                    // inheritedConfig/personalConfig/config); keep the local aliases too for
                    // model-selection consumers.
                    "effectiveBuiltinConfig": J::Null,
                    "personalExactConfig": model_config.clone(),
                    "effectiveConfig": model_config.clone(),
                    "inheritedConfig": J::Null,
                    "personalConfig": model_config.clone(),
                    "useRecommendedConfig": false,
                    "config": model_config,
                    "hasPersonalConfig": true,
                    "executable": true,
                    "selectable": true,
                    "issues": [],
                }));
            }
        }

        // Personal providers/models written by the settings dialogs live in provider_config.json
        // but may be missing from the agent's bootstrap `settings.model.available` snapshot until
        // its registry refreshes. Provider settings already merges them; model selection must do
        // the same, otherwise an enabled provider can disappear from the picker after a restart.
        for (pid, rule) in &rules {
            if !include_disabled && !provider_rule_enabled(&rules, pid) {
                continue;
            }
            let ids = configured_model_ids(&configured, pid);
            if ids.is_empty() {
                continue;
            }
            let idx = *provider_index.entry(pid.clone()).or_insert_with(|| {
                let provider_name = rule
                    .get("providerName")
                    .and_then(|v| v.as_str())
                    .unwrap_or(pid);
                let mut config = rule.get("config").cloned().unwrap_or_else(|| json!({}));
                ensure_model_ids(&mut config, &ids);
                providers.push(json!({
                    "providerId": pid,
                    "providerName": provider_name,
                    "templateId": J::Null,
                    "config": config.clone(),
                    "effectiveConfig": config.clone(),
                    "personalConfig": config,
                    "enabled": provider_rule_enabled(&rules, pid),
                    "executable": true,
                    "issues": [],
                    "mode": "personal",
                    "models": [],
                }));
                providers.len() - 1
            });
            if let Some(models) = providers[idx]
                .get_mut("models")
                .and_then(|m| m.as_array_mut())
            {
                for mid in ids {
                    if !include_disabled && !model_rule_enabled(&configured, pid, &mid) {
                        continue;
                    }
                    if models
                        .iter()
                        .any(|m| m.get("modelId").and_then(|v| v.as_str()) == Some(mid.as_str()))
                    {
                        continue;
                    }
                    models.push(personal_model_json(
                        &mid,
                        personal_model_config(model_rule_config(pid, &mid).as_ref()),
                    ));
                }
            }
        }

        // Only providers that actually expose a selectable model belong in the picker. Keeping an
        // empty group makes the menu look like it still offers a disabled provider. Provider
        // settings keeps empty/disabled groups so the user can re-enable them.
        if !include_disabled {
            providers.retain(|provider| {
                provider
                    .get("models")
                    .and_then(|v| v.as_array())
                    .map(|models| !models.is_empty())
                    .unwrap_or(false)
            });
        }

        let current = model
            .get("current")
            .cloned()
            .filter(|v| !v.is_null())
            .or_else(|| model.get("lastUsed").cloned().filter(|v| !v.is_null()));
        let known = |sel: &J| {
            let pid = sel.get("providerId").and_then(|v| v.as_str()).unwrap_or("");
            let mid = sel.get("modelId").and_then(|v| v.as_str()).unwrap_or("");
            providers.iter().any(|provider| {
                provider.get("providerId").and_then(|v| v.as_str()) == Some(pid)
                    && provider.get("enabled").and_then(|v| v.as_bool()) != Some(false)
                    && provider
                        .get("models")
                        .and_then(|v| v.as_array())
                        .map(|models| {
                            models
                                .iter()
                                .any(|m| m.get("modelId").and_then(|v| v.as_str()) == Some(mid))
                        })
                        .unwrap_or(false)
            })
        };
        // Do not advertise a preferred selection whose provider/model was disabled: the
        // renderer resolves preferredSelection against `providers` and can throw when the
        // selected provider is absent.
        let preferred = current
            .clone()
            .filter(known)
            .or_else(|| {
                available
                    .iter()
                    .find(|item| selectable(item))
                    .and_then(|item| {
                        item.get("ref").map(|r| {
                            let mut sel = r.clone();
                            if let Some(level) = item
                                .get("reasoning")
                                .and_then(|r| r.get("defaultLevel"))
                                .and_then(|v| v.as_str())
                            {
                                sel["options"] = json!({"reasoningLevel": level});
                            }
                            sel
                        })
                    })
            })
            .or_else(|| {
                providers
                    .iter()
                    .filter(|p| p.get("enabled").and_then(|v| v.as_bool()) != Some(false))
                    .find_map(|provider| {
                        let pid = provider.get("providerId")?.as_str()?;
                        let model = provider.get("models")?.as_array()?.first()?;
                        let mid = model.get("modelId")?.as_str()?;
                        let mut sel = json!({"providerId": pid, "modelId": mid});
                        // Keep a concrete reasoning level: the composer shows "—" and some
                        // providers reject the request when the selection omits it.
                        let level = model
                            .pointer("/config/optionSpecs/reasoningLevel/values")
                            .and_then(|v| v.as_array())
                            .and_then(|values| {
                                values
                                    .iter()
                                    .rev()
                                    .find(|v| v.as_str() == Some("max"))
                                    .or_else(|| values.last())
                            })
                            .and_then(|v| v.as_str());
                        if let Some(level) = level {
                            sel["options"] = json!({"reasoningLevel": level});
                        }
                        Some(sel)
                    })
            });

        let mut out = json!({
            "revision": model.get("revision").and_then(|v| v.as_i64()).unwrap_or(1),
            "providers": providers,
        });
        if let Some(p) = preferred.as_ref() {
            out["preferredSelection"] = p.clone();
        }
        match requested {
            Some(sel) if !sel.is_null() && known(sel) => {
                out["effectiveSelection"] = sel.clone();
            }
            _ => {
                // Resolve an invalid/missing request to the first selectable model instead of
                // leaving the composer on “select a model”. The previous selection can point at a
                // provider the user just disabled, which would otherwise require a manual pick.
                match preferred.as_ref() {
                    Some(p) => out["effectiveSelection"] = p.clone(),
                    None => {
                        out["effectiveSelection"] = J::Null;
                        out["selectionIssue"] = json!("selection-missing");
                    }
                }
            }
        }
        out
    }
}

fn settings_path(home: &Path) -> PathBuf {
    home.join(".zcode/v2/setting.json")
}

/// Cheap identity of the settings file so `HostState::settings` can skip reading unchanged
/// files. `None` means the file does not exist.
fn settings_stamp(path: &Path) -> Option<(u64, u64)> {
    fs::metadata(path).ok().map(|meta| {
        let modified = meta.modified().ok().and_then(system_time_ms).unwrap_or(0);
        (modified, meta.len())
    })
}

/// Default host workspace when the user did not pass `--workspace` / `ZCODE_HOST_WORKSPACE`:
/// prefer the official desktop's last local workspace, then last recent project, then
/// `recentProjects[0]`. Never fall back to the packaged exe directory (the caller does that only
/// when no settings exist).
pub fn preferred_workspace(home: &Path) -> Option<PathBuf> {
    let bytes = std::fs::read(settings_path(home)).ok()?;
    let v: J = serde_json::from_slice(&bytes).ok()?;
    let mut candidates: Vec<String> = Vec::new();
    if let Some(ws) = v.get("lastActiveWorkspace") {
        if ws
            .get("kind")
            .and_then(|k| k.as_str())
            .map(|k| k == "local")
            .unwrap_or(true)
        {
            if let Some(p) = ws.get("workspacePath").and_then(|p| p.as_str()) {
                candidates.push(p.to_string());
            }
        }
    }
    if let Some(list) = v.get("lastWorkspaceSession").and_then(|l| l.as_array()) {
        for item in list {
            if item
                .get("kind")
                .and_then(|k| k.as_str())
                .map(|k| k == "local")
                .unwrap_or(true)
            {
                if let Some(p) = item.get("workspacePath").and_then(|p| p.as_str()) {
                    candidates.push(p.to_string());
                }
            }
        }
    }
    if let Some(list) = v.get("recentProjects").and_then(|l| l.as_array()) {
        for item in list {
            if let Some(p) = item.as_str() {
                candidates.push(p.to_string());
            }
        }
    }
    candidates
        .into_iter()
        .map(PathBuf::from)
        .find(|p| p.is_dir())
}

pub fn default_settings(workspace: &Path) -> J {
    let ws = workspace.to_string_lossy().to_string();
    json!({
        "recentProjects": [ws],
        "locale": "zh-CN",
        "localePreference": "zh-CN",
        "terminalInheritSystemProfile": true,
        "embeddedBrowserAllowInsecureCertificates": false,
        "fileTreeHtmlClickOpensBrowser": false,
        "embeddedBrowserViewportPreference": {
            "mode": "normal",
            "viewport": {"width": 393, "height": 852},
            "zoom": "fit"
        },
        "computerUseComposerEntryHidden": true,
        "taskAutoArchiveEnabled": false,
        "taskAutoArchiveResetVersion": 1,
        "taskAutoArchiveOlderThanDays": 7,
        "closeToTrayOnWindows": true,
        "closeToTrayOnWindowsMigrationInitialized": true,
        "closeToTrayLinuxMigrationInitialized": false,
        "keepAwakeWhileRunning": false,
        "mobilePushEnabled": true,
        "desktopChromiumHardwareAccelerationEnabled": true,
        "messageStreamShowReasoning": true,
        "messageStreamShowReasoningMigrationInitialized": true,
        "messageStreamShowTodos": false,
        "zcodeInteractionBehavior": "queue",
        "askUserQuestionAutoResolutionEnabled": true,
        "pluginAutoRecommendationEnabled": false,
        "modelIoFullRetentionEnabled": false,
        "enabledBuiltinAgentCliProviders": ["glm"],
        "startPlanRecommendationDismissed": false,
        "providerFamilyConnectionSelections": {
            "zai": {"kind": "individual-coding-plan"},
            "bigmodel": {"kind": "individual-coding-plan"}
        },
        "providerFamilyDomain": "bigmodel",
        "providerFamilyDomainUpdatedAt": now_ms(),
        "providerFamilyDomainMigrated": true,
        "nativeSearchEnhancementsEnabled": true,
        "toolSearchMode": "off",
        "onboardingOccupation": "other",
        "proactiveSuggestionsEnabled": false,
        "memoryEnabled": true,
        "lastWorkspaceSession": [{
            "kind": "local", "workspacePath": ws, "workspacePurpose": "project"
        }],
        "lastActiveWorkspace": {
            "kind": "local", "workspacePath": ws, "workspacePurpose": "project"
        },
        "sourceServers": [],
        "connectionProfiles": [],
        "sourceServerWorkspaceHistory": [],
        "remoteStartupAutoReconnectEnabled": true,
        "remoteBoundaryIntroAcknowledgedVersion": 1,
        "lastActiveTabIndex": 0,
        "receivePreviewUpdates": false,
        "autoDownloadAndInstallUpdates": false,
        "skippedElectronUpdateVersions": {},
        "settingsSyncFirstRunPromptHandled": true
    })
}

fn load_settings(home: &Path, workspace: &Path) -> J {
    load_settings_checked(home, workspace).unwrap_or_else(|_| default_settings(workspace))
}

/// Read `setting.json` for a write transaction. Missing file = defaults; an existing file that
/// cannot be read or parsed is an error (the caller must not rewrite it from defaults).
fn load_settings_checked(home: &Path, workspace: &Path) -> Result<J, String> {
    let mut settings = default_settings(workspace);
    match std::fs::read(settings_path(home)) {
        Ok(bytes) => {
            let file: J =
                serde_json::from_slice(&bytes).map_err(|e| format!("settings.parse: {e}"))?;
            if !file.is_object() {
                return Err("settings.parse: expected a JSON object".to_string());
            }
            merge_object(&mut settings, &file);
        }
        Err(err) if err.kind() == std::io::ErrorKind::NotFound => {}
        Err(err) => return Err(format!("settings.read: {err}")),
    }
    Ok(settings)
}

fn merge_object(base: &mut J, patch: &J) {
    let (Some(base), Some(patch)) = (base.as_object_mut(), patch.as_object()) else {
        return;
    };
    for (k, v) in patch {
        if v.is_object() && base.get(k).map(|b| b.is_object()).unwrap_or(false) {
            if let Some(b) = base.get_mut(k) {
                merge_object(b, v);
            }
        } else {
            base.insert(k.clone(), v.clone());
        }
    }
}

/// Read projects + persisted tasks from the host's tasks index (read-only).
///
/// Lenient variant for RPC projections: a missing/foreign database never blocks the UI.
/// Callers that publish a sidebar snapshot must use [`read_project_index_checked`], because an
/// empty result here is indistinguishable from "every project and task was deleted".
pub fn read_project_index(home: &Path, include_deleted: bool) -> (Vec<J>, Vec<J>) {
    read_project_index_checked(home, include_deleted).unwrap_or_else(|err| {
        eprintln!("[host-svc] tasks-index unavailable: {err}");
        (Vec::new(), Vec::new())
    })
}

/// Checked variant: `Err` when the index exists but cannot be opened/queried (locked, corrupt,
/// permissions). A missing file is a genuine empty index (`Ok`).
pub fn read_project_index_checked(
    home: &Path,
    include_deleted: bool,
) -> Result<(Vec<J>, Vec<J>), String> {
    let path = home.join(".zcode/v2/tasks-index.sqlite");
    if !path.is_file() {
        return Ok((Vec::new(), Vec::new()));
    }
    let conn = Connection::open_with_flags(&path, OpenFlags::SQLITE_OPEN_READ_ONLY)
        .map_err(|e| format!("tasks-index.open: {e}"))?;
    let mut projects = Vec::new();
    let mut project_roots: std::collections::HashMap<String, Vec<J>> =
        std::collections::HashMap::new();
    let projects_sql = if include_deleted {
        "SELECT project_id, host_id, name, name_overridden, position, pinned, deleted,
                created_at, updated_at FROM projects ORDER BY deleted, position, created_at"
    } else {
        "SELECT project_id, host_id, name, name_overridden, position, pinned, deleted,
                created_at, updated_at FROM projects WHERE deleted=0 ORDER BY position, created_at"
    };
    let mut stmt = conn
        .prepare(projects_sql)
        .map_err(|e| format!("tasks-index.projects: {e}"))?;
    let rows = stmt
        .query_map([], |r| {
            Ok(json!({
                "id": r.get::<_, String>(0)?,
                "hostId": r.get::<_, String>(1)?,
                "name": r.get::<_, String>(2)?,
                "nameOverridden": r.get::<_, i64>(3)? != 0,
                "position": r.get::<_, i64>(4)?,
                "pinned": r.get::<_, i64>(5)? != 0,
                "deleted": r.get::<_, i64>(6)? != 0,
                "createdAt": r.get::<_, i64>(7)?,
                "updatedAt": r.get::<_, i64>(8)?,
            }))
        })
        .map_err(|e| format!("tasks-index.projects: {e}"))?;
    for row in rows.flatten() {
        if let Some(id) = row.get("id").and_then(|v| v.as_str()).map(String::from) {
            project_roots.entry(id).or_default();
        }
        projects.push(row);
    }
    drop(stmt);

    let mut stmt = conn
        .prepare(
            "SELECT project_id, root_path, position, is_primary FROM project_roots
             ORDER BY project_id, position",
        )
        .map_err(|e| format!("tasks-index.roots: {e}"))?;
    let rows = stmt
        .query_map([], |r| {
            Ok((
                r.get::<_, String>(0)?,
                json!({
                    "rootPath": r.get::<_, String>(1)?,
                    "position": r.get::<_, i64>(2)?,
                    "isPrimary": r.get::<_, i64>(3)? != 0,
                }),
            ))
        })
        .map_err(|e| format!("tasks-index.roots: {e}"))?;
    for (id, root) in rows.flatten() {
        project_roots.entry(id).or_default().push(root);
    }
    drop(stmt);

    for project in &mut projects {
        if let Some(id) = project.get("id").and_then(|v| v.as_str()) {
            let roots = project_roots.remove(id).unwrap_or_default();
            let status = if roots.iter().any(|r| {
                r.get("rootPath")
                    .and_then(|p| p.as_str())
                    .map(|p| Path::new(p).is_dir())
                    .unwrap_or(false)
            }) {
                "available"
            } else {
                "missing"
            };
            project["roots"] = J::Array(roots);
            project["primaryRootStatus"] = json!(status);
        }
    }

    let mut tasks = Vec::new();
    let mut stmt = conn
        .prepare(
            "SELECT task_id, title, workspace_path, workspace_identity, task_status, provider, mode,
                created_at, updated_at, pinned, archived, project_id, host_id, title_overridden
         FROM tasks WHERE deleted=0 ORDER BY updated_at DESC LIMIT 2000",
        )
        .map_err(|e| format!("tasks-index.tasks: {e}"))?;
    let rows = stmt
        .query_map([], |r| {
            Ok(json!({
                "taskId": r.get::<_, String>(0)?,
                "title": r.get::<_, String>(1)?,
                "workspacePath": r.get::<_, String>(2)?,
                "workspaceIdentity": r.get::<_, Option<String>>(3)?,
                "status": r.get::<_, Option<String>>(4)?.unwrap_or_else(|| "idle".into()),
                "provider": r.get::<_, Option<String>>(5)?,
                "mode": r.get::<_, Option<String>>(6)?.unwrap_or_else(|| "build".into()),
                "createdAt": r.get::<_, i64>(7)?,
                "updatedAt": r.get::<_, i64>(8)?,
                "pinned": r.get::<_, i64>(9)? != 0,
                "archived": r.get::<_, i64>(10)? != 0,
                "projectId": r.get::<_, Option<String>>(11)?,
                "hostId": r.get::<_, Option<String>>(12)?.unwrap_or_else(|| "local".into()),
                "titleOverridden": r.get::<_, i64>(13)? != 0,
            }))
        })
        .map_err(|e| format!("tasks-index.tasks: {e}"))?;
    for row in rows.flatten() {
        tasks.push(normalize_task(row));
    }
    Ok((projects, tasks))
}

/// Task rows hidden by `deleteTask`, returned only for `readTree({includeDeletedTasks:true})`.
/// The renderer uses these refs as tombstones so task-group membership can be removed.
pub fn read_deleted_tasks(home: &Path) -> Vec<J> {
    let path = home.join(".zcode/v2/tasks-index.sqlite");
    if !path.is_file() {
        return Vec::new();
    }
    let Ok(conn) = Connection::open_with_flags(&path, OpenFlags::SQLITE_OPEN_READ_ONLY) else {
        return Vec::new();
    };
    let mut out = Vec::new();
    if let Ok(mut stmt) = conn.prepare(
        "SELECT task_id, workspace_path, workspace_identity, project_id, host_id, title, updated_at
         FROM tasks WHERE deleted=1 ORDER BY updated_at DESC LIMIT 2000",
    ) {
        if let Ok(rows) = stmt.query_map([], |r| {
            Ok(json!({
                "taskId": r.get::<_, String>(0)?,
                "workspacePath": r.get::<_, String>(1)?,
                "workspaceIdentity": r.get::<_, Option<String>>(2)?,
                "projectId": r.get::<_, Option<String>>(3)?,
                "hostId": r.get::<_, Option<String>>(4)?.unwrap_or_else(|| "local".into()),
                "title": r.get::<_, String>(5)?,
                "updatedAt": r.get::<_, i64>(6)?,
                "deleted": true,
            }))
        }) {
            out.extend(rows.flatten());
        }
    }
    out
}

/// Add the automation/off-peak owner ids that task-group `admit` uses to place system tasks in
/// their default groups. The CLI projection does not carry them, so resolve them from the
/// desktop-owned tables (cron automations and their run receipts).
pub fn apply_task_group_system_links(tasks: &mut [J], home: &Path) {
    let path = home.join(".zcode/v2/tasks-index.sqlite");
    if !path.is_file() {
        return;
    }
    let Ok(conn) = Connection::open_with_flags(&path, OpenFlags::SQLITE_OPEN_READ_ONLY) else {
        return;
    };
    let mut cron: std::collections::HashMap<String, String> = std::collections::HashMap::new();
    if let Ok(mut stmt) = conn.prepare(
        "SELECT target_task_id, automation_id FROM automations
         WHERE target_task_id IS NOT NULL AND target_task_id<>''",
    ) {
        if let Ok(rows) =
            stmt.query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))
        {
            for (task_id, automation_id) in rows.flatten() {
                cron.insert(task_id, automation_id);
            }
        }
    }
    if let Ok(mut stmt) = conn.prepare(
        "SELECT session_id, automation_id FROM automation_runs
         WHERE session_id IS NOT NULL AND session_id<>''",
    ) {
        if let Ok(rows) =
            stmt.query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))
        {
            for (task_id, automation_id) in rows.flatten() {
                cron.entry(task_id).or_insert(automation_id);
            }
        }
    }
    let mut off_peak: std::collections::HashMap<String, String> = std::collections::HashMap::new();
    if let Ok(mut stmt) = conn.prepare(
        "SELECT target_task_id, off_peak_task_id FROM off_peak_tasks
         WHERE target_task_id IS NOT NULL AND target_task_id<>''",
    ) {
        if let Ok(rows) =
            stmt.query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))
        {
            for (task_id, off_peak_id) in rows.flatten() {
                off_peak.insert(task_id, off_peak_id);
            }
        }
    }
    for task in tasks {
        let Some(task_id) = task
            .get("taskId")
            .and_then(|v| v.as_str())
            .map(String::from)
        else {
            continue;
        };
        if let Some(automation_id) = cron.get(&task_id) {
            task["cronAutomationId"] = json!(automation_id);
        }
        if let Some(off_peak_id) = off_peak.get(&task_id) {
            task["offPeakTaskId"] = json!(off_peak_id);
        }
    }
}

fn normalize_task(mut task: J) -> J {
    if task.get("traceId").is_none() {
        let id = task
            .get("taskId")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        task["traceId"] = json!(id);
    }
    if task.get("titleOverridden").is_none() {
        task["titleOverridden"] = json!(false);
    }
    task
}

/// Whether the project index has a row (active or deleted) for this exact root.
/// Used to avoid resurrecting a synthetic `host-local-*` project after the user deletes it.
pub fn any_project_for_root(home: &Path, workspace: &Path, include_deleted: bool) -> bool {
    let path = home.join(".zcode/v2/tasks-index.sqlite");
    if !path.is_file() {
        return false;
    }
    let Ok(conn) = Connection::open_with_flags(&path, OpenFlags::SQLITE_OPEN_READ_ONLY) else {
        return false;
    };
    let root = workspace.to_string_lossy();
    let sql = if include_deleted {
        "SELECT 1 FROM project_roots r JOIN projects p USING(project_id)
         WHERE r.root_path=? LIMIT 1"
    } else {
        "SELECT 1 FROM project_roots r JOIN projects p USING(project_id)
         WHERE r.root_path=? AND p.deleted=0 LIMIT 1"
    };
    conn.query_row(sql, rusqlite::params![root.as_ref()], |_| Ok(()))
        .is_ok()
}

/// Task ids soft-deleted in the index. Live agent sessions still exist for these ids, so the
/// projection must filter them out or a deleted task reappears on the next refresh.
pub fn read_deleted_task_ids(home: &Path) -> std::collections::HashSet<String> {
    let mut out = std::collections::HashSet::new();
    let path = home.join(".zcode/v2/tasks-index.sqlite");
    if !path.is_file() {
        return out;
    }
    let Ok(conn) = Connection::open_with_flags(&path, OpenFlags::SQLITE_OPEN_READ_ONLY) else {
        return out;
    };
    if let Ok(mut stmt) = conn.prepare("SELECT task_id FROM tasks WHERE deleted=1") {
        if let Ok(rows) = stmt.query_map([], |r| r.get::<_, String>(0)) {
            for id in rows.flatten() {
                out.insert(id);
            }
        }
    }
    // Permanently deleted rows are gone from `tasks`; keep filtering live sessions by the
    // identity barrier so a late CLI event cannot resurrect them.
    if let Ok(mut stmt) = conn.prepare("SELECT task_id FROM task_purge") {
        if let Ok(rows) = stmt.query_map([], |r| r.get::<_, String>(0)) {
            for id in rows.flatten() {
                out.insert(id);
            }
        }
    }
    out
}

/// Add the configured workspace as a project when the index does not cover it.
pub fn ensure_workspace_project(projects: &mut Vec<J>, workspace: &Path) {
    let ws = workspace.to_string_lossy().to_string();
    let covered = projects.iter().any(|p| {
        p.get("roots")
            .and_then(|r| r.as_array())
            .map(|roots| {
                roots
                    .iter()
                    .any(|r| r.get("rootPath").and_then(|v| v.as_str()) == Some(ws.as_str()))
            })
            .unwrap_or(false)
    });
    if covered {
        return;
    }
    let name = workspace
        .file_name()
        .and_then(|n| n.to_str())
        .filter(|n| !n.is_empty())
        .unwrap_or("workspace");
    let now = now_ms();
    projects.push(json!({
        "id": format!("host-local-{}", stable_hash(&ws)),
        "hostId": "local",
        "name": name,
        "nameOverridden": false,
        "position": projects.len(),
        "pinned": false,
        "deleted": false,
        "createdAt": now,
        "updatedAt": now,
        "roots": [{"rootPath": ws, "position": 0, "isPrimary": true}],
        "primaryRootStatus": if workspace.is_dir() { "available" } else { "missing" },
    }));
}

fn stable_hash(s: &str) -> u64 {
    use std::hash::{Hash, Hasher};
    let mut h = std::collections::hash_map::DefaultHasher::new();
    s.hash(&mut h);
    h.finish()
}

/// Merge live agent sessions (session/list) into the project tree task rows.
pub fn merge_session_tasks(tasks: &mut Vec<J>, sessions: &[J], projects: &[J]) {
    let project_for = |workspace: &str| -> Option<String> {
        projects.iter().find_map(|p| {
            let roots = p.get("roots").and_then(|r| r.as_array())?;
            roots.iter().find_map(|r| {
                if r.get("rootPath").and_then(|v| v.as_str()) == Some(workspace) {
                    p.get("id").and_then(|v| v.as_str()).map(String::from)
                } else {
                    None
                }
            })
        })
    };
    for session in sessions {
        let Some(sid) = session.get("sessionId").and_then(|v| v.as_str()) else {
            continue;
        };
        let workspace = session
            .get("workspace")
            .and_then(|w| w.get("workspacePath"))
            .and_then(|v| v.as_str())
            .unwrap_or("");
        let title = session.get("title").and_then(|v| v.as_str()).unwrap_or("");
        let status = session
            .get("status")
            .and_then(|v| v.as_str())
            .unwrap_or("idle");
        let status = match status {
            "running" => "running",
            "error" => "error",
            _ => "completed",
        };
        let created = session
            .get("createdAt")
            .and_then(|v| v.as_i64())
            .unwrap_or(0);
        let updated = session
            .get("updatedAt")
            .and_then(|v| v.as_i64())
            .unwrap_or(created);
        let mode = session
            .get("mode")
            .and_then(|v| v.as_str())
            .unwrap_or("build");
        let mut task = json!({
            "taskId": sid,
            "traceId": session.get("traceId").and_then(|v| v.as_str()).unwrap_or(sid),
            "title": title,
            "workspacePath": workspace,
            "createdAt": created,
            "updatedAt": updated,
            "mode": mode,
            "provider": J::Null,
            "status": status,
            "titleOverridden": false,
            "pinned": false,
            "archived": false,
            "projectId": project_for(workspace),
            "hostId": "local",
        });
        if let Some(identity) = session
            .get("workspace")
            .and_then(|w| w.get("workspaceIdentity"))
            .and_then(|v| v.as_str())
        {
            task["workspaceIdentity"] = json!(identity);
        }
        if let Some(existing) = tasks
            .iter_mut()
            .find(|t| t.get("taskId").and_then(|v| v.as_str()) == Some(sid))
        {
            // live session wins for status/updatedAt, index wins for membership flags and an
            // explicitly renamed title (titleOverridden) so a DB rename is not immediately lost.
            let title_overridden = existing
                .get("titleOverridden")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            for key in ["status", "updatedAt", "createdAt", "mode", "traceId"] {
                if let Some(v) = task.get(key) {
                    existing[key] = v.clone();
                }
            }
            if !title_overridden {
                if let Some(v) = task.get("title") {
                    existing["title"] = v.clone();
                }
            }
        } else {
            tasks.push(task);
        }
    }
}

/// Newer task rows carry project_id, but legacy rows often have NULL even though their
/// workspacePath is a project root. The renderer groups by projectId, so fill it from the roots.
pub fn assign_project_ids(tasks: &mut [J], projects: &[J]) {
    for task in tasks.iter_mut() {
        let needs = task
            .get("projectId")
            .map(|v| v.is_null() || v.as_str().map(|s| s.is_empty()).unwrap_or(false))
            .unwrap_or(true);
        if !needs {
            continue;
        }
        let Some(ws) = task.get("workspacePath").and_then(|v| v.as_str()) else {
            continue;
        };
        let found = projects.iter().find_map(|p| {
            let roots = p.get("roots").and_then(|r| r.as_array())?;
            roots.iter().find_map(|r| {
                let root = r.get("rootPath").and_then(|v| v.as_str())?;
                if path_within(ws, root) {
                    p.get("id").and_then(|v| v.as_str()).map(String::from)
                } else {
                    None
                }
            })
        });
        if let Some(id) = found {
            task["projectId"] = json!(id);
        }
    }
}

fn primary_root(project: &J) -> Option<(String, Vec<String>)> {
    let roots = project.get("roots")?.as_array()?;
    let primary = roots
        .iter()
        .find(|r| {
            r.get("isPrimary")
                .and_then(|v| v.as_bool())
                .unwrap_or(false)
        })
        .or_else(|| roots.first())?
        .get("rootPath")?
        .as_str()?
        .to_string();
    let additional = roots
        .iter()
        .filter_map(|r| r.get("rootPath").and_then(|v| v.as_str()))
        .filter(|p| *p != primary)
        .map(String::from)
        .collect();
    Some((primary, additional))
}

/// Canonical UUID shape `xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx` (what `crypto.randomUUID()` emits
/// and the official renderer schema validates). Kept dependency-free on purpose.
fn is_uuid(value: &str) -> bool {
    let bytes = value.as_bytes();
    if bytes.len() != 36 {
        return false;
    }
    bytes.iter().enumerate().all(|(index, byte)| match index {
        8 | 13 | 18 | 23 => *byte == b'-',
        _ => byte.is_ascii_hexdigit(),
    })
}

impl HostState {
    /// Official `projectService.prepareSession` for the local host.
    ///
    /// With a project id: return the project's primary root (plus secondary roots).
    /// Without one: create/reuse a draft conversation workspace under `~/.zcode/workspace`,
    /// matching the official host's `draft-<uuid>` naming. The renderer uses this for the
    /// "new task" flow and for resolving the conversation workspace.
    pub fn prepare_session(&self, projects: &[J], request: &J) -> Result<J, String> {
        let project_id = request
            .get("projectId")
            .and_then(|v| v.as_str())
            .filter(|s| !s.is_empty());
        let draft_id = request
            .get("draftId")
            .and_then(|v| v.as_str())
            .filter(|s| !s.is_empty());
        let reuse_draft = request
            .get("reuseDraft")
            .and_then(|v| v.as_bool())
            .unwrap_or(false);
        if (project_id.is_some() && draft_id.is_some()) || (reuse_draft && draft_id.is_none()) {
            return Err("project.invalid-draft-target".into());
        }
        // The draft id becomes a path component. The official renderer schema accepts only a
        // UUID (`z.string().uuid()` in shared validation.ts), so anything else would be a
        // renderer bug or an injection attempt: reject it before touching the filesystem.
        if let Some(id) = draft_id {
            if !is_uuid(id) {
                return Err("project.invalid-draft-id".into());
            }
        }
        if let Some(pid) = project_id {
            let project = projects
                .iter()
                .find(|p| p.get("id").and_then(|v| v.as_str()) == Some(pid))
                .ok_or_else(|| "project.not-found".to_string())?;
            let (workspace, additional) =
                primary_root(project).ok_or_else(|| "project.primary-root-missing".to_string())?;
            if !Path::new(&workspace).is_dir() {
                return Err("project.primaryRootMissing".into());
            }
            return Ok(json!({
                "projectId": pid,
                "workspacePath": workspace,
                "additionalDirectories": additional,
            }));
        }
        let name = match draft_id {
            Some(id) => format!("draft-{id}"),
            None => format!("{}-{}", now_ms(), std::process::id()),
        };
        let root = self.home.join(".zcode/workspace");
        let workspace = root.join(name);
        // Belt-and-suspenders containment: even if the validation above ever changes, the draft
        // directory must be an immediate child of the workspace root, never a normalized
        // `..`-escape (a string-prefix check is not enough for unnormalized paths).
        if workspace.parent() != Some(root.as_path()) {
            return Err("project.invalid-draft-target".into());
        }
        if reuse_draft {
            if !workspace.is_dir() {
                return Err("project.directory-required".into());
            }
        } else {
            std::fs::create_dir_all(&workspace)
                .map_err(|e| format!("project.workspace-create-failed: {e}"))?;
        }
        Ok(json!({
            "projectId": J::Null,
            "workspacePath": workspace.to_string_lossy(),
            "additionalDirectories": [],
        }))
    }

    /// Official `resolveSessionDirectories`: map a session/project back to its workspace roots.
    pub fn resolve_session_directories(&self, projects: &[J], request: &J) -> Result<J, String> {
        let project_id = request
            .get("projectId")
            .and_then(|v| v.as_str())
            .filter(|s| !s.is_empty());
        if let Some(pid) = project_id {
            let project = projects
                .iter()
                .find(|p| p.get("id").and_then(|v| v.as_str()) == Some(pid))
                .ok_or_else(|| "project.not-found".to_string())?;
            if let Some((workspace, additional)) = primary_root(project) {
                return Ok(json!({
                    "workspacePath": workspace,
                    "additionalDirectories": additional,
                }));
            }
        }
        let workspace = request
            .get("workspacePath")
            .and_then(|v| v.as_str())
            .unwrap_or_else(|| self.workspace.to_str().unwrap_or(""));
        let project = projects.iter().find(|p| {
            primary_root(p)
                .map(|(root, _)| path_within(workspace, &root))
                .unwrap_or(false)
        });
        let additional = project
            .and_then(primary_root)
            .map(|(_, additional)| additional)
            .unwrap_or_default();
        Ok(json!({
            "workspacePath": workspace,
            "additionalDirectories": additional,
        }))
    }
}

fn push_model_id(ids: &mut Vec<String>, id: &str) {
    if !id.is_empty() && !ids.iter().any(|existing| existing == id) {
        ids.push(id.to_string());
    }
}

/// All model IDs configured for a provider: order arrays first, then every model rule.
fn configured_model_ids(configured: &J, provider_id: &str) -> Vec<String> {
    let mut ids = Vec::new();
    if let Some(rule) = configured
        .pointer("/config/providerConfigRules/providerRules")
        .and_then(|v| v.as_array())
        .and_then(|rules| {
            rules
                .iter()
                .find(|r| r.get("providerId").and_then(|v| v.as_str()) == Some(provider_id))
        })
    {
        for key in ["modelOrder", "personalModelIds"] {
            if let Some(items) = rule
                .get("config")
                .and_then(|c| c.get(key))
                .and_then(|v| v.as_array())
            {
                for item in items {
                    if let Some(id) = item.as_str() {
                        push_model_id(&mut ids, id);
                    }
                }
            }
        }
    }
    if let Some(rules) = configured
        .pointer("/config/modelConfigRules/providerModelRules")
        .and_then(|v| v.as_array())
    {
        for rule in rules {
            if rule.get("providerId").and_then(|v| v.as_str()) == Some(provider_id) {
                if let Some(id) = rule.get("modelId").and_then(|v| v.as_str()) {
                    push_model_id(&mut ids, id);
                }
            }
        }
    }
    ids
}

fn ensure_model_ids(config: &mut J, ids: &[String]) {
    if !config.is_object() {
        return;
    }
    for key in ["modelOrder", "personalModelIds"] {
        if !config.get(key).map(|v| v.is_array()).unwrap_or(false) {
            config[key] = json!([]);
        }
        if let Some(items) = config[key].as_array_mut() {
            for id in ids {
                if !items.iter().any(|v| v.as_str() == Some(id.as_str())) {
                    items.push(json!(id));
                }
            }
        }
    }
}

/// Fill the model config fields the provider settings detail reads. Model rules written by the
/// UI may only contain `{enabled, properties.contextWindow}`; the rest comes from defaults.
fn personal_model_config(raw: Option<&J>) -> J {
    let raw = raw.cloned().unwrap_or_else(|| json!({}));
    let raw = if raw.is_object() { raw } else { json!({}) };
    let props = raw.get("properties").cloned().unwrap_or_else(|| json!({}));
    let mut config = raw.clone();
    if config.get("enabled").is_none() {
        config["enabled"] = json!(true);
    }
    config["properties"] = json!({
        "requiresMfjsToolSchema": props.get("requiresMfjsToolSchema").cloned().unwrap_or(json!(false)),
        "contextWindow": props.get("contextWindow").cloned().unwrap_or(json!(128000)),
        "inputFormat": props.get("inputFormat").cloned().unwrap_or_else(|| json!({
            "supportsText": true, "supportsImage": true,
            "supportsVideo": false, "supportsAudio": false, "supportsPdf": false
        })),
        "outputFormat": props.get("outputFormat").cloned().unwrap_or_else(|| json!({"supportsText": true})),
        "supportsToolCall": props.get("supportsToolCall").cloned().unwrap_or(json!(true)),
        "supportsJsonSchemaOutput": props.get("supportsJsonSchemaOutput").cloned().unwrap_or(json!(false)),
        "supportsNativeWebSearch": props.get("supportsNativeWebSearch").cloned().unwrap_or(json!(false)),
        "supportsMidConversationSystem": props.get("supportsMidConversationSystem").cloned().unwrap_or(json!(true)),
    });
    let specs = raw.get("optionSpecs").cloned().unwrap_or_else(|| json!({}));
    let mut reasoning = specs
        .get("reasoningLevel")
        .cloned()
        .unwrap_or_else(|| json!({"values": ["low", "high", "max"]}));
    if reasoning.get("map").is_none() {
        reasoning["map"] = json!("{\"reasoning_effort\": reasoningLevel}");
    }
    config["optionSpecs"] = json!({
        "reasoningLevel": reasoning,
        "maxOutputTokens": specs
            .get("maxOutputTokens")
            .cloned()
            .unwrap_or_else(|| json!({"max": 8192})),
    });
    config
}

impl HostState {
    /// Read-only provider snapshot used by the hostd `provider.*` methods.
    pub fn provider_config_read(&self) -> Result<J, String> {
        self.provider_config_checked()
    }

    /// Transactional provider-config write (official `<file>.lock` + atomic replace).
    pub fn provider_config_mutate<T>(
        &self,
        f: impl FnOnce(&mut J) -> Result<T, String>,
    ) -> Result<T, String> {
        self.with_provider_config(f)
    }

    /// Upsert one provider and its personal models. The API key is already sealed by the
    /// caller (official `zcode.cjs` reads `access.apiKey` verbatim and never calls the cipher
    /// bridge for provider configs, so `provider_config.json` must store the agent-compatible key
    /// with owner-only `0600` permissions via `atomic_write_private`). Both model-rule arrays are always
    /// materialized because the official schema requires them, and the schema forbids the same
    /// (providerId, modelId) in both, so the model goes to `providerModelRules` and a stale
    /// manual twin is removed.
    /// Official `zcode.cjs` (`provider-data-schema.ts`) only accepts three exact `api.type` enum
    /// values: `openai-chat-completions`, `anthropic-messages`, and `openai-responses`. Normalize
    /// legacy aliases like `openai-compatible` so `zcode.cjs` never drops the provider from its
    /// Provider Registry.
    pub fn normalize_provider_api_type(raw: &str) -> &'static str {
        match raw.trim().to_ascii_lowercase().as_str() {
            "anthropic" | "anthropic-messages" => "anthropic-messages",
            "openai-responses" | "responses" => "openai-responses",
            _ => "openai-chat-completions",
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn upsert_personal_provider_full(
        &self,
        provider_id: Option<&str>,
        provider_name: &str,
        enabled: bool,
        base_url: &str,
        api_type: &str,
        sealed_api_key: Option<&str>,
        clear_api_key: bool,
        models: &[J],
    ) -> Result<String, String> {
        let name = provider_name.trim();
        let name = if name.is_empty() { "New provider" } else { name };
        let id = provider_id
            .map(str::trim)
            .filter(|id| !id.is_empty())
            .map(str::to_string)
            .unwrap_or_else(|| format!("provider-{}", uuid::Uuid::new_v4().simple()));
        self.with_provider_config(|value| {
            if Self::provider_rule(value, &id).is_none() {
                Self::provider_rules_array(value)?.push(json!({
                    "providerId": id,
                    "providerName": name,
                    "enabled": enabled,
                    "config": {}
                }));
            }
            let rule = Self::provider_rule(value, &id)
                .ok_or_else(|| "provider.not-found".to_string())?;
            rule["providerName"] = json!(name);
            rule["enabled"] = json!(enabled);
            let config = rule
                .as_object_mut()
                .ok_or_else(|| "provider.invalid-config".to_string())?
                .entry("config")
                .or_insert_with(|| json!({}));
            if !config.is_object() {
                *config = json!({});
            }
            config["group"] = json!("standard-personal");

            let access = config
                .as_object_mut()
                .expect("provider config object")
                .entry("access")
                .or_insert_with(|| json!({"type": "api-key", "apiKey": ""}));
            if !access.is_object() {
                *access = json!({"type": "api-key", "apiKey": ""});
            }
            access["type"] = json!("api-key");
            if clear_api_key {
                access["apiKey"] = json!("");
            } else if let Some(sealed) = sealed_api_key.filter(|value| !value.is_empty()) {
                access["apiKey"] = json!(sealed);
            } else {
                access
                    .as_object_mut()
                    .expect("access object")
                    .entry("apiKey")
                    .or_insert_with(|| json!(""));
            }

            let api = config
                .as_object_mut()
                .expect("provider config object")
                .entry("api")
                .or_insert_with(|| json!({"type": "openai-chat-completions", "baseUrl": ""}));
            if !api.is_object() {
                *api = json!({"type": "openai-chat-completions", "baseUrl": ""});
            }
            api["type"] = json!(Self::normalize_provider_api_type(api_type));
            api["baseUrl"] = json!(base_url.trim());

            let mut ids = Self::provider_model_ids(value, &id);
            for model in models {
                let Some(model_id) = model.get("modelId").and_then(|v| v.as_str()) else {
                    continue;
                };
                if model_id.trim().is_empty() {
                    continue;
                }
                let model_id = model_id.trim().to_string();
                if !ids.iter().any(|existing| existing == &model_id) {
                    ids.push(model_id.clone());
                }
                Self::upsert_model_rule_pair(value, &id, &model_id, model)?;
            }
            if !ids.is_empty() {
                Self::set_model_ids(value, &id, &ids)?;
            }
            Self::ensure_provider_order(value, &id);
            Ok(id)
        })
    }

    /// Delete one provider from every rule list (provider rules, model rules, manual rules).
    pub fn delete_personal_provider_full(&self, provider_id: &str) -> Result<(), String> {
        self.with_provider_config(|value| {
            Self::provider_rules_array(value)?
                .retain(|r| r.get("providerId").and_then(|v| v.as_str()) != Some(provider_id));
            if let Some(order) = value["config"]["providerOrder"].as_array_mut() {
                order.retain(|v| v.as_str() != Some(provider_id));
            }
            for key in ["providerModelRules", "manualProviderModelRules"] {
                if let Some(rules) = value["config"]["modelConfigRules"][key].as_array_mut() {
                    rules.retain(|r| {
                        r.get("providerId").and_then(|v| v.as_str()) != Some(provider_id)
                    });
                }
            }
            Ok(())
        })
    }

    fn upsert_model_rule_pair(
        value: &mut J,
        provider_id: &str,
        model_id: &str,
        model: &J,
    ) -> Result<(), String> {
        let rules = value["config"]["modelConfigRules"]
            .as_object_mut()
            .ok_or_else(|| "provider.invalid-config".to_string())?;
        rules
            .entry("providerModelRules")
            .or_insert_with(|| json!([]));
        rules
            .entry("manualProviderModelRules")
            .or_insert_with(|| json!([]));
        // The official personal-config schema requires both lists to exist and rejects the same
        // (providerId, modelId) appearing in both ("同一 Provider/Model 不能同时声明智能和手动
        // 配置"), so a provider.save model is written to `providerModelRules` and any stale
        // manual twin is removed. `manualProviderModelRules` is still materialized so the agent
        // never sees a config with a missing required key.
        let manual = rules["manualProviderModelRules"]
            .as_array_mut()
            .ok_or_else(|| "provider.invalid-config".to_string())?;
        manual.retain(|rule| {
            !(rule.get("providerId").and_then(|v| v.as_str()) == Some(provider_id)
                && rule.get("modelId").and_then(|v| v.as_str()) == Some(model_id))
        });

        let list = rules["providerModelRules"]
            .as_array_mut()
            .ok_or_else(|| "provider.invalid-config".to_string())?;
        let existing = list.iter().position(|rule| {
            rule.get("providerId").and_then(|v| v.as_str()) == Some(provider_id)
                && rule.get("modelId").and_then(|v| v.as_str()) == Some(model_id)
        });
        match existing {
            Some(index) => {
                let mut config = list[index]
                    .get("config")
                    .filter(|config| config.is_object())
                    .cloned()
                    .unwrap_or_else(|| json!({}));
                merge_model_config(&mut config, model);
                list[index]["config"] = config;
                if let Some(object) = list[index].as_object_mut() {
                    object.remove("enabled");
                    object.remove("useRecommendedConfig");
                }
            }
            None => {
                let mut config = json!({});
                merge_model_config(&mut config, model);
                list.push(json!({
                    "providerId": provider_id,
                    "modelId": model_id,
                    "config": config,
                }));
            }
        }
        Ok(())
    }
}

/// Fill the official personal-model config defaults while preserving any keys the caller kept.
///
/// The agent's runtime registry rejects a model rule that only satisfies the *sparse* JSON
/// schema (it needs the executable complete config), so this goes through the same
/// `personal_model_config` normalizer as `addPersonalModel`.
fn merge_model_config(config: &mut J, model: &J) {
    let mut raw = if config.is_object() {
        config.clone()
    } else {
        json!({})
    };
    raw["enabled"] = json!(model
        .get("enabled")
        .and_then(|v| v.as_bool())
        .unwrap_or(true));
    let context_window = model
        .get("contextWindow")
        .and_then(|v| v.as_u64())
        .filter(|value| *value > 0)
        .unwrap_or(128_000);
    let properties = raw
        .as_object_mut()
        .expect("model config object")
        .entry("properties")
        .or_insert_with(|| json!({}));
    if !properties.is_object() {
        *properties = json!({});
    }
    properties
        .as_object_mut()
        .expect("model properties object")
        .entry("contextWindow")
        .or_insert_with(|| json!(context_window));
    *config = personal_model_config(Some(&raw));
}

fn personal_model_json(model_id: &str, config: J) -> J {
    json!({
        "modelId": model_id,
        "kind": "personal",
        "builtin": false,
        "effectiveBuiltinConfig": J::Null,
        "personalExactConfig": config.clone(),
        "effectiveConfig": config.clone(),
        "inheritedConfig": J::Null,
        "personalConfig": config.clone(),
        "useRecommendedConfig": true,
        "config": config,
        "hasPersonalConfig": true,
        "executable": true,
        "selectable": true,
        "issues": [],
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn assigns_project_id_from_workspace_root() {
        let projects = vec![json!({
            "id": "p1",
            "roots": [{"rootPath": "/w/proj", "position": 0, "isPrimary": true}]
        })];
        let mut tasks = vec![
            json!({"taskId": "a", "projectId": J::Null, "workspacePath": "/w/proj"}),
            json!({"taskId": "b", "projectId": J::Null, "workspacePath": "/w/proj/sub"}),
            json!({"taskId": "c", "projectId": "p2", "workspacePath": "/w/proj"}),
            json!({"taskId": "d", "projectId": J::Null, "workspacePath": "/other"}),
        ];
        assign_project_ids(&mut tasks, &projects);
        assert_eq!(tasks[0]["projectId"], "p1");
        assert_eq!(tasks[1]["projectId"], "p1");
        assert_eq!(tasks[2]["projectId"], "p2");
        assert!(tasks[3]["projectId"].is_null());
    }

    #[test]
    fn matches_project_roots_with_windows_separators() {
        let projects = vec![json!({
            "id": "p1",
            "roots": [{"rootPath": "C:\\repo\\proj", "position": 0, "isPrimary": true}]
        })];
        let mut tasks = vec![
            json!({"taskId": "a", "projectId": J::Null, "workspacePath": "C:\\repo\\proj"}),
            json!({"taskId": "b", "projectId": J::Null, "workspacePath": "C:/repo/proj/sub"}),
            json!({"taskId": "c", "projectId": J::Null, "workspacePath": "C:\\repo\\proj2"}),
        ];
        assign_project_ids(&mut tasks, &projects);
        assert_eq!(tasks[0]["projectId"], "p1");
        assert_eq!(tasks[1]["projectId"], "p1");
        assert!(tasks[2]["projectId"].is_null());
    }

    #[test]
    fn path_within_handles_trailing_separators() {
        assert!(path_within("/w/proj/sub", "/w/proj"));
        assert!(path_within("/w/proj/", "/w/proj"));
        assert!(!path_within("/w/proj2", "/w/proj"));
        assert!(path_within("D:\\repo\\proj\\sub", "D:\\repo\\proj"));
        #[cfg(windows)]
        assert!(path_within("d:/repo/proj/sub", "D:\\repo\\proj"));
    }

    #[test]
    fn prefers_last_active_local_workspace() {
        let root = std::env::temp_dir().join(format!(
            "zcode-preferred-ws-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        let home = root.join("home");
        let ws = root.join("project");
        std::fs::create_dir_all(home.join(".zcode/v2")).unwrap();
        std::fs::create_dir_all(&ws).unwrap();
        std::fs::write(
            home.join(".zcode/v2/setting.json"),
            json!({
                "lastActiveWorkspace": {"kind": "local", "workspacePath": ws.to_string_lossy()},
                "lastWorkspaceSession": [{"kind": "local", "workspacePath": "/missing"}],
                "recentProjects": ["/also-missing"]
            })
            .to_string(),
        )
        .unwrap();
        assert_eq!(preferred_workspace(&home).as_deref(), Some(ws.as_path()));
        std::fs::remove_dir_all(root).ok();
    }

    fn temp_host(tag: &str) -> (PathBuf, HostState) {
        let root = std::env::temp_dir().join(format!(
            "zcode-{tag}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        let home = root.join("home");
        let ws = root.join("workspace");
        std::fs::create_dir_all(&home).unwrap();
        std::fs::create_dir_all(&ws).unwrap();
        let host = HostState::new(home, ws);
        (root, host)
    }

    #[test]
    fn prepare_session_returns_project_primary_root() {
        let root = std::env::temp_dir().join(format!(
            "zcode-prepare-proj-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        let primary = root.join("primary");
        let extra = root.join("extra");
        std::fs::create_dir_all(&primary).unwrap();
        std::fs::create_dir_all(&extra).unwrap();
        let (_home, host) = temp_host("prepare-proj-home");
        let projects = vec![json!({
            "id": "p1",
            "roots": [
                {"rootPath": primary.to_string_lossy(), "position": 0, "isPrimary": true},
                {"rootPath": extra.to_string_lossy(), "position": 1, "isPrimary": false}
            ]
        })];
        let out = host
            .prepare_session(&projects, &json!({"projectId": "p1"}))
            .unwrap();
        assert_eq!(out["projectId"], "p1");
        assert_eq!(out["workspacePath"], primary.to_string_lossy().as_ref());
        assert_eq!(
            out["additionalDirectories"][0],
            extra.to_string_lossy().as_ref()
        );
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn prepare_session_creates_draft_workspace() {
        let (root, host) = temp_host("prepare-draft");
        let out = host
            .prepare_session(
                &[],
                &json!({"draftId": "11111111-2222-3333-4444-555555555555", "reuseDraft": false}),
            )
            .unwrap();
        let path = out["workspacePath"].as_str().unwrap();
        assert!(path.ends_with("draft-11111111-2222-3333-4444-555555555555"));
        assert!(Path::new(path).is_dir());
        assert!(out["projectId"].is_null());
        assert!(host
            .prepare_session(
                &[],
                &json!({"projectId": "p", "draftId": "x", "reuseDraft": false})
            )
            .is_err());
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn provider_config_writes_roundtrip() {
        let (root, host) = temp_host("provider-config");
        let id = host.create_personal_provider("Test Provider").unwrap();
        let value = host.provider_config();
        let rules = value["config"]["providerConfigRules"]["providerRules"]
            .as_array()
            .unwrap();
        assert!(rules.iter().any(|r| r["providerId"] == id.as_str()));
        assert!(value["config"]["providerOrder"]
            .as_array()
            .unwrap()
            .iter()
            .any(|v| v.as_str() == Some(id.as_str())));
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let mode = std::fs::metadata(host.home.join(".zcode/v2/provider_config.json"))
                .unwrap()
                .permissions()
                .mode()
                & 0o777;
            assert_eq!(mode, 0o600);
        }

        host.save_personal_provider_overlay(
            &id,
            &json!({"api": {"type": "openai-chat-completions", "baseUrl": "http://x/v1"}}),
            &json!({"providerName": "Renamed", "enabled": false}),
        )
        .unwrap();
        let value = host.provider_config();
        let rule = value["config"]["providerConfigRules"]["providerRules"]
            .as_array()
            .unwrap()
            .iter()
            .find(|r| r["providerId"] == id.as_str())
            .unwrap();
        assert_eq!(rule["providerName"], "Renamed");
        assert_eq!(rule["enabled"], false);
        assert_eq!(rule["config"]["api"]["baseUrl"], "http://x/v1");

        host.add_personal_model(
            &id,
            "m1",
            Some(&json!({"properties": {"contextWindow": 1000}})),
            Some(true),
        )
        .unwrap();
        assert!(HostState::provider_model_ids(&host.provider_config(), &id)
            .iter()
            .any(|m| m == "m1"));
        let rule = host.provider_config()["config"]["modelConfigRules"]["providerModelRules"]
            .as_array()
            .unwrap()
            .iter()
            .find(|r| r["providerId"] == id.as_str() && r["modelId"] == "m1")
            .cloned()
            .unwrap();
        // Agent schema accepts only providerId/modelId/config; `enabled` lives in config and
        // recommended defaults are materialized.
        assert!(rule.get("enabled").is_none());
        assert!(rule.get("useRecommendedConfig").is_none());
        assert_eq!(rule["config"]["enabled"], true);
        assert_eq!(rule["config"]["properties"]["contextWindow"], 1000);
        // A freshly added model is not in the agent bootstrap snapshot; the settings view must
        // still emit it with a valid optionSpecs.reasoningLevel.map.
        let view = host.provider_settings_view(&json!({"available": []}));
        let provider = view["providers"]
            .as_array()
            .unwrap()
            .iter()
            .find(|p| p["providerId"] == id.as_str())
            .unwrap();
        let model = provider["models"]
            .as_array()
            .unwrap()
            .iter()
            .find(|m| m["modelId"] == "m1")
            .expect("configured model emitted");
        assert_eq!(
            model["config"]["optionSpecs"]["reasoningLevel"]["map"],
            "{\"reasoning_effort\": reasoningLevel}"
        );
        assert!(provider["config"]["modelOrder"]
            .as_array()
            .unwrap()
            .iter()
            .any(|v| v.as_str() == Some("m1")));
        host.rename_personal_model(&id, "m1", "m2", None).unwrap();
        let ids = HostState::provider_model_ids(&host.provider_config(), &id);
        assert!(ids.iter().any(|m| m == "m2") && !ids.iter().any(|m| m == "m1"));
        host.set_personal_model_enabled(&id, "m2", false).unwrap();
        host.delete_personal_model(&id, "m2").unwrap();
        assert!(HostState::provider_model_ids(&host.provider_config(), &id).is_empty());
        host.delete_personal_provider(&id).unwrap();
        assert!(!host.provider_config()["config"]["providerOrder"]
            .as_array()
            .unwrap()
            .iter()
            .any(|v| v.as_str() == Some(id.as_str())));
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn read_tree_flags_deleted_projects_and_links_system_tasks() {
        let home = std::env::temp_dir().join(format!(
            "zcode-hostsvc-tree-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        let workspace = home.join("ws");
        std::fs::create_dir_all(&workspace).unwrap();
        let conn = crate::hostdb::open(&home).unwrap();
        conn.execute(
            "INSERT OR IGNORE INTO hosts(host_id,kind) VALUES('local','local')",
            [],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO projects(project_id,host_id,name,position,deleted,created_at,updated_at)
             VALUES('p1','local','Active',0,0,1,1),('p2','local','Removed',1,1,1,1)",
            [],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO project_roots(project_id,root_path,position,is_primary)
             VALUES('p1',?,0,1),('p2',?,0,1)",
            rusqlite::params![workspace.to_string_lossy(), workspace.to_string_lossy()],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO tasks(workspace_key,workspace_path,task_id,title,created_at,updated_at,
                deleted,host_id,project_id)
             VALUES('k',?,'t1','one',1,1,0,'local','p1'),
                   ('k',?,'t2','two',1,1,1,'local','p1'),
                   ('k',?,'t3','three',1,1,0,'local','p1')",
            rusqlite::params![
                workspace.to_string_lossy(),
                workspace.to_string_lossy(),
                workspace.to_string_lossy()
            ],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO automations(automation_id,title,cron_expr,prompt,workspace_key,
                workspace_path,target_task_id,created_at,updated_at)
             VALUES('auto1','cron','* * * * *','go','k',?,'t1',1,1)",
            rusqlite::params![workspace.to_string_lossy()],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO automation_runs(run_id,automation_id,workspace_key,session_id,
                created_at,updated_at)
             VALUES('r1','auto1','k','t3',1,1)",
            [],
        )
        .unwrap();
        drop(conn);

        let (projects, tasks) = read_project_index(&home, true);
        assert_eq!(projects.len(), 2);
        assert!(projects.iter().any(|p| p["deleted"] == true));
        assert_eq!(tasks.len(), 2);
        let deleted = read_deleted_tasks(&home);
        assert_eq!(deleted.len(), 1);
        assert_eq!(deleted[0]["taskId"], "t2");

        let mut tasks = tasks;
        apply_task_group_system_links(&mut tasks, &home);
        let by_id = |id: &str| tasks.iter().find(|t| t["taskId"] == id).unwrap();
        assert_eq!(by_id("t1")["cronAutomationId"], "auto1");
        assert_eq!(by_id("t3")["cronAutomationId"], "auto1");
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn model_view_hides_disabled_providers_and_models() {
        let (root, host) = temp_host("model-filter");
        let enabled = host.create_personal_provider("Enabled").unwrap();
        let disabled = host.create_personal_provider("Disabled").unwrap();
        host.save_personal_provider_overlay(&disabled, &json!({}), &json!({"enabled": false}))
            .unwrap();
        let model = json!({
            "available": [
                {"ref": {"providerId": enabled, "modelId": "m1"}, "providerLabel": "Enabled"},
                {"ref": {"providerId": disabled, "modelId": "m2"}, "providerLabel": "Disabled"}
            ],
            "current": {"providerId": disabled, "modelId": "m2"}
        });

        let view = host.model_view(&model, None);
        let providers = view["providers"].as_array().unwrap();
        let enabled_view = providers
            .iter()
            .find(|p| p["providerId"] == enabled.as_str())
            .expect("enabled provider present");
        assert_eq!(enabled_view["enabled"], true);
        assert_eq!(enabled_view["models"].as_array().unwrap().len(), 1);

        // Disabled providers are not part of the picker catalog at all (empty groups would still
        // render), but the preference must not point at one.
        assert!(!providers
            .iter()
            .any(|p| p["providerId"] == disabled.as_str()));
        assert!(view["preferredSelection"]["providerId"] != disabled.as_str());

        // Provider settings still needs the disabled provider so it can be re-enabled.
        let settings = host.provider_settings_view(&model);
        let disabled_view = settings["providers"]
            .as_array()
            .unwrap()
            .iter()
            .find(|p| p["providerId"] == disabled.as_str())
            .expect("disabled provider remains in settings");
        assert_eq!(disabled_view["enabled"], false);
        assert_eq!(disabled_view["models"].as_array().unwrap().len(), 1);
        assert_eq!(disabled_view["models"][0]["modelId"], "m2");

        host.set_personal_model_enabled(&enabled, "m1", false)
            .unwrap();
        let view = host.model_view(&model, None);
        assert!(view["providers"]
            .as_array()
            .unwrap()
            .iter()
            .all(|p| p["providerId"] != enabled.as_str()));
        assert!(view.get("preferredSelection").is_none_or(J::is_null));
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn model_view_merges_configured_models_missing_from_agent_snapshot() {
        let (root, host) = temp_host("model-merge");
        let configured = host.create_personal_provider("Configured").unwrap();
        host.save_personal_model_draft(
            &configured,
            "",
            "auto/model-1",
            &json!({"properties": {"contextWindow": 64000}}),
            Some(true),
        )
        .unwrap();

        // The agent's bootstrap snapshot knows nothing about this provider yet, and the only
        // provider it does know is disabled.
        host.save_personal_provider_overlay("other", &json!({}), &json!({"enabled": false}))
            .unwrap();
        let model = json!({
            "available": [
                {"ref": {"providerId": "other", "modelId": "m1"}, "providerLabel": "Other"}
            ]
        });
        let view = host.model_view(
            &model,
            Some(&json!({
                "providerId": configured,
                "modelId": "auto/model-1"
            })),
        );
        let provider = view["providers"]
            .as_array()
            .unwrap()
            .iter()
            .find(|p| p["providerId"] == configured.as_str())
            .expect("configured provider is emitted even without an agent snapshot entry");
        assert_eq!(provider["enabled"], true);
        assert_eq!(provider["models"].as_array().unwrap().len(), 1);
        assert_eq!(provider["models"][0]["modelId"], "auto/model-1");
        assert_eq!(view["effectiveSelection"]["modelId"], "auto/model-1");
        assert_eq!(
            view["preferredSelection"]["providerId"],
            configured.as_str()
        );
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn settings_reads_current_file_instead_of_startup_snapshot() {
        let (root, host) = temp_host("settings-fresh");
        let path = settings_path(&host.home);
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(
            &path,
            json!({"externalWriterMarker": "written-after-launch"}).to_string(),
        )
        .unwrap();
        assert_eq!(
            host.settings()["externalWriterMarker"],
            "written-after-launch"
        );
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn workspace_override_skips_fields_the_renderer_wrote() {
        // A field the renderer has written (mask bit 0 = lastActiveWorkspace) must not be
        // replaced by the launch pin on a later unrelated update.
        let mut settings = json!({
            "lastActiveWorkspace": {"workspacePath": "/renderer-choice"},
            "lastWorkspaceSession": [],
            "recentProjects": ["/stale"],
            "uiLocale": "en-US",
        });
        apply_workspace_override_masked(&mut settings, Path::new("/pinned"), 1);
        assert_eq!(
            settings["lastActiveWorkspace"]["workspacePath"],
            "/renderer-choice"
        );
        assert_eq!(
            settings["lastWorkspaceSession"][0]["workspacePath"],
            "/pinned"
        );
        assert_eq!(settings["recentProjects"][0], "/pinned");
        assert_eq!(settings["uiLocale"], "en-US");

        assert_eq!(
            workspace_fields_in_patch(&json!({"recentProjects": []})),
            1 << 2
        );
        assert_eq!(
            workspace_fields_in_patch(&json!({"lastWorkspaceSession": []})),
            1 << 1
        );
        assert_eq!(workspace_fields_in_patch(&json!({"uiLocale": "zh-CN"})), 0);
    }

    #[test]
    fn settings_get_keeps_last_good_snapshot_while_file_is_unreadable() {
        let (root, host) = temp_host("settings-corrupt-read");
        let path = settings_path(&host.home);
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(&path, json!({"uiLocale": "en-US"}).to_string()).unwrap();
        // Force a fresh read so the good value is cached under its stamp.
        assert_eq!(host.settings()["uiLocale"], "en-US");

        // A concurrent non-atomic writer truncates mid-write: the read must not reset to the
        // factory defaults.
        std::fs::write(&path, b"{\"uiLocale\": \"en-").unwrap();
        assert_eq!(host.settings()["uiLocale"], "en-US");
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn settings_update_refuses_to_rewrite_a_corrupt_file() {
        let (root, host) = temp_host("settings-corrupt-write");
        let path = settings_path(&host.home);
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        // Give the file a different length so a stamp-based cache cannot mask the change.
        let broken = b"{\"uiLocale\": \"en-US\", truncated";
        std::fs::write(&path, broken).unwrap();

        let err = host
            .try_update_settings(&json!({"uiLocale": "zh-CN"}))
            .expect_err("a corrupt setting.json must abort the write");
        assert!(err.contains("settings.unreadable"), "{err}");
        // The unreadable file is preserved verbatim instead of being replaced by defaults.
        assert_eq!(std::fs::read(&path).unwrap(), broken.to_vec());
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn settings_update_and_get_agree_after_write() {
        let (root, host) = temp_host("settings-consistent");
        let updated = host
            .try_update_settings(
                &json!({"lastActiveWorkspace": {"kind": "local", "workspacePath": "/tmp/x"}}),
            )
            .unwrap();
        assert_eq!(updated["lastActiveWorkspace"]["workspacePath"], "/tmp/x");
        assert_eq!(
            host.settings()["lastActiveWorkspace"]["workspacePath"],
            "/tmp/x"
        );
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn provider_config_parse_failure_aborts_instead_of_erasing() {
        let (root, host) = temp_host("provider-corrupt");
        let path = host.home.join(".zcode/v2/provider_config.json");
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        let broken = br#"{"config": {"providerOrder": ["p1"], "#;
        std::fs::write(&path, broken).unwrap();

        let err = host
            .create_personal_provider("Should Not Overwrite")
            .expect_err("invalid provider_config.json must not be rewritten");
        assert!(err.contains("provider.parse"), "{err}");
        assert_eq!(std::fs::read(&path).unwrap(), broken.to_vec());
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn atomic_write_cleans_stale_temp_files_only() {
        let (root, host) = temp_host("temp-cleanup");
        let dir = host.home.join(".zcode/v2");
        std::fs::create_dir_all(&dir).unwrap();
        let dead = dir.join(format!("setting.json.{}.1.0.tmp", u32::MAX));
        let legacy = dir.join(format!(".setting.json.{}.1.1.tmp", u32::MAX));
        let live_pid = dir.join(format!("setting.json.{}.2.2.tmp", std::process::id()));
        for path in [&dead, &legacy, &live_pid] {
            std::fs::write(path, b"{}").unwrap();
        }

        host.try_update_settings(&json!({"uiLocale": "zh-CN"}))
            .unwrap();

        assert!(!dead.exists(), "dead-pid temp file must be cleaned");
        assert!(!legacy.exists(), "legacy hidden temp file must be cleaned");
        assert!(
            live_pid.exists(),
            "a temp file owned by a live pid may be in use"
        );
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn project_index_checked_distinguishes_corrupt_from_empty() {
        let home = std::env::temp_dir().join(format!(
            "zcode-index-corrupt-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        std::fs::create_dir_all(home.join(".zcode/v2")).unwrap();
        let empty = read_project_index_checked(&home, false).unwrap();
        assert!(empty.0.is_empty() && empty.1.is_empty());

        std::fs::write(home.join(".zcode/v2/tasks-index.sqlite"), b"not a database").unwrap();
        assert!(
            read_project_index_checked(&home, false).is_err(),
            "a corrupt index must be reported instead of looking empty"
        );
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn settings_update_preserves_changes_made_by_other_writers() {
        let (root, host) = temp_host("settings-preserve");
        host.try_update_settings(&json!({"uiLocale": "en-US"}))
            .unwrap();
        let path = settings_path(&host.home);

        // Simulate the CLI/desktop writing a key after this host started.
        let mut disk: J = serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
        disk["externalWriterMarker"] = json!("cli-wrote-this");
        std::fs::write(&path, serde_json::to_string_pretty(&disk).unwrap()).unwrap();

        let out = host
            .try_update_settings(&json!({"uiLocale": "zh-CN"}))
            .unwrap();
        assert_eq!(out["externalWriterMarker"], "cli-wrote-this");
        assert_eq!(out["uiLocale"], "zh-CN");

        let disk: J = serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
        assert_eq!(disk["externalWriterMarker"], "cli-wrote-this");
        assert_eq!(disk["uiLocale"], "zh-CN");
        // The official `<setting.json>.lock` directory must be released after the write.
        assert!(!path_with_suffix(&path, ".lock").exists());
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn prepare_session_rejects_unsafe_draft_ids() {
        let (root, host) = temp_host("prepare-traversal");
        for id in [
            "../../../escape",
            "x/../../../../escape",
            "..",
            "a/b",
            "a\\b",
            "a b",
            "..\\..\\escape",
            "not-a-uuid",
        ] {
            let out = host.prepare_session(&[], &json!({"draftId": id, "reuseDraft": false}));
            assert!(out.is_err(), "unsafe draft id accepted: {id}");
        }
        // `reuseDraft` must go through the same validation.
        assert!(host
            .prepare_session(
                &[],
                &json!({"draftId": "../../../escape", "reuseDraft": true})
            )
            .is_err());
        assert!(!host.home.join(".zcode/escape").exists());
        assert!(!host.workspace.join("escape").exists());
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn draft_ids_accept_only_uuid_shape() {
        assert!(is_uuid("11111111-2222-3333-4444-555555555555"));
        assert!(is_uuid("abcdef01-2345-6789-abcd-ef0123456789"));
        assert!(!is_uuid(""));
        assert!(!is_uuid(".."));
        assert!(!is_uuid("../escape"));
        assert!(!is_uuid("11111111-2222-3333-4444-55555555555"));
        assert!(!is_uuid("11111111-2222-3333-4444-5555555555555"));
        assert!(!is_uuid("11111111_2222_3333_4444_555555555555"));
    }

    #[test]
    fn provider_config_write_releases_the_official_lock() {
        let (root, host) = temp_host("provider-lock");
        let id = host.create_personal_provider("Locked").unwrap();
        assert!(!id.is_empty());
        let path = host.home.join(".zcode/v2/provider_config.json");
        assert!(!path_with_suffix(&path, ".lock").exists());
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn provider_config_reclaims_stale_ownerless_lock() {
        let (root, host) = temp_host("provider-stale-lock");
        let path = host.home.join(".zcode/v2/provider_config.json");
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        let lock = path_with_suffix(&path, ".lock");
        std::fs::create_dir_all(&lock).unwrap();
        std::thread::sleep(Duration::from_millis(LOCK_OWNERLESS_GRACE_MS + 50));

        let id = host.create_personal_provider("After Stale Lock").unwrap();
        assert!(
            host.provider_config()["config"]["providerConfigRules"]["providerRules"]
                .as_array()
                .unwrap()
                .iter()
                .any(|rule| rule["providerId"] == id.as_str())
        );
        assert!(!lock.exists());
        std::fs::remove_dir_all(root).ok();
    }

    #[cfg(unix)]
    #[test]
    fn provider_config_reclaims_lock_whose_owner_pid_is_dead() {
        let (root, host) = temp_host("provider-dead-owner");
        let path = host.home.join(".zcode/v2/provider_config.json");
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        let lock = path_with_suffix(&path, ".lock");
        std::fs::create_dir_all(&lock).unwrap();
        // Above the usual Linux pid_max, so this process cannot be alive.
        std::fs::write(
            lock.join("owner-dead.json"),
            json!({"pid": u32::MAX, "createdAt": now_ms(), "token": "dead"}).to_string(),
        )
        .unwrap();

        let id = host.create_personal_provider("After Dead Owner").unwrap();
        assert!(!id.is_empty());
        assert!(!lock.exists());
        std::fs::remove_dir_all(root).ok();
    }

    #[cfg(unix)]
    #[test]
    fn provider_config_reclaims_legacy_single_file_lock() {
        let (root, host) = temp_host("provider-legacy-lock");
        let path = host.home.join(".zcode/v2/provider_config.json");
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        let lock = path_with_suffix(&path, ".lock");
        std::fs::write(
            &lock,
            json!({"pid": u32::MAX, "createdAt": now_ms(), "token": "legacy"}).to_string(),
        )
        .unwrap();

        let id = host.create_personal_provider("After Legacy Lock").unwrap();
        assert!(!id.is_empty());
        assert!(!lock.exists());
        std::fs::remove_dir_all(root).ok();
    }
}
