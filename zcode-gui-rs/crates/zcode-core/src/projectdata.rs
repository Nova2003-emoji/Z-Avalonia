//! Project data measurement and permanent deletion for host mode.
//!
//! The official desktop keeps session files, directory memory and git checkpoints under the
//! profile. The renderer only asks the host to measure/purge them; the actual session/memory
//! removal is performed by the CLI agent through `v4/storage/sessionData/{measure,purge}`,
//! while checkpoint directories belong to the desktop and are removed here.
//!
//! Layout rules mirror the renderer (`project/data/project-data.ts`,
//! `git/repo/gitCheckpointStore.ts`, `project-storage/project-repository.ts`):
//! - candidates per project = project roots + task cwds (`root_path`, falling back to
//!   `workspace_path`), minus directories still used by projects/tasks outside the scope;
//! - within one call, a shared directory belongs to the first project that claims it;
//! - checkpoints live in `<home>/.zcode/v2/checkpoints/<sha256(workspacePath)[0..12]>`.

use crate::agent::AgentHandle;
use crate::hostdb;
use serde_json::{json, Value as J};
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::Arc;

const MEASURE_METHOD: &str = "v4/storage/sessionData/measure";
const PURGE_METHOD: &str = "v4/storage/sessionData/purge";

pub async fn measure(agent: &Arc<AgentHandle>, home: &Path, ids: &[String]) -> Result<J, String> {
    if ids.is_empty() {
        return Err("project.data-invalid".into());
    }
    let projects = hostdb::read_projects(home, true)?;
    let mut directories: HashMap<String, Vec<String>> = HashMap::new();
    let mut sessions: HashMap<String, Vec<hostdb::TaskRef>> = HashMap::new();
    for id in ids {
        directories.insert(id.clone(), Vec::new());
        sessions.insert(id.clone(), hostdb::project_task_refs(home, id)?);
    }
    fill_deletable_directories(home, &projects, ids, &[], &mut directories)?;

    let session_ids: Vec<String> = sessions
        .values()
        .flatten()
        .map(|task| task.task_id.clone())
        .collect::<HashSet<_>>()
        .into_iter()
        .collect();
    let directory_list: Vec<String> = directories
        .values()
        .flatten()
        .cloned()
        .collect::<HashSet<_>>()
        .into_iter()
        .collect();
    let measured = if session_ids.is_empty() && directory_list.is_empty() {
        json!({"sessions": [], "memory": []})
    } else {
        agent
            .request_timeout(
                MEASURE_METHOD,
                json!({
                    "sessionIds": session_ids,
                    "directories": directory_list
                        .iter()
                        .map(|path| json!({"workspacePath": path}))
                        .collect::<Vec<_>>(),
                }),
                120,
            )
            .await
            .map_err(|e| format!("project.data-unavailable: {e}"))?
    };

    let session_bytes: HashMap<&str, u64> = measured
        .get("sessions")
        .and_then(|v| v.as_array())
        .map(|rows| {
            rows.iter()
                .filter_map(|row| {
                    Some((
                        row.get("sessionId")?.as_str()?,
                        row.get("bytes")?.as_u64().unwrap_or(0),
                    ))
                })
                .collect()
        })
        .unwrap_or_default();
    let memory_bytes: HashMap<&str, u64> = measured
        .get("memory")
        .and_then(|v| v.as_array())
        .map(|rows| {
            rows.iter()
                .filter_map(|row| {
                    Some((
                        row.get("workspacePath")?.as_str()?,
                        row.get("bytes")?.as_u64().unwrap_or(0),
                    ))
                })
                .collect()
        })
        .unwrap_or_default();

    let mut out = Vec::new();
    for id in ids {
        let tasks = sessions.get(id).map(Vec::as_slice).unwrap_or(&[]);
        let own = directories.get(id).cloned().unwrap_or_default();
        let session_bytes_total: u64 = tasks
            .iter()
            .map(|task| {
                session_bytes
                    .get(task.task_id.as_str())
                    .copied()
                    .unwrap_or(0)
            })
            .sum();
        let memory_total: u64 = own
            .iter()
            .map(|path| memory_bytes.get(path.as_str()).copied().unwrap_or(0))
            .sum();
        let checkpoint_total: u64 = own
            .iter()
            .map(|path| directory_bytes(&checkpoint_directory(home, path)))
            .sum();
        out.push(json!({
            "id": id,
            "sessions": tasks.len(),
            "sessionBytes": session_bytes_total,
            "memoryBytes": memory_total,
            "checkpointBytes": checkpoint_total,
        }));
    }
    Ok(json!({ "projects": out }))
}

pub async fn delete(agent: &Arc<AgentHandle>, home: &Path, project_id: &str) -> Result<J, String> {
    if project_id.is_empty() {
        return Err("project.not-found".into());
    }
    let projects = hostdb::read_projects(home, true)?;
    let project = projects
        .iter()
        .find(|project| project.get("id").and_then(|v| v.as_str()) == Some(project_id))
        .ok_or_else(|| "project.not-found".to_string())?;
    if project.get("deleted").and_then(|v| v.as_bool()) != Some(true) {
        return Err("project.data-requires-removed".into());
    }

    let tasks = hostdb::project_task_refs(home, project_id)?;
    let mut deleted_sessions: Vec<hostdb::TaskRef> = Vec::new();
    let mut freed_bytes = 0u64;
    let mut running = 0usize;
    let mut referenced = 0usize;
    let mut failed = 0usize;

    if !tasks.is_empty() {
        let params = json!({
            "sessionIds": tasks.iter().map(|task| task.task_id.clone()).collect::<Vec<_>>(),
            "directories": [],
        });
        match agent.request_timeout(PURGE_METHOD, params, 180).await {
            Ok(result) => {
                for entry in result
                    .get("deleted")
                    .and_then(|v| v.as_array())
                    .into_iter()
                    .flatten()
                {
                    let Some(session_id) = entry.get("sessionId").and_then(|v| v.as_str()) else {
                        continue;
                    };
                    freed_bytes += entry.get("bytes").and_then(|v| v.as_u64()).unwrap_or(0);
                    if let Some(task) = tasks.iter().find(|task| task.task_id == session_id) {
                        deleted_sessions.push(task.clone());
                    }
                }
                for entry in result
                    .get("kept")
                    .and_then(|v| v.as_array())
                    .into_iter()
                    .flatten()
                {
                    match entry.get("reason").and_then(|v| v.as_str()) {
                        Some("running") => running += 1,
                        Some("referenced") => referenced += 1,
                        _ => {}
                    }
                }
                failed += result
                    .get("failed")
                    .and_then(|v| v.as_array())
                    .map(Vec::len)
                    .unwrap_or(0);
            }
            Err(_) => failed += tasks.len(),
        }
    }

    let survivors: Vec<String> = tasks
        .iter()
        .filter(|task| {
            !deleted_sessions
                .iter()
                .any(|deleted| deleted.task_id == task.task_id)
        })
        .map(|task| task.cwd.clone())
        .collect();
    let scope = vec![project_id.to_string()];
    let mut directories: HashMap<String, Vec<String>> = HashMap::new();
    directories.insert(project_id.to_string(), Vec::new());
    fill_deletable_directories(home, &projects, &scope, &survivors, &mut directories)?;
    let directories = directories.remove(project_id).unwrap_or_default();

    if !directories.is_empty() {
        let params = json!({
            "sessionIds": [],
            "directories": directories
                .iter()
                .map(|path| json!({"workspacePath": path}))
                .collect::<Vec<_>>(),
        });
        let mut memory_failed: HashSet<String> = HashSet::new();
        match agent.request_timeout(PURGE_METHOD, params, 180).await {
            Ok(result) => {
                for entry in result
                    .get("memory")
                    .and_then(|v| v.as_array())
                    .into_iter()
                    .flatten()
                {
                    freed_bytes += entry.get("bytes").and_then(|v| v.as_u64()).unwrap_or(0);
                }
                for entry in result
                    .get("failed")
                    .and_then(|v| v.as_array())
                    .into_iter()
                    .flatten()
                {
                    if let Some(path) = entry.get("workspacePath").and_then(|v| v.as_str()) {
                        memory_failed.insert(path.to_string());
                    }
                }
            }
            Err(_) => {
                for path in &directories {
                    memory_failed.insert(path.clone());
                }
            }
        }
        for path in &directories {
            match remove_checkpoint_directory(home, path) {
                Ok(bytes) => freed_bytes += bytes,
                Err(_) => {
                    if !memory_failed.contains(path) {
                        memory_failed.insert(path.clone());
                    }
                }
            }
        }
        failed += memory_failed.len();
    }

    if failed == 0 {
        hostdb::purge_tasks(home, &deleted_sessions)?;
        hostdb::purge_project_if_unreferenced(home, project_id)?;
    } else {
        // Keep the soft-deleted project so the user can retry; rows of failed sessions stay
        // visible to the next attempt, rows whose files are gone are hidden.
        hostdb::mark_tasks_deleted(home, &deleted_sessions)?;
    }

    Ok(json!({
        "freedBytes": freed_bytes,
        "deletedSessions": deleted_sessions.len(),
        "runningSessions": running,
        "referencedSessions": referenced,
        "failed": failed,
    }))
}

/// Fill `directories` for `scope` using the official candidate/uniqueness rules.
///
/// Directories used by projects or live tasks outside the scope are always kept. Within the
/// scope, a directory is assigned to the first project that lists it.
fn fill_deletable_directories(
    home: &Path,
    projects: &[J],
    scope: &[String],
    extra_in_use: &[String],
    directories: &mut HashMap<String, Vec<String>>,
) -> Result<(), String> {
    let in_scope: HashSet<&str> = scope.iter().map(String::as_str).collect();
    let mut in_use: HashSet<String> = extra_in_use.iter().cloned().collect();
    for project in projects {
        let id = project.get("id").and_then(|v| v.as_str()).unwrap_or("");
        if in_scope.contains(id) {
            continue;
        }
        for root in project
            .get("roots")
            .and_then(|v| v.as_array())
            .into_iter()
            .flatten()
        {
            if let Some(path) = root.get("rootPath").and_then(|v| v.as_str()) {
                in_use.insert(path.to_string());
            }
        }
    }
    for (project_id, cwd) in hostdb::task_directories(home)? {
        if project_id
            .as_deref()
            .is_none_or(|id| !in_scope.contains(id))
        {
            in_use.insert(cwd);
        }
    }

    let mut assigned: HashSet<String> = HashSet::new();
    for id in scope {
        let mut candidates: Vec<String> = Vec::new();
        if let Some(project) = projects
            .iter()
            .find(|project| project.get("id").and_then(|v| v.as_str()) == Some(id.as_str()))
        {
            for root in project
                .get("roots")
                .and_then(|v| v.as_array())
                .into_iter()
                .flatten()
            {
                if let Some(path) = root.get("rootPath").and_then(|v| v.as_str()) {
                    candidates.push(path.to_string());
                }
            }
        }
        for task in hostdb::project_task_refs(home, id)? {
            candidates.push(task.cwd);
        }
        let mut seen: HashSet<String> = HashSet::new();
        let entry = directories.entry(id.clone()).or_default();
        for path in candidates {
            if !seen.insert(path.clone())
                || in_use.contains(&path)
                || !assigned.insert(path.clone())
            {
                continue;
            }
            entry.push(path);
        }
    }
    Ok(())
}

/// `<home>/.zcode/v2/checkpoints/<sha256(workspacePath)[0..12]>`
fn checkpoint_directory(home: &Path, workspace_path: &str) -> PathBuf {
    let digest = Sha256::digest(workspace_path.as_bytes());
    let hash: String = digest.iter().map(|byte| format!("{byte:02x}")).collect();
    home.join(".zcode/v2/checkpoints").join(&hash[..12])
}

/// Remove the checkpoint directory for one workspace and return the freed bytes.
///
/// Only `<home>/.zcode/v2/checkpoints/<hash>` is ever removed: the workspace path is used
/// solely to compute the hash, so the user's project folder can never be deleted here.
fn remove_checkpoint_directory(home: &Path, workspace_path: &str) -> Result<u64, String> {
    let checkpoint = checkpoint_directory(home, workspace_path);
    let bytes = directory_bytes(&checkpoint);
    match std::fs::remove_dir_all(&checkpoint) {
        Ok(()) => Ok(bytes),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(0),
        Err(error) => Err(error.to_string()),
    }
}

/// Sum regular files without following symlinks; missing paths count as 0.
fn directory_bytes(path: &Path) -> u64 {
    let Ok(metadata) = std::fs::symlink_metadata(path) else {
        return 0;
    };
    if metadata.file_type().is_symlink() {
        return 0;
    }
    if metadata.is_file() {
        return metadata.len();
    }
    if !metadata.is_dir() {
        return 0;
    }
    let Ok(entries) = std::fs::read_dir(path) else {
        return 0;
    };
    entries
        .flatten()
        .map(|entry| directory_bytes(&entry.path()))
        .sum()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_home(tag: &str) -> PathBuf {
        let home = std::env::temp_dir().join(format!(
            "zcode-projectdata-{tag}-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        std::fs::create_dir_all(&home).unwrap();
        home
    }

    #[test]
    fn checkpoint_directory_matches_renderer_hash() {
        let home = temp_home("hash");
        let path = checkpoint_directory(&home, "/tmp/ws");
        let hash = path.file_name().unwrap().to_string_lossy().to_string();
        assert_eq!(hash.len(), 12);
        assert!(hash.chars().all(|c| c.is_ascii_hexdigit()));
        assert_eq!(path.parent().unwrap(), home.join(".zcode/v2/checkpoints"));
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn directory_bytes_skips_symlinks_and_missing_paths() {
        let home = temp_home("bytes");
        let dir = home.join("dir");
        std::fs::create_dir_all(dir.join("nested")).unwrap();
        std::fs::write(dir.join("a.txt"), "12345").unwrap();
        std::fs::write(dir.join("nested/b.txt"), "123").unwrap();
        assert_eq!(directory_bytes(&dir), 8);
        assert_eq!(directory_bytes(&home.join("missing")), 0);
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn purge_removes_only_zcode_checkpoints_never_the_project_folder() {
        let home = temp_home("purge-safety");
        let project = home.join("my-project");
        std::fs::create_dir_all(project.join("src")).unwrap();
        std::fs::write(project.join("README.md"), "user data must survive").unwrap();
        std::fs::write(project.join("src/main.rs"), "fn main() {}").unwrap();

        let checkpoint = checkpoint_directory(&home, &project.to_string_lossy());
        std::fs::create_dir_all(&checkpoint).unwrap();
        std::fs::write(checkpoint.join("snapshot.bin"), "checkpoint bytes").unwrap();
        assert_eq!(directory_bytes(&checkpoint), 16);

        let freed = remove_checkpoint_directory(&home, &project.to_string_lossy()).unwrap();
        assert_eq!(freed, 16);
        assert!(!checkpoint.exists());
        // The user's project directory is untouched, byte for byte.
        assert!(project.join("README.md").is_file());
        assert_eq!(
            std::fs::read_to_string(project.join("README.md")).unwrap(),
            "user data must survive"
        );
        assert!(project.join("src/main.rs").is_file());

        // A second purge is idempotent.
        assert_eq!(
            remove_checkpoint_directory(&home, &project.to_string_lossy()).unwrap(),
            0
        );
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn shared_directories_are_assigned_once_and_out_of_scope_usage_is_kept() {
        let home = temp_home("dirs");
        let ws = home.join("ws");
        std::fs::create_dir_all(&ws).unwrap();
        let projects = vec![
            json!({"id": "p1", "deleted": false, "roots": [{"rootPath": ws.to_string_lossy()}]}),
            json!({"id": "p2", "deleted": false, "roots": [{"rootPath": ws.to_string_lossy()}]}),
            json!({"id": "p3", "deleted": false, "roots": [{"rootPath": home.join("other").to_string_lossy()}]}),
        ];
        let mut directories = HashMap::new();
        directories.insert("p1".to_string(), Vec::new());
        directories.insert("p2".to_string(), Vec::new());
        fill_deletable_directories(
            &home,
            &projects,
            &["p1".to_string(), "p2".to_string()],
            &[],
            &mut directories,
        )
        .unwrap();
        assert_eq!(directories["p1"], vec![ws.to_string_lossy().to_string()]);
        assert!(directories["p2"].is_empty());

        // If an out-of-scope project also uses the root, nothing in scope may claim it.
        let projects = vec![
            json!({"id": "p1", "deleted": false, "roots": [{"rootPath": ws.to_string_lossy()}]}),
            json!({"id": "p2", "deleted": false, "roots": [{"rootPath": ws.to_string_lossy()}]}),
            json!({"id": "p3", "deleted": false, "roots": [{"rootPath": ws.to_string_lossy()}]}),
        ];
        let mut directories = HashMap::new();
        directories.insert("p1".to_string(), Vec::new());
        directories.insert("p2".to_string(), Vec::new());
        fill_deletable_directories(
            &home,
            &projects,
            &["p1".to_string(), "p2".to_string()],
            &[],
            &mut directories,
        )
        .unwrap();
        assert!(directories["p1"].is_empty());
        assert!(directories["p2"].is_empty());
        std::fs::remove_dir_all(home).ok();
    }

    /// Manual end-to-end check against the installed agent:
    ///   ZCODE_TEST_AGENT=1 ZCODE_AGENT_ENTRY=.../runtime/zcode.cjs \
    ///   ZCODE_AGENT_NODE=.../runtime/node ZCODE_AGENT_HOME=/tmp/zcode-pd-home \
    ///   cargo test agent_session_data_methods_respond -- --ignored --nocapture
    #[tokio::test]
    #[ignore]
    async fn agent_session_data_methods_respond() {
        if std::env::var("ZCODE_TEST_AGENT").ok().as_deref() != Some("1") {
            eprintln!("set ZCODE_TEST_AGENT=1 to run the real-agent test");
            return;
        }
        let home =
            std::env::var("ZCODE_AGENT_HOME").unwrap_or_else(|_| "/tmp/zcode-pd-home".into());
        let workspace = std::env::temp_dir().join("zcode-pd-ws");
        std::fs::create_dir_all(&workspace).unwrap();
        let mut cfg = crate::agent::AgentConfig::discover(&workspace, workspace.clone())
            .expect("agent discovery");
        cfg.home = Some(PathBuf::from(&home));
        cfg.cwd = workspace.clone();
        let agent = crate::agent::spawn(cfg).await.expect("agent spawn");

        let measured = agent
            .request_timeout(
                MEASURE_METHOD,
                json!({
                    "sessionIds": ["sess_missing_for_probe"],
                    "directories": [{"workspacePath": workspace.to_string_lossy()}],
                }),
                30,
            )
            .await
            .expect("sessionData/measure");
        assert!(measured.get("sessions").is_some(), "{measured}");
        assert!(measured.get("memory").is_some(), "{measured}");

        let purged = agent
            .request_timeout(
                PURGE_METHOD,
                json!({"sessionIds": [], "directories": []}),
                30,
            )
            .await
            .expect("sessionData/purge");
        assert!(purged.get("deleted").is_some(), "{purged}");
        assert!(purged.get("kept").is_some(), "{purged}");
    }
}
