//! Read/write access to the official desktop `tasks-index.sqlite`.
//!
//! The official window host owns this database. Our host writes the same tables so project
//! management and task mutations survive restarts instead of being projected from live agent
//! sessions only. The schema below matches the official baseline; `ensure_columns` adds the
//! optional columns used by newer desktop builds without touching existing rows.

use rusqlite::{params, Connection, OptionalExtension};
use serde_json::{json, Value as J};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

fn now_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

pub fn db_path(home: &Path) -> PathBuf {
    home.join(".zcode/v2/tasks-index.sqlite")
}

const SCHEMA: &str = r#"
CREATE TABLE IF NOT EXISTS hosts (
  host_id TEXT PRIMARY KEY,
  kind TEXT NOT NULL,
  target_json TEXT,
  membership_id TEXT,
  position INTEGER NOT NULL DEFAULT 0,
  last_connection_status TEXT,
  last_connection_error TEXT,
  last_opened_at INTEGER
);
CREATE TABLE IF NOT EXISTS projects (
  project_id TEXT PRIMARY KEY,
  host_id TEXT NOT NULL REFERENCES hosts(host_id),
  name TEXT NOT NULL,
  name_overridden INTEGER NOT NULL DEFAULT 0,
  position INTEGER NOT NULL,
  pinned INTEGER NOT NULL DEFAULT 0,
  pinned_at INTEGER,
  deleted INTEGER NOT NULL DEFAULT 0,
  deleted_at INTEGER,
  created_at INTEGER NOT NULL,
  updated_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_projects_host_name
  ON projects(host_id, name) WHERE deleted=0;
CREATE TABLE IF NOT EXISTS project_roots (
  project_id TEXT NOT NULL REFERENCES projects(project_id) ON DELETE CASCADE,
  root_path TEXT NOT NULL,
  position INTEGER NOT NULL,
  is_primary INTEGER NOT NULL DEFAULT 0,
  PRIMARY KEY(project_id, root_path)
);
CREATE TABLE IF NOT EXISTS tasks (
  workspace_key TEXT NOT NULL,
  workspace_path TEXT NOT NULL,
  workspace_identity TEXT,
  task_id TEXT NOT NULL,
  title TEXT NOT NULL DEFAULT '',
  task_status TEXT,
  provider TEXT,
  mode TEXT NOT NULL DEFAULT 'build',
  model TEXT,
  migration_source TEXT,
  forked_from_task_id TEXT,
  created_at INTEGER NOT NULL,
  updated_at INTEGER NOT NULL,
  unread_at INTEGER,
  last_unread_at INTEGER NOT NULL DEFAULT 0,
  pinned INTEGER NOT NULL DEFAULT 0,
  archived INTEGER NOT NULL DEFAULT 0,
  deleted INTEGER NOT NULL DEFAULT 0,
  title_overridden INTEGER NOT NULL DEFAULT 0,
  meta_json TEXT NOT NULL DEFAULT '{}',
  worktree_root TEXT,
  PRIMARY KEY (workspace_key, task_id)
);
CREATE INDEX IF NOT EXISTS idx_tasks_workspace_archived_updated
  ON tasks(workspace_key, archived, updated_at DESC) WHERE deleted=0;
CREATE INDEX IF NOT EXISTS idx_tasks_workspace_pinned_updated
  ON tasks(workspace_key, pinned, updated_at DESC) WHERE deleted=0;
CREATE TABLE IF NOT EXISTS task_groups (
  group_id TEXT PRIMARY KEY,
  title TEXT NOT NULL,
  color TEXT NOT NULL DEFAULT 'gray',
  created_at INTEGER NOT NULL,
  updated_at INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS task_group_members (
  group_id TEXT NOT NULL,
  workspace_key TEXT NOT NULL,
  workspace_path TEXT NOT NULL,
  workspace_identity TEXT,
  task_id TEXT NOT NULL,
  sort_order INTEGER,
  added_at INTEGER NOT NULL,
  created_at INTEGER NOT NULL,
  updated_at INTEGER NOT NULL,
  PRIMARY KEY (workspace_key, task_id),
  FOREIGN KEY (group_id) REFERENCES task_groups(group_id) ON DELETE CASCADE
);
CREATE TABLE IF NOT EXISTS task_group_view_node_orders (
  node_type TEXT NOT NULL,
  node_key TEXT NOT NULL,
  sort_order INTEGER NOT NULL,
  created_at INTEGER NOT NULL,
  updated_at INTEGER NOT NULL,
  PRIMARY KEY (node_type, node_key)
);
CREATE TABLE IF NOT EXISTS task_group_admissions (
  workspace_key TEXT NOT NULL,
  task_id TEXT NOT NULL,
  system_kind TEXT,
  user_organized INTEGER NOT NULL DEFAULT 0,
  creation_id TEXT,
  PRIMARY KEY (workspace_key, task_id)
);
CREATE TABLE IF NOT EXISTS task_purge (
  workspace_key TEXT NOT NULL,
  task_id TEXT NOT NULL,
  state TEXT NOT NULL CHECK(state IN ('pending','deleted')),
  PRIMARY KEY (workspace_key, task_id)
);
CREATE TRIGGER IF NOT EXISTS task_purge_restore_guard BEFORE UPDATE OF archived ON tasks
  WHEN new.archived=0 AND EXISTS(
    SELECT 1 FROM task_purge WHERE workspace_key=new.workspace_key AND task_id=new.task_id
  )
BEGIN SELECT RAISE(ABORT, 'task.permanent-deletion-pending'); END;
CREATE TRIGGER IF NOT EXISTS task_purge_insert_guard BEFORE INSERT ON tasks
  WHEN EXISTS(
    SELECT 1 FROM task_purge
    WHERE workspace_key=new.workspace_key AND task_id=new.task_id AND state='deleted'
  )
BEGIN SELECT RAISE(ABORT, 'task.permanently-deleted'); END;
CREATE TABLE IF NOT EXISTS automations (
  automation_id TEXT PRIMARY KEY,
  title TEXT NOT NULL DEFAULT '',
  cron_expr TEXT NOT NULL,
  prompt TEXT NOT NULL,
  model TEXT,
  provider TEXT,
  mode TEXT,
  thought_level TEXT,
  model_selection TEXT,
  workspace_key TEXT NOT NULL,
  workspace_path TEXT NOT NULL,
  workspace_identity TEXT,
  project_id TEXT,
  host_id TEXT,
  additional_directories TEXT,
  target_task_id TEXT,
  bot_delivery_target TEXT,
  location_kind TEXT NOT NULL DEFAULT 'local',
  recurring INTEGER NOT NULL DEFAULT 1,
  max_runs INTEGER,
  end_at INTEGER,
  schedule_rule TEXT,
  schedule_edited_by_user INTEGER NOT NULL DEFAULT 0,
  run_count INTEGER NOT NULL DEFAULT 0,
  scheduled_run_count INTEGER NOT NULL DEFAULT 0,
  enabled INTEGER NOT NULL DEFAULT 1,
  lifecycle_status TEXT NOT NULL DEFAULT 'active',
  next_run_at INTEGER,
  last_run_at INTEGER,
  running INTEGER NOT NULL DEFAULT 0,
  claimed_at INTEGER,
  dispatch_status TEXT NOT NULL DEFAULT 'idle',
  dispatch_attempts INTEGER NOT NULL DEFAULT 0,
  retry_at INTEGER,
  last_error TEXT,
  created_at INTEGER NOT NULL,
  updated_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_automations_due
  ON automations (enabled, next_run_at);
CREATE INDEX IF NOT EXISTS idx_automations_retry
  ON automations (enabled, retry_at);
CREATE INDEX IF NOT EXISTS idx_automations_workspace
  ON automations (workspace_key);
CREATE TABLE IF NOT EXISTS automation_runs (
  run_id TEXT PRIMARY KEY,
  automation_id TEXT NOT NULL,
  workspace_key TEXT NOT NULL,
  scheduled_at INTEGER,
  trigger TEXT NOT NULL DEFAULT 'schedule',
  model_selection TEXT,
  dispatch_status TEXT NOT NULL DEFAULT 'claimed',
  outcome TEXT,
  session_id TEXT,
  error TEXT,
  attempts INTEGER NOT NULL DEFAULT 0,
  created_at INTEGER NOT NULL,
  updated_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_automation_runs_by_automation
  ON automation_runs (automation_id, created_at DESC);
"#;

pub(crate) fn open(home: &Path) -> Result<Connection, String> {
    let path = db_path(home);
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|e| format!("db.mkdir: {e}"))?;
    }
    let conn = Connection::open(&path).map_err(|e| format!("db.open {}: {e}", path.display()))?;
    let _ = conn.busy_timeout(std::time::Duration::from_secs(5));
    conn.execute_batch(SCHEMA)
        .map_err(|e| format!("db.schema: {e}"))?;
    ensure_columns(&conn)?;
    let _ = conn.execute(
        "INSERT OR IGNORE INTO hosts(host_id,kind,position) VALUES('local','local',0)",
        [],
    );
    Ok(conn)
}

fn table_columns(conn: &Connection, table: &str) -> Result<Vec<String>, String> {
    let mut stmt = conn
        .prepare(&format!("PRAGMA table_info({table})"))
        .map_err(|e| e.to_string())?;
    let rows = stmt
        .query_map([], |r| r.get::<_, String>(1))
        .map_err(|e| e.to_string())?;
    Ok(rows.flatten().collect())
}

fn ensure_columns(conn: &Connection) -> Result<(), String> {
    // Columns added by newer desktop builds. They are optional for our writes, but project
    // assignment/moveTask needs `project_id` and task projection needs `root_path`/`host_id`.
    let task_cols = table_columns(conn, "tasks")?;
    for (name, decl) in [
        ("root_path", "TEXT"),
        ("host_id", "TEXT"),
        ("project_id", "TEXT"),
        ("additional_directories", "TEXT"),
        ("searchable_text", "TEXT"),
        // Official `reserveCreatedTask` stores the managed worktree root separately from the
        // task cwd (`root_path`); ownership queries must match this column, not the cwd.
        ("worktree_root", "TEXT"),
    ] {
        if !task_cols.iter().any(|c| c == name) {
            let _ = conn.execute(&format!("ALTER TABLE tasks ADD COLUMN {name} {decl}"), []);
        }
    }
    let project_cols = table_columns(conn, "projects")?;
    for (name, decl) in [("pinned_at", "INTEGER"), ("deleted_at", "INTEGER")] {
        if !project_cols.iter().any(|c| c == name) {
            let _ = conn.execute(
                &format!("ALTER TABLE projects ADD COLUMN {name} {decl}"),
                [],
            );
        }
    }
    Ok(())
}

fn project_roots(conn: &Connection, project_id: &str) -> Result<Vec<J>, String> {
    let mut stmt = conn
        .prepare(
            "SELECT root_path, position, is_primary FROM project_roots
             WHERE project_id=? ORDER BY position, root_path",
        )
        .map_err(|e| e.to_string())?;
    let rows = stmt
        .query_map(params![project_id], |r| {
            let path: String = r.get(0)?;
            let position: i64 = r.get(1)?;
            let primary: i64 = r.get(2)?;
            Ok((path, position, primary))
        })
        .map_err(|e| e.to_string())?;
    Ok(rows
        .flatten()
        .map(|(path, position, primary)| {
            json!({"rootPath": path, "position": position, "isPrimary": primary != 0})
        })
        .collect())
}

/// Root directories of a project (primary first), used by managed-worktree listing.
pub fn project_root_paths(home: &Path, project_id: &str) -> Vec<String> {
    if project_id.is_empty() {
        return Vec::new();
    }
    let Ok(conn) = open(home) else {
        return Vec::new();
    };
    project_roots(&conn, project_id)
        .unwrap_or_default()
        .into_iter()
        .filter_map(|root| {
            root.get("rootPath")
                .and_then(|path| path.as_str())
                .map(String::from)
        })
        .collect()
}

/// Primary root of a project; managed worktrees are only branched from it.
pub fn project_primary_root(home: &Path, project_id: &str) -> Option<String> {
    if project_id.is_empty() {
        return None;
    }
    let conn = open(home).ok()?;
    let roots = project_roots(&conn, project_id).ok()?;
    roots
        .iter()
        .find(|root| root.get("isPrimary").and_then(|flag| flag.as_bool()) == Some(true))
        .or_else(|| roots.first())
        .and_then(|root| {
            root.get("rootPath")
                .and_then(|path| path.as_str())
                .map(String::from)
        })
}

fn project_json(conn: &Connection, project_id: &str) -> Result<Option<J>, String> {
    let mut stmt = conn
        .prepare(
            "SELECT project_id, host_id, name, name_overridden, position, pinned, deleted,
                    created_at, updated_at FROM projects WHERE project_id=?",
        )
        .map_err(|e| e.to_string())?;
    let row = stmt
        .query_row(params![project_id], |r| {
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
        .optional()
        .map_err(|e| e.to_string())?;
    let Some(mut project) = row else {
        return Ok(None);
    };
    let roots = project_roots(conn, project_id)?;
    let status = if roots.iter().any(|r| {
        r.get("rootPath")
            .and_then(|v| v.as_str())
            .map(|p| Path::new(p).is_dir())
            .unwrap_or(false)
    }) {
        "available"
    } else {
        "missing"
    };
    project["roots"] = J::Array(roots);
    project["primaryRootStatus"] = json!(status);
    Ok(Some(project))
}

pub fn read_projects(home: &Path, include_deleted: bool) -> Result<Vec<J>, String> {
    let conn = open(home)?;
    let sql = if include_deleted {
        "SELECT project_id FROM projects ORDER BY position, created_at"
    } else {
        "SELECT project_id FROM projects WHERE deleted=0 ORDER BY position, created_at"
    };
    let mut stmt = conn.prepare(sql).map_err(|e| e.to_string())?;
    let ids: Vec<String> = stmt
        .query_map([], |r| r.get::<_, String>(0))
        .map_err(|e| e.to_string())?
        .flatten()
        .collect();
    let mut out = Vec::new();
    for id in ids {
        if let Some(p) = project_json(&conn, &id)? {
            out.push(p);
        }
    }
    Ok(out)
}

fn normalize_path(path: &str) -> String {
    let trimmed = path.trim();
    if trimmed.len() > 1 {
        trimmed.trim_end_matches(['/', '\\']).to_string()
    } else {
        trimmed.to_string()
    }
}

fn path_name(path: &str) -> String {
    Path::new(path)
        .file_name()
        .and_then(|n| n.to_str())
        .filter(|n| !n.is_empty())
        .map(String::from)
        .unwrap_or_else(|| path.to_string())
}

fn unique_name(conn: &Connection, wanted: &str, except_id: Option<&str>) -> Result<String, String> {
    for i in 1..1000 {
        let candidate = if i == 1 {
            wanted.to_string()
        } else {
            format!("{wanted} ({i})")
        };
        let existing: Option<String> = conn
            .query_row(
                "SELECT project_id FROM projects WHERE host_id='local' AND name=? AND deleted=0",
                params![candidate],
                |r| r.get(0),
            )
            .optional()
            .map_err(|e| e.to_string())?;
        if existing.as_deref().is_none_or(|id| Some(id) == except_id) {
            return Ok(candidate);
        }
    }
    Ok(format!("{wanted}-{}", now_ms()))
}

fn request_roots(req: &J) -> Vec<String> {
    let mut roots: Vec<String> = req
        .get("roots")
        .and_then(|v| v.as_array())
        .map(|a| {
            a.iter()
                .filter_map(|v| v.as_str())
                .map(normalize_path)
                .filter(|s| !s.is_empty())
                .collect()
        })
        .unwrap_or_default();
    roots.dedup();
    roots
}

pub fn save_project(home: &Path, req: &J) -> Result<J, String> {
    let mut conn = open(home)?;
    let roots = request_roots(req);
    if roots.is_empty() && req.get("roots").is_some() {
        return Err("project.directory-required".into());
    }
    if req
        .get("reuseExistingRoot")
        .and_then(|v| v.as_bool())
        .unwrap_or(false)
    {
        if let Some(root) = roots.first() {
            let id: Option<String> = conn
                .query_row(
                    "SELECT p.project_id FROM projects p JOIN project_roots r USING(project_id)
                     WHERE p.host_id='local' AND p.deleted=0 AND r.root_path=?
                     ORDER BY r.is_primary DESC, p.position LIMIT 1",
                    params![root],
                    |r| r.get(0),
                )
                .optional()
                .map_err(|e| e.to_string())?;
            if let Some(id) = id {
                return project_json(&conn, &id)?.ok_or_else(|| "project.not-found".into());
            }
        }
    }
    for root in &roots {
        if !Path::new(root).is_dir() {
            return Err("project.directory-required".into());
        }
    }
    let requested_id = req.get("id").and_then(|v| v.as_str());
    let restore_id = req.get("restoreProjectId").and_then(|v| v.as_str());
    let existing_id = requested_id.or(restore_id);
    let existing = match existing_id {
        Some(id) => project_json(&conn, id)?,
        None => None,
    };
    if existing_id.is_some() && existing.is_none() && restore_id.is_some() {
        return Err("project.not-found".into());
    }
    let id = existing_id
        .map(String::from)
        .unwrap_or_else(|| format!("local-{}-{}", now_ms(), std::process::id()));
    let now = now_ms();
    let existing_roots = existing
        .as_ref()
        .and_then(|p| p.get("roots"))
        .and_then(|v| v.as_array())
        .cloned()
        .unwrap_or_default();
    let roots = if roots.is_empty() {
        existing_roots
            .iter()
            .filter_map(|r| r.get("rootPath").and_then(|v| v.as_str()).map(String::from))
            .collect::<Vec<_>>()
    } else {
        roots
    };
    if roots.is_empty() {
        return Err("project.directory-required".into());
    }
    let requested_name = req.get("name").and_then(|v| v.as_str()).map(str::trim);
    let name_overridden = requested_name.map(|n| !n.is_empty()).unwrap_or_else(|| {
        existing
            .as_ref()
            .and_then(|p| p.get("nameOverridden"))
            .and_then(|v| v.as_bool())
            .unwrap_or(false)
    });
    let base_name = requested_name
        .filter(|n| !n.is_empty())
        .map(String::from)
        .or_else(|| {
            existing
                .as_ref()
                .and_then(|p| p.get("name"))
                .and_then(|v| v.as_str())
                .map(String::from)
        })
        .or_else(|| {
            req.get("defaultName")
                .and_then(|v| v.as_str())
                .map(String::from)
        })
        .unwrap_or_else(|| path_name(&roots[0]));
    let name = unique_name(&conn, &base_name, Some(&id))?;
    let primary = req
        .get("primaryRoot")
        .and_then(|v| v.as_str())
        .map(normalize_path)
        .filter(|p| roots.iter().any(|r| r == p))
        .or_else(|| {
            existing_roots
                .iter()
                .find(|r| {
                    r.get("isPrimary")
                        .and_then(|v| v.as_bool())
                        .unwrap_or(false)
                })
                .and_then(|r| r.get("rootPath"))
                .and_then(|v| v.as_str())
                .map(String::from)
                .filter(|p| roots.iter().any(|r| r == p))
        })
        .unwrap_or_else(|| roots[0].clone());
    let tx = conn.transaction().map_err(|e| e.to_string())?;
    if existing.is_some() {
        tx.execute(
            "UPDATE projects SET name=?, name_overridden=?, deleted=0, deleted_at=NULL,
                    updated_at=?, pinned=COALESCE(?, pinned) WHERE project_id=?",
            params![
                name,
                name_overridden as i64,
                now,
                req.get("pinned")
                    .and_then(|v| v.as_bool())
                    .map(|b| b as i64),
                id
            ],
        )
        .map_err(|e| e.to_string())?;
        tx.execute("DELETE FROM project_roots WHERE project_id=?", params![id])
            .map_err(|e| e.to_string())?;
    } else {
        let position: i64 = tx
            .query_row(
                "SELECT COALESCE(MAX(position),-1)+1 FROM projects WHERE host_id='local'",
                [],
                |r| r.get(0),
            )
            .unwrap_or(0);
        tx.execute(
            "INSERT INTO projects(project_id,host_id,name,name_overridden,position,pinned,
                deleted,created_at,updated_at) VALUES(?, 'local', ?, ?, ?, ?, 0, ?, ?)",
            params![
                id,
                name,
                name_overridden as i64,
                position,
                req.get("pinned").and_then(|v| v.as_bool()).unwrap_or(false) as i64,
                now,
                now
            ],
        )
        .map_err(|e| e.to_string())?;
    }
    for (idx, root) in roots.iter().enumerate() {
        tx.execute(
            "INSERT OR REPLACE INTO project_roots(project_id,root_path,position,is_primary)
             VALUES(?,?,?,?)",
            params![id, root, idx as i64, (root == &primary) as i64],
        )
        .map_err(|e| e.to_string())?;
    }
    tx.commit().map_err(|e| e.to_string())?;
    project_json(&conn, &id)?.ok_or_else(|| "project.not-found".into())
}

pub fn delete_project(home: &Path, id: &str) -> Result<(), String> {
    let conn = open(home)?;
    let now = now_ms();
    let changed = conn
        .execute(
            "UPDATE projects SET deleted=1, deleted_at=?, updated_at=? WHERE project_id=?",
            params![now, now, id],
        )
        .map_err(|e| e.to_string())?;
    if changed == 0 {
        // Synthetic workspace projects (`host-local-*`) are produced by hostsvc when the
        // index has no row for the launch workspace. Deleting one is a no-op rather than an
        // error; the renderer will drop it from its local tree.
        if id.starts_with("host-local-") {
            return Ok(());
        }
        return Err("project.not-found".into());
    }
    Ok(())
}

pub fn restore_project(home: &Path, id: &str) -> Result<J, String> {
    let conn = open(home)?;
    let now = now_ms();
    let changed = conn
        .execute(
            "UPDATE projects SET deleted=0, deleted_at=NULL, updated_at=? WHERE project_id=?",
            params![now, id],
        )
        .map_err(|e| e.to_string())?;
    if changed == 0 {
        return Err("project.not-found".into());
    }
    project_json(&conn, id)?.ok_or_else(|| "project.not-found".into())
}

pub fn reorder_projects(home: &Path, req: &J) -> Result<Vec<J>, String> {
    let ids: Vec<String> = req
        .get("projectIds")
        .or_else(|| req.get("ids"))
        .and_then(|v| v.as_array())
        .or_else(|| req.as_array())
        .map(|a| {
            a.iter()
                .filter_map(|v| v.as_str().map(String::from))
                .collect()
        })
        .unwrap_or_default();
    if ids.is_empty() {
        return read_projects(home, false);
    }
    let mut conn = open(home)?;
    let tx = conn.transaction().map_err(|e| e.to_string())?;
    let now = now_ms();
    for (idx, id) in ids.iter().enumerate() {
        tx.execute(
            "UPDATE projects SET position=?, updated_at=? WHERE project_id=?",
            params![idx as i64, now, id],
        )
        .map_err(|e| e.to_string())?;
    }
    tx.commit().map_err(|e| e.to_string())?;
    read_projects(home, false)
}

pub fn move_task(home: &Path, req: &J) -> Result<J, String> {
    let task = req.get("task").cloned().unwrap_or_else(|| req.clone());
    let task_id = task
        .get("taskId")
        .and_then(|v| v.as_str())
        .ok_or_else(|| "task.not-found".to_string())?;
    let project_id = req
        .get("projectId")
        .and_then(|v| v.as_str())
        .filter(|s| !s.is_empty());
    let conn = open(home)?;
    ensure_task_row(&conn, &task)?;
    if let Some(pid) = project_id {
        conn.execute(
            "UPDATE tasks SET project_id=?, updated_at=? WHERE task_id=?",
            params![pid, now_ms(), task_id],
        )
        .map_err(|e| e.to_string())?;
    }
    task_meta(&conn, task_id)?.ok_or_else(|| "task.not-found".into())
}

pub fn read_directory(home: &Path, req: &J) -> Result<J, String> {
    let path = req
        .get("path")
        .and_then(|v| v.as_str())
        .map(normalize_path)
        .filter(|p| !p.is_empty())
        .unwrap_or_else(|| home.to_string_lossy().to_string());
    let path_buf = PathBuf::from(&path);
    if !path_buf.is_absolute() {
        return Err("project.absolute-path-required".into());
    }
    let include_hidden = req
        .get("includeHidden")
        .and_then(|v| v.as_bool())
        .unwrap_or(false);
    let read = std::fs::read_dir(&path_buf).map_err(|e| format!("project.read-directory: {e}"))?;
    let mut entries = Vec::new();
    for entry in read.flatten().take(5000) {
        let name = entry.file_name().to_string_lossy().to_string();
        if !include_hidden && name.starts_with('.') {
            continue;
        }
        let entry_path = entry.path();
        let is_symlink = entry.file_type().map(|t| t.is_symlink()).unwrap_or(false);
        let is_dir = entry_path.is_dir();
        entries.push(json!({
            "name": name,
            "path": entry_path.to_string_lossy(),
            "type": if is_dir { "directory" } else { "file" },
            "isSymbolicLink": is_symlink,
        }));
    }
    entries.sort_by(|a, b| {
        let ad = a.get("type").and_then(|v| v.as_str()) == Some("directory");
        let bd = b.get("type").and_then(|v| v.as_str()) == Some("directory");
        bd.cmp(&ad).then_with(|| {
            a.get("name")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .to_lowercase()
                .cmp(
                    &b.get("name")
                        .and_then(|v| v.as_str())
                        .unwrap_or("")
                        .to_lowercase(),
                )
        })
    });
    Ok(json!({"path": path, "entries": entries}))
}

/// Insert a task row into `tasks-index.sqlite` if it does not already exist so cold-start
/// `task.list` sees sessions created through `zcode-hostd` before the agent is spawned.
pub fn upsert_task(home: &Path, req: &J) -> Result<(), String> {
    let conn = open(home)?;
    ensure_task_row(&conn, req)
}

fn ensure_task_row(conn: &Connection, req: &J) -> Result<(), String> {
    let task_id = req
        .get("taskId")
        .and_then(|v| v.as_str())
        .ok_or_else(|| "task.not-found".to_string())?;
    let workspace_path = req
        .get("workspacePath")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    if task_meta(conn, task_id)?.is_some() {
        return Ok(());
    }
    let now = now_ms();
    let identity = req.get("workspaceIdentity").and_then(|v| v.as_str());
    let key = identity.unwrap_or(workspace_path);
    let title = req
        .get("title")
        .and_then(|v| v.as_str())
        .filter(|t| !t.is_empty())
        .unwrap_or(task_id);
    let created = req.get("createdAt").and_then(|v| v.as_i64()).unwrap_or(now);
    let mode = req.get("mode").and_then(|v| v.as_str()).unwrap_or("build");
    // `workspacePath` is the project/workspace directory, not necessarily the task cwd: a
    // managed-worktree task may run in `<worktree>/<relative cwd>`. Only an explicit
    // `cwd`/`worktreeRoot` is authoritative. Using `workspacePath` as `root_path` would claim
    // the project root and make the task invisible to worktree ownership queries
    // (`worktree_task_refs` / `worktree_session_ids`). Without that evidence leave the cwd
    // NULL: readers already fall back to `workspace_path` via `coalesce`.
    let worktree_root = req
        .get("worktreeRoot")
        .and_then(|v| v.as_str())
        .filter(|v| !v.trim().is_empty());
    let cwd = req
        .get("cwd")
        .and_then(|v| v.as_str())
        .filter(|v| !v.trim().is_empty())
        .or(worktree_root);
    let project_id = req
        .get("projectId")
        .and_then(|v| v.as_str())
        .filter(|v| !v.trim().is_empty());
    conn.execute(
        "INSERT OR IGNORE INTO tasks(workspace_key,workspace_path,workspace_identity,
            task_id,title,task_status,provider,mode,created_at,updated_at,pinned,archived,
            deleted,title_overridden,meta_json,root_path,host_id,project_id,worktree_root)
         VALUES(?,?,?,?,?,'idle',NULL,?,?,?,0,0,0,0,'{}',?,'local',?,?)",
        params![
            key,
            workspace_path,
            identity,
            task_id,
            title,
            mode,
            created,
            now,
            cwd,
            project_id,
            worktree_root
        ],
    )
    .map_err(|e| e.to_string())?;
    Ok(())
}

/// Persist the official `reserveCreatedTask` placement before the CLI reports the session:
/// `workspacePath` stays the project workspace, `root_path` is the task cwd inside the managed
/// worktree, and `worktree_root` is the worktree root used for ownership queries. Doing this at
/// creation time means a later rename/pin/archive (which only carries the workspace address)
/// cannot leave the row associated with the project directory instead of the worktree.
pub fn reserve_worktree_task(
    home: &Path,
    task: &J,
    project_id: Option<&str>,
    cwd: &str,
    worktree_root: &str,
) -> Result<(), String> {
    let task_id = task
        .get("taskId")
        .and_then(|v| v.as_str())
        .filter(|v| !v.is_empty())
        .ok_or_else(|| "task.not-found".to_string())?;
    if cwd.trim().is_empty() || worktree_root.trim().is_empty() {
        return Err("task.worktree-placement-incomplete".into());
    }
    let workspace_path = task
        .get("workspacePath")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let identity = task.get("workspaceIdentity").and_then(|v| v.as_str());
    let key = identity.unwrap_or(workspace_path);
    let title = task
        .get("title")
        .and_then(|v| v.as_str())
        .filter(|t| !t.is_empty())
        .unwrap_or(task_id);
    let now = now_ms();
    let conn = open(home)?;
    if task_meta(&conn, task_id)?.is_some() {
        // A row may already exist from a mutation handled before this build: it holds the
        // project workspace as `root_path` (or NULL) and no worktree_root. Repair that exact
        // shape with the authoritative placement now that creation knows it.
        let _ = conn.execute(
            "UPDATE tasks SET root_path=?, worktree_root=?, updated_at=?
             WHERE task_id=? AND coalesce(worktree_root,'')=''
               AND (root_path IS NULL OR root_path='' OR root_path=?)",
            params![cwd, worktree_root, now, task_id, workspace_path],
        );
        return Ok(());
    }
    conn.execute(
        "INSERT OR IGNORE INTO tasks(workspace_key,workspace_path,workspace_identity,
            task_id,title,task_status,provider,mode,created_at,updated_at,pinned,archived,
            deleted,title_overridden,meta_json,root_path,host_id,project_id,worktree_root)
         VALUES(?,?,?,?,?,'idle',NULL,'build',?,?,0,0,0,0,'{}',?,'local',?,?)",
        params![
            key,
            workspace_path,
            identity,
            task_id,
            title,
            now,
            now,
            cwd,
            project_id,
            worktree_root
        ],
    )
    .map_err(|e| e.to_string())?;
    Ok(())
}

fn task_meta(conn: &Connection, task_id: &str) -> Result<Option<J>, String> {
    let mut stmt = conn
        .prepare(
            "SELECT task_id,title,workspace_path,workspace_identity,task_status,provider,mode,
                    created_at,updated_at,pinned,archived,deleted,project_id,host_id
             FROM tasks WHERE task_id=? ORDER BY updated_at DESC LIMIT 1",
        )
        .map_err(|e| e.to_string())?;
    let row = stmt
        .query_row(params![task_id], |r| {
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
                "deleted": r.get::<_, i64>(11)? != 0,
                "projectId": r.get::<_, Option<String>>(12)?,
                "hostId": r.get::<_, Option<String>>(13)?.unwrap_or_else(|| "local".into()),
            }))
        })
        .optional()
        .map_err(|e| e.to_string())?;
    Ok(row.map(|mut t| {
        if t.get("traceId").is_none() {
            t["traceId"] = t.get("taskId").cloned().unwrap_or(J::Null);
        }
        if t.get("titleOverridden").is_none() {
            t["titleOverridden"] = json!(false);
        }
        t
    }))
}

pub fn mutate_task(home: &Path, method: &str, req: &J) -> Result<J, String> {
    let task_id = req
        .get("taskId")
        .and_then(|v| v.as_str())
        .ok_or_else(|| "task.not-found".to_string())?;
    let conn = open(home)?;
    ensure_task_row(&conn, req)?;
    let now = now_ms();
    // Rows created by a mutation before this build may hold the task id as a placeholder title.
    // Adopt the live projection title while the title has not been explicitly overridden.
    if let Some(title) = req
        .get("title")
        .and_then(|v| v.as_str())
        .filter(|t| !t.is_empty())
    {
        let _ = conn.execute(
            "UPDATE tasks SET title=?, updated_at=? WHERE task_id=? AND title_overridden=0
             AND (title='' OR title=task_id)",
            params![title, now, task_id],
        );
    }
    match method {
        "renameTask" => {
            let title = req.get("title").and_then(|v| v.as_str()).unwrap_or("");
            conn.execute(
                "UPDATE tasks SET title=?, title_overridden=1, updated_at=? WHERE task_id=?",
                params![title, now, task_id],
            )
            .map_err(|e| e.to_string())?;
        }
        "setTaskPinned" => {
            let pinned = req.get("pinned").and_then(|v| v.as_bool()).unwrap_or(false);
            conn.execute(
                "UPDATE tasks SET pinned=?, updated_at=? WHERE task_id=?",
                params![pinned as i64, now, task_id],
            )
            .map_err(|e| e.to_string())?;
        }
        "archiveTask" | "unarchiveTask" => {
            let archived = method == "archiveTask";
            conn.execute(
                "UPDATE tasks SET archived=?, updated_at=? WHERE task_id=?",
                params![archived as i64, now, task_id],
            )
            .map_err(|e| e.to_string())?;
        }
        "deleteTask" => {
            conn.execute(
                "UPDATE tasks SET deleted=1, updated_at=? WHERE task_id=?",
                params![now, task_id],
            )
            .map_err(|e| e.to_string())?;
        }
        "setTaskUnread" => {
            let unread = req.get("unread").and_then(|v| v.as_bool()).unwrap_or(false);
            conn.execute(
                "UPDATE tasks SET unread_at=?, last_unread_at=?, updated_at=? WHERE task_id=?",
                params![
                    if unread { Some(now) } else { None },
                    if unread { now } else { 0 },
                    now,
                    task_id
                ],
            )
            .map_err(|e| e.to_string())?;
        }
        other => return Err(format!("task.unsupported-mutation: {other}")),
    }
    task_meta(&conn, task_id)?.ok_or_else(|| "task.not-found".into())
}

pub fn delete_archived_tasks(home: &Path, req: &J) -> Result<J, String> {
    let ids: Vec<String> = req
        .get("taskIds")
        .and_then(|v| v.as_array())
        .map(|a| {
            a.iter()
                .filter_map(|v| v.as_str().map(String::from))
                .collect()
        })
        .unwrap_or_default();
    let conn = open(home)?;
    let now = now_ms();
    let mut deleted = Vec::new();
    let mut skipped = Vec::new();
    for id in ids {
        let archived: Option<i64> = conn
            .query_row(
                "SELECT archived FROM tasks WHERE task_id=? AND deleted=0 ORDER BY updated_at DESC LIMIT 1",
                params![id],
                |r| r.get(0),
            )
            .optional()
            .map_err(|e| e.to_string())?;
        if archived == Some(1) {
            conn.execute(
                "UPDATE tasks SET deleted=1, updated_at=? WHERE task_id=?",
                params![now, id],
            )
            .map_err(|e| e.to_string())?;
            deleted.push(id);
        } else {
            skipped.push(id);
        }
    }
    Ok(json!({
        "deletedTaskIds": deleted,
        "skippedTaskIds": skipped,
        "failedTaskIds": [],
    }))
}

/// One task row of a project as used by project-data measurement/purge.
#[derive(Clone, Debug)]
pub struct TaskRef {
    pub task_id: String,
    pub workspace_key: String,
    /// Task working directory: managed worktree path when set, else the workspace path.
    pub cwd: String,
}

pub fn project_task_refs(home: &Path, project_id: &str) -> Result<Vec<TaskRef>, String> {
    let conn = open(home)?;
    let mut stmt = conn
        .prepare(
            "SELECT task_id, workspace_key, coalesce(root_path, workspace_path)
             FROM tasks
             WHERE project_id=? AND coalesce(host_id,'local')='local'
             ORDER BY task_id",
        )
        .map_err(|e| e.to_string())?;
    let rows = stmt
        .query_map(params![project_id], |r| {
            Ok(TaskRef {
                task_id: r.get(0)?,
                workspace_key: r.get(1)?,
                cwd: r.get(2)?,
            })
        })
        .map_err(|e| e.to_string())?;
    Ok(rows.flatten().collect())
}

/// `(project_id, cwd)` for every live task on this host (deleted rows excluded), used to keep
/// directories shared with out-of-scope projects.
pub fn task_directories(home: &Path) -> Result<Vec<(Option<String>, String)>, String> {
    let conn = open(home)?;
    let mut stmt = conn
        .prepare(
            "SELECT DISTINCT project_id, coalesce(root_path, workspace_path)
             FROM tasks
             WHERE coalesce(host_id,'local')='local' AND deleted=0",
        )
        .map_err(|e| e.to_string())?;
    let rows = stmt
        .query_map([], |r| {
            Ok((r.get::<_, Option<String>>(0)?, r.get::<_, String>(1)?))
        })
        .map_err(|e| e.to_string())?;
    Ok(rows.flatten().collect())
}

/// Tasks whose managed worktree root equals `worktree_root`. Used by the worktree dialog to show
/// ownership. Archived tasks are returned too (with `archived: true`) so the dialog can show the
/// badge and so an archived-but-resumable session still documents who used the directory; callers
/// must count only active rows when deciding whether a deletion is allowed. Rows created before
/// the `worktree_root` column existed fall back to `path_within(root_path, worktree_root)` so a
/// task whose cwd is a monorepo subdirectory (`<worktree>/packages/foo`) is still found.
pub fn worktree_task_refs(home: &Path, worktree_root: &str) -> Result<Vec<J>, String> {
    let conn = open(home)?;
    let mut stmt = conn
        .prepare(
            "SELECT task_id, workspace_path, workspace_identity, root_path, worktree_root,
                    title, archived
             FROM tasks
             WHERE coalesce(host_id,'local')='local' AND deleted=0
             ORDER BY updated_at DESC",
        )
        .map_err(|e| e.to_string())?;
    let target = Path::new(worktree_root);
    let rows = stmt
        .query_map([], |r| {
            Ok((
                r.get::<_, String>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, Option<String>>(2)?,
                r.get::<_, Option<String>>(3)?,
                r.get::<_, Option<String>>(4)?,
                r.get::<_, String>(5)?,
                r.get::<_, i64>(6)? != 0,
            ))
        })
        .map_err(|e| e.to_string())?;
    Ok(rows
        .flatten()
        .filter(|(_, _, _, root, wt_root, _, _)| {
            match wt_root.as_deref().filter(|value| !value.trim().is_empty()) {
                Some(value) => crate::pathutil::same_path(Path::new(value), target),
                // Legacy rows have no worktree_root; the task cwd is still inside the worktree
                // root, including the monorepo subdirectory case.
                None => root
                    .as_deref()
                    .is_some_and(|value| crate::pathutil::path_within(value, worktree_root)),
            }
        })
        .map(
            |(task_id, workspace_path, workspace_identity, _, _, title, archived)| {
                json!({
                    "taskId": task_id,
                    "workspacePath": workspace_path,
                    "workspaceIdentity": workspace_identity,
                    "title": title,
                    "archived": archived,
                })
            },
        )
        .collect())
}

/// Session ids whose task runs in a managed worktree. The CLI's cold sessions-index scan only sees
/// the workspace directory, so the host must name them explicitly when subscribing
/// (`worktreeSessionIds`). Official semantics are "the row has a worktree_root"; legacy rows fall
/// back to `root_path != workspace`. Archived rows are included because their sessions may still
/// be resumed.
pub fn worktree_session_ids(home: &Path, workspace: &str) -> Vec<String> {
    let Ok(conn) = open(home) else {
        return Vec::new();
    };
    let Ok(mut stmt) = conn.prepare(
        "SELECT task_id, root_path, worktree_root FROM tasks
         WHERE coalesce(host_id,'local')='local' AND deleted=0
           AND (worktree_root IS NOT NULL OR root_path IS NOT NULL)
         ORDER BY updated_at DESC LIMIT 2000",
    ) else {
        return Vec::new();
    };
    let rows = stmt.query_map([], |r| {
        Ok((
            r.get::<_, String>(0)?,
            r.get::<_, Option<String>>(1)?,
            r.get::<_, Option<String>>(2)?,
        ))
    });
    let Ok(rows) = rows else {
        return Vec::new();
    };
    let workspace = Path::new(workspace);
    rows.flatten()
        .filter(|(_, root, wt_root)| {
            if wt_root
                .as_deref()
                .is_some_and(|value| !value.trim().is_empty())
            {
                return true;
            }
            root.as_deref()
                .is_some_and(|value| !crate::pathutil::same_path(Path::new(value), workspace))
        })
        .map(|(task_id, _, _)| task_id)
        .collect()
}

/// Task cwd (managed worktree root) when the task runs in one, otherwise the project workspace.
pub fn session_root(home: &Path, session_id: &str) -> Option<String> {
    let conn = open(home).ok()?;
    conn.query_row(
        "SELECT coalesce(root_path, workspace_path) FROM tasks
         WHERE task_id=? AND coalesce(host_id,'local')='local' LIMIT 1",
        params![session_id],
        |r| r.get::<_, String>(0),
    )
    .optional()
    .ok()
    .flatten()
}

fn table_exists(conn: &Connection, name: &str) -> bool {
    conn.query_row(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name=?",
        params![name],
        |_| Ok(()),
    )
    .optional()
    .ok()
    .flatten()
    .is_some()
}

fn task_has_column(conn: &Connection, name: &str) -> bool {
    table_columns(conn, "tasks")
        .map(|columns| columns.iter().any(|column| column == name))
        .unwrap_or(false)
}

/// Hide task rows whose files could not be fully removed; retry recomputes them.
pub fn mark_tasks_deleted(home: &Path, tasks: &[TaskRef]) -> Result<(), String> {
    let conn = open(home)?;
    let cli_deleted = task_has_column(&conn, "cli_deleted");
    let now = now_ms();
    for task in tasks {
        let sql = if cli_deleted {
            "UPDATE tasks SET deleted=1, cli_deleted=1, updated_at=?
             WHERE workspace_key=? AND task_id=? AND coalesce(host_id,'local')='local'"
        } else {
            "UPDATE tasks SET deleted=1, updated_at=?
             WHERE workspace_key=? AND task_id=? AND coalesce(host_id,'local')='local'"
        };
        conn.execute(sql, params![now, task.workspace_key, task.task_id])
            .map_err(|e| e.to_string())?;
    }
    Ok(())
}

/// Permanently remove task rows and their task-group memberships.
pub fn purge_tasks(home: &Path, tasks: &[TaskRef]) -> Result<(), String> {
    let mut conn = open(home)?;
    let members = table_exists(&conn, "task_group_members");
    let admissions = table_exists(&conn, "task_group_admissions");
    let tx = conn.transaction().map_err(|e| e.to_string())?;
    for task in tasks {
        // Permanent-deletion identity barrier: a late CLI event must not recreate the task id.
        tx.execute(
            "INSERT OR REPLACE INTO task_purge(workspace_key,task_id,state)
             VALUES(?,?,'deleted')",
            params![task.workspace_key, task.task_id],
        )
        .map_err(|e| e.to_string())?;
        tx.execute(
            "DELETE FROM tasks WHERE workspace_key=? AND task_id=?",
            params![task.workspace_key, task.task_id],
        )
        .map_err(|e| e.to_string())?;
        if members {
            tx.execute(
                "DELETE FROM task_group_members WHERE workspace_key=? AND task_id=?",
                params![task.workspace_key, task.task_id],
            )
            .map_err(|e| e.to_string())?;
        }
        if admissions {
            tx.execute(
                "DELETE FROM task_group_admissions WHERE workspace_key=? AND task_id=?",
                params![task.workspace_key, task.task_id],
            )
            .map_err(|e| e.to_string())?;
        }
    }
    tx.commit().map_err(|e| e.to_string())?;
    Ok(())
}

/// Drop a soft-deleted project once nothing references it. Returns true when the row was
/// removed; running sessions, automations or off-peak tasks keep it recoverable.
pub fn purge_project_if_unreferenced(home: &Path, project_id: &str) -> Result<bool, String> {
    let mut conn = open(home)?;
    let deleted: Option<i64> = conn
        .query_row(
            "SELECT deleted FROM projects WHERE project_id=? AND coalesce(host_id,'local')='local'",
            params![project_id],
            |r| r.get(0),
        )
        .optional()
        .map_err(|e| e.to_string())?;
    if deleted != Some(1) {
        return Ok(false);
    }
    for table in ["tasks", "automations", "off_peak_tasks"] {
        if !table_exists(&conn, table) {
            continue;
        }
        let referenced: Option<i64> = conn
            .query_row(
                &format!("SELECT 1 FROM {table} WHERE project_id=? LIMIT 1"),
                params![project_id],
                |r| r.get(0),
            )
            .optional()
            .map_err(|e| e.to_string())?;
        if referenced.is_some() {
            return Ok(false);
        }
    }
    let tx = conn.transaction().map_err(|e| e.to_string())?;
    tx.execute(
        "DELETE FROM project_roots WHERE project_id=?",
        params![project_id],
    )
    .map_err(|e| e.to_string())?;
    tx.execute(
        "DELETE FROM projects WHERE project_id=?",
        params![project_id],
    )
    .map_err(|e| e.to_string())?;
    tx.commit().map_err(|e| e.to_string())?;
    Ok(true)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_home(tag: &str) -> PathBuf {
        std::env::temp_dir().join(format!(
            "zcode-hostdb-{tag}-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ))
    }

    #[test]
    fn saves_lists_and_restores_project() {
        let home = temp_home("project");
        let root = home.join("code/app");
        std::fs::create_dir_all(&root).unwrap();
        let saved = save_project(
            &home,
            &json!({"roots": [root.to_string_lossy()], "name": "App"}),
        )
        .unwrap();
        let id = saved["id"].as_str().unwrap().to_string();
        assert_eq!(saved["name"], "App");
        assert_eq!(
            saved["roots"][0]["rootPath"],
            root.to_string_lossy().as_ref()
        );
        let projects = read_projects(&home, false).unwrap();
        assert_eq!(projects.len(), 1);
        delete_project(&home, &id).unwrap();
        assert!(read_projects(&home, false).unwrap().is_empty());
        let restored = restore_project(&home, &id).unwrap();
        assert_eq!(restored["deleted"], false);
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn task_mutations_persist() {
        let home = temp_home("task");
        std::fs::create_dir_all(home.join("ws")).unwrap();
        let ws = home.join("ws").to_string_lossy().to_string();
        let req = json!({"taskId": "t1", "workspacePath": ws, "title": "old"});
        let meta = mutate_task(&home, "renameTask", &req).unwrap();
        assert_eq!(meta["title"], "old");
        let pinned = mutate_task(
            &home,
            "setTaskPinned",
            &json!({"taskId": "t1", "workspacePath": ws, "pinned": true}),
        )
        .unwrap();
        assert_eq!(pinned["pinned"], true);
        let archived = mutate_task(
            &home,
            "archiveTask",
            &json!({"taskId": "t1", "workspacePath": ws}),
        )
        .unwrap();
        assert_eq!(archived["archived"], true);
        let res = delete_archived_tasks(&home, &json!({"taskIds": ["t1"]})).unwrap();
        assert_eq!(res["deletedTaskIds"][0], "t1");
        assert!(crate::hostsvc::read_deleted_task_ids(&home).contains("t1"));
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn reads_directory_entries() {
        let home = temp_home("dir");
        let ws = home.join("ws");
        std::fs::create_dir_all(ws.join("sub")).unwrap();
        std::fs::write(ws.join("a.txt"), "x").unwrap();
        std::fs::write(ws.join(".hidden"), "x").unwrap();
        let out = read_directory(&home, &json!({"path": ws.to_string_lossy()})).unwrap();
        let names: Vec<&str> = out["entries"]
            .as_array()
            .unwrap()
            .iter()
            .filter_map(|e| e["name"].as_str())
            .collect();
        assert_eq!(names, vec!["sub", "a.txt"]);
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn project_task_refs_and_data_purge() {
        let home = temp_home("project-data");
        let root = home.join("code/app");
        std::fs::create_dir_all(&root).unwrap();
        let saved = save_project(
            &home,
            &json!({"roots": [root.to_string_lossy()], "name": "App"}),
        )
        .unwrap();
        let id = saved["id"].as_str().unwrap().to_string();
        {
            let conn = open(&home).unwrap();
            conn.execute(
                "INSERT INTO tasks(workspace_key,workspace_path,task_id,title,created_at,
                    updated_at,root_path,host_id,project_id)
                 VALUES('ws-key',?,'t1','task',0,0,?,'local',?)",
                params![
                    root.to_string_lossy(),
                    root.join("worktree").to_string_lossy(),
                    id
                ],
            )
            .unwrap();
        }
        let refs = project_task_refs(&home, &id).unwrap();
        assert_eq!(refs.len(), 1);
        assert_eq!(refs[0].task_id, "t1");
        assert_eq!(refs[0].workspace_key, "ws-key");
        assert_eq!(refs[0].cwd, root.join("worktree").to_string_lossy());
        assert_eq!(
            task_directories(&home).unwrap(),
            vec![(
                Some(id.clone()),
                root.join("worktree").to_string_lossy().to_string()
            )]
        );
        let worktree_refs =
            worktree_task_refs(&home, &root.join("worktree").to_string_lossy()).unwrap();
        assert_eq!(worktree_refs.len(), 1);
        assert_eq!(worktree_refs[0]["taskId"], "t1");
        assert_eq!(
            worktree_refs[0]["workspacePath"],
            root.to_string_lossy().as_ref()
        );

        mark_tasks_deleted(&home, &refs).unwrap();
        assert!(task_directories(&home).unwrap().is_empty());

        delete_project(&home, &id).unwrap();
        // A task row still references the project, so it stays recoverable.
        assert!(!purge_project_if_unreferenced(&home, &id).unwrap());
        purge_tasks(&home, &refs).unwrap();
        assert!(project_task_refs(&home, &id).unwrap().is_empty());
        {
            let conn = open(&home).unwrap();
            let state: String = conn
                .query_row(
                    "SELECT state FROM task_purge WHERE workspace_key='ws-key' AND task_id='t1'",
                    [],
                    |r| r.get(0),
                )
                .unwrap();
            assert_eq!(state, "deleted");
            let reinsert = conn.execute(
                "INSERT INTO tasks(workspace_key,workspace_path,task_id,title,created_at,
                    updated_at,host_id,project_id)
                 VALUES('ws-key','/ws','t1','again',0,0,'local',?)",
                params![id],
            );
            assert!(
                reinsert.is_err(),
                "task_purge trigger must block resurrection"
            );
        }
        assert!(crate::hostsvc::read_deleted_task_ids(&home).contains("t1"));
        assert!(purge_project_if_unreferenced(&home, &id).unwrap());
        assert!(read_projects(&home, true).unwrap().is_empty());
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn worktree_task_refs_uses_worktree_root_for_subdirectory_cwd_and_keeps_archived() {
        let home = temp_home("worktree-refs-subdir");
        let project = home.join("code/app");
        let worktree = home.join(".zcode/worktrees/ab12/app");
        let cwd = worktree.join("packages/foo");
        std::fs::create_dir_all(&cwd).unwrap();

        // The task cwd is a monorepo subdirectory, not the worktree root: matching must use
        // the dedicated `worktree_root` column.
        reserve_worktree_task(
            &home,
            &json!({"taskId": "active", "workspacePath": project.to_string_lossy()}),
            Some("p1"),
            &cwd.to_string_lossy(),
            &worktree.to_string_lossy(),
        )
        .unwrap();
        reserve_worktree_task(
            &home,
            &json!({"taskId": "archived", "workspacePath": project.to_string_lossy()}),
            Some("p1"),
            &cwd.to_string_lossy(),
            &worktree.to_string_lossy(),
        )
        .unwrap();
        mutate_task(
            &home,
            "archiveTask",
            &json!({"taskId": "archived", "workspacePath": project.to_string_lossy()}),
        )
        .unwrap();
        {
            let conn = open(&home).unwrap();
            // Legacy row written before `worktree_root` existed: fall back to containment.
            conn.execute(
                "INSERT INTO tasks(workspace_key,workspace_path,task_id,title,created_at,
                    updated_at,root_path,host_id,project_id)
                 VALUES('ws-key',?,'legacy','task',0,0,?,'local','p1')",
                params![project.to_string_lossy(), cwd.to_string_lossy()],
            )
            .unwrap();
            // A normal task in the project directory must not look like a worktree user.
            conn.execute(
                "INSERT INTO tasks(workspace_key,workspace_path,task_id,title,created_at,
                    updated_at,root_path,host_id,project_id)
                 VALUES('ws-key',?,'plain','task',0,0,?,'local','p1')",
                params![project.to_string_lossy(), project.to_string_lossy()],
            )
            .unwrap();
        }

        let refs = worktree_task_refs(&home, &worktree.to_string_lossy()).unwrap();
        let ids: Vec<&str> = refs
            .iter()
            .filter_map(|row| row["taskId"].as_str())
            .collect();
        assert_eq!(
            refs.len(),
            3,
            "subdirectory and archived rows must match: {refs:?}"
        );
        assert!(ids.contains(&"active"));
        assert!(ids.contains(&"legacy"));
        assert!(ids.contains(&"archived"));
        let archived = refs
            .iter()
            .find(|row| row.get("taskId").and_then(|v| v.as_str()) == Some("archived"))
            .unwrap();
        assert_eq!(archived["archived"], true);
        assert_eq!(
            worktree_session_ids(&home, &project.to_string_lossy())
                .into_iter()
                .collect::<std::collections::HashSet<_>>(),
            ["active", "archived", "legacy"]
                .into_iter()
                .map(String::from)
                .collect()
        );
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn reservation_repairs_legacy_row_that_claimed_project_root() {
        let home = temp_home("reserve-repair");
        let project = home.join("code/app");
        let worktree = home.join(".zcode/worktrees/ab12/app");
        let cwd = worktree.join("packages/foo");
        std::fs::create_dir_all(&cwd).unwrap();
        {
            let conn = open(&home).unwrap();
            // Shape produced by builds that wrote the project directory as the task cwd.
            conn.execute(
                "INSERT INTO tasks(workspace_key,workspace_path,task_id,title,created_at,
                    updated_at,root_path,host_id,project_id)
                 VALUES('ws-key',?,'t1','task',0,0,?,'local','p1')",
                params![project.to_string_lossy(), project.to_string_lossy()],
            )
            .unwrap();
        }
        reserve_worktree_task(
            &home,
            &json!({"taskId": "t1", "workspacePath": project.to_string_lossy()}),
            Some("p1"),
            &cwd.to_string_lossy(),
            &worktree.to_string_lossy(),
        )
        .unwrap();
        let conn = open(&home).unwrap();
        let (root, wt_root): (String, String) = conn
            .query_row(
                "SELECT root_path, worktree_root FROM tasks WHERE task_id='t1'",
                [],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .unwrap();
        assert_eq!(root, cwd.to_string_lossy().to_string());
        assert_eq!(wt_root, worktree.to_string_lossy().to_string());
        drop(conn);
        assert_eq!(
            worktree_task_refs(&home, &worktree.to_string_lossy())
                .unwrap()
                .len(),
            1
        );
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn plain_mutation_does_not_claim_workspace_path_as_task_cwd() {
        let home = temp_home("plain-cwd");
        let project = home.join("code/app");
        std::fs::create_dir_all(&project).unwrap();
        mutate_task(
            &home,
            "renameTask",
            &json!({
                "taskId": "plain",
                "workspacePath": project.to_string_lossy(),
                "title": "renamed",
            }),
        )
        .unwrap();
        let conn = open(&home).unwrap();
        let (root, wt_root): (Option<String>, Option<String>) = conn
            .query_row(
                "SELECT root_path, worktree_root FROM tasks WHERE task_id='plain'",
                [],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .unwrap();
        // Without explicit placement evidence the row must not claim the project directory;
        // readers coalesce to workspace_path for ordinary tasks.
        assert_eq!(root, None);
        assert_eq!(wt_root, None);
        assert!(worktree_task_refs(&home, &project.to_string_lossy())
            .unwrap()
            .is_empty());
        std::fs::remove_dir_all(home).ok();
    }
}
