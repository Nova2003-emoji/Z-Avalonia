//! Fallback file watcher used by host mode.
//!
//! The official desktop uses Node's `fs.watch`; the Tauri host has no equivalent without
//! adding a native watcher dependency. A bounded polling snapshot is enough for the file
//! tree/preview refresh paths and keeps the build dependency-free.
//!
//! Each watcher scans a directory (optionally recursive) and reports a single changed path
//! when exactly one entry differs; batches and unknown changes are reported without a path
//! so the renderer refreshes the whole watched directory.

use crate::event::SharedSink;
use serde_json::{json, Value as J};
use std::collections::{BTreeMap, HashMap};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::{Arc, Mutex};
use std::time::UNIX_EPOCH;

const MAX_ENTRIES: usize = 20_000;
const MAX_DEPTH: usize = 8;
/// Coalesce a burst of writes/renames into one notification (the poll interval is 500ms, so
/// this only covers events that land while we are already awake).
const DEBOUNCE_MS: u64 = 120;

pub type Snapshot = BTreeMap<PathBuf, (u64, u64)>;

struct Entry {
    listener: Arc<Mutex<Option<u32>>>,
    stop: Arc<AtomicBool>,
}

/// Owns the host-mode polling watchers and the renderer listener binding for each watcher.
pub struct Manager {
    sink: SharedSink,
    watchers: Mutex<HashMap<String, Entry>>,
    seq: AtomicU32,
}

impl Manager {
    pub fn new(sink: SharedSink) -> Self {
        Self {
            sink,
            watchers: Mutex::new(HashMap::new()),
            seq: AtomicU32::new(0),
        }
    }

    pub fn watch(&self, path: &str, recursive: bool) -> Result<J, String> {
        let root = crate::pathutil::real_or(Path::new(path));
        if !root.is_dir() {
            return Err(format!("Path is not a directory: {path}"));
        }
        let id = format!("fw-{}", self.seq.fetch_add(1, Ordering::Relaxed));
        let listener: Arc<Mutex<Option<u32>>> = Arc::new(Mutex::new(None));
        let stop = Arc::new(AtomicBool::new(false));
        let sink = self.sink.clone();
        let watch_id = id.clone();
        let watch_path = root;
        let task_listener = listener.clone();
        let task_stop = stop.clone();
        // Snapshot before spawning: a write that lands right after `fs.watch` returns must not
        // be swallowed by the poller's first read.
        let initial = snapshot(&watch_path, recursive);
        tokio::spawn(async move {
            let mut before = initial;
            loop {
                tokio::time::sleep(std::time::Duration::from_millis(500)).await;
                if task_stop.load(Ordering::Relaxed) {
                    break;
                }
                let mut after = snapshot(&watch_path, recursive);
                if after == before {
                    continue;
                }
                // Debounce: a save often lands as truncate+write; re-check once so the renderer
                // sees the final contents instead of an intermediate empty file.
                tokio::time::sleep(std::time::Duration::from_millis(DEBOUNCE_MS)).await;
                if task_stop.load(Ordering::Relaxed) {
                    break;
                }
                let settled = snapshot(&watch_path, recursive);
                if settled == before {
                    continue;
                }
                after = settled;
                let changed = changed_path(&before, &after);
                let mut payload = json!({
                    "dirPath": crate::pathutil::normalize(&watch_path),
                });
                if let Some(changed) = changed {
                    payload["changedPath"] = json!(changed.clone());
                    // `fs.*` clients use the array form; the legacy watcher consumers use the
                    // single `changedPath`. Emit both so neither has to guess.
                    payload["paths"] = json!([changed]);
                } else {
                    payload["paths"] = json!([]);
                }
                if let Some(renderer_id) = *task_listener.lock().unwrap() {
                    sink.emit_legacy("file-watcher", "onDynamicChange", renderer_id, &payload);
                }
                let mut event = payload;
                event["watchId"] = json!(watch_id);
                sink.emit(zcode_rpc::events::FS_CHANGED, event);
                before = after;
            }
        });
        self.watchers
            .lock()
            .unwrap()
            .insert(id.clone(), Entry { listener, stop });
        Ok(json!({"id": id}))
    }

    pub fn unwatch(&self, id: &str) {
        if let Some(entry) = self.watchers.lock().unwrap().remove(id) {
            entry.stop.store(true, Ordering::Relaxed);
        }
    }

    /// Stop every watcher (`host.shutdown` / EOF): no polling task may outlive hostd.
    pub fn stop_all(&self) {
        let mut watchers = self.watchers.lock().unwrap();
        for entry in watchers.values() {
            entry.stop.store(true, Ordering::Relaxed);
        }
        watchers.clear();
    }

    /// Number of live watchers (tests / diagnostics).
    pub fn len(&self) -> usize {
        self.watchers.lock().unwrap().len()
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    pub fn attach(&self, id: &str, renderer_id: u32) -> bool {
        match self.watchers.lock().unwrap().get(id) {
            Some(entry) => {
                *entry.listener.lock().unwrap() = Some(renderer_id);
                true
            }
            None => false,
        }
    }

    pub fn stop_for_renderer(&self, renderer_id: u32) {
        let mut watchers = self.watchers.lock().unwrap();
        watchers.retain(|_, entry| {
            let owned = entry
                .listener
                .lock()
                .map(|listener| *listener == Some(renderer_id))
                .unwrap_or(false);
            if owned {
                entry.stop.store(true, Ordering::Relaxed);
            }
            !owned
        });
    }
}

fn entry_stamp(path: &Path) -> Option<(u64, u64)> {
    let metadata = std::fs::symlink_metadata(path).ok()?;
    let file_type = metadata.file_type();
    if file_type.is_symlink() {
        return Some((0, 0));
    }
    let modified = metadata
        .modified()
        .ok()
        .and_then(|time| time.duration_since(UNIX_EPOCH).ok())
        .map(|duration| duration.as_millis() as u64)
        .unwrap_or(0);
    let size = if metadata.is_file() {
        metadata.len()
    } else {
        0
    };
    Some((modified, size))
}

fn walk(dir: &Path, recursive: bool, depth: usize, out: &mut Snapshot) {
    if out.len() >= MAX_ENTRIES {
        return;
    }
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        if out.len() >= MAX_ENTRIES {
            return;
        }
        let path = entry.path();
        let Ok(file_type) = entry.file_type() else {
            continue;
        };
        if let Some(stamp) = entry_stamp(&path) {
            out.insert(path.clone(), stamp);
        }
        if recursive && depth < MAX_DEPTH && file_type.is_dir() && !file_type.is_symlink() {
            walk(&path, true, depth + 1, out);
        }
    }
}

pub fn snapshot(root: &Path, recursive: bool) -> Snapshot {
    let mut out = Snapshot::new();
    walk(root, recursive, 0, &mut out);
    out
}

/// Return the changed path only when a single entry was added, removed or modified. A plain
/// rename (one removed + one added path with the same size/mtime stamp) reports the new path,
/// which is what the renderer needs to refresh.
pub fn changed_path(before: &Snapshot, after: &Snapshot) -> Option<String> {
    let added: Vec<(&PathBuf, &(u64, u64))> = after
        .iter()
        .filter(|(path, stamp)| before.get(*path) != Some(stamp))
        .collect();
    let removed: Vec<(&PathBuf, &(u64, u64))> = before
        .iter()
        .filter(|(path, _)| !after.contains_key(*path))
        .collect();
    match (added.as_slice(), removed.as_slice()) {
        ([(path, _)], []) | ([], [(path, _)]) => Some(crate::pathutil::normalize(path)),
        ([(added_path, added_stamp)], [(_removed_path, removed_stamp)])
            if added_stamp == removed_stamp =>
        {
            Some(crate::pathutil::normalize(added_path))
        }
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        let path = std::env::temp_dir().join(format!(
            "zcode-watch-{tag}-{}-{}",
            std::process::id(),
            chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0)
        ));
        std::fs::create_dir_all(&path).unwrap();
        path
    }

    #[test]
    fn snapshot_detects_single_file_change() {
        let dir = temp_dir("single");
        let file = dir.join("a.txt");
        std::fs::write(&file, "one").unwrap();
        let before = snapshot(&dir, false);
        std::thread::sleep(std::time::Duration::from_millis(20));
        std::fs::write(&file, "two-longer").unwrap();
        let after = snapshot(&dir, false);
        let changed = changed_path(&before, &after).expect("one changed path");
        assert!(changed.ends_with("a.txt"), "{changed}");
        std::fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn recursive_snapshot_includes_nested_files() {
        let dir = temp_dir("recursive");
        std::fs::create_dir_all(dir.join("nested")).unwrap();
        std::fs::write(dir.join("nested/b.txt"), "b").unwrap();
        let flat = snapshot(&dir, false);
        let recursive = snapshot(&dir, true);
        assert!(!flat.contains_key(&dir.join("nested/b.txt")));
        assert!(recursive.contains_key(&dir.join("nested/b.txt")));
        std::fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn rename_reports_the_new_path() {
        let dir = temp_dir("rename");
        let before_path = dir.join("before.txt");
        std::fs::write(&before_path, "same-bytes").unwrap();
        let before = snapshot(&dir, false);
        let after_path = dir.join("after.txt");
        std::fs::rename(&before_path, &after_path).unwrap();
        let after = snapshot(&dir, false);
        let changed = changed_path(&before, &after).expect("rename path");
        assert!(changed.ends_with("after.txt"), "{changed}");
        std::fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn multiple_changes_report_no_specific_path() {
        let dir = temp_dir("batch");
        let before = snapshot(&dir, false);
        std::fs::write(dir.join("a"), "a").unwrap();
        std::fs::write(dir.join("b"), "b").unwrap();
        let after = snapshot(&dir, false);
        assert_eq!(changed_path(&before, &after), None);
        std::fs::remove_dir_all(dir).ok();
    }
}
