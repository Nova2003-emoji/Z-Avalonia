//! Off-peak task storage (read + local state edits), ported from the official
//! `offPeakTaskRepo`/`offPeakTaskService` subset that does not need the ticket server.
//!
//! Ticket issuance, polling and dispatch require the Coding Plan service; this host reports
//! `supported:false` for creation but still lists and edits rows written by the official
//! desktop/CLI (shared `tasks-index.sqlite`).

use rusqlite::{params, Connection, OptionalExtension};
use serde_json::{json, Value as J};
use std::path::Path;

const TERMINAL: [&str; 3] = ["completed", "failed", "cancelled"];

fn is_terminal(status: &str) -> bool {
    TERMINAL.contains(&status)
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

fn now_ms() -> i64 {
    chrono::Utc::now().timestamp_millis()
}

fn optional_text(row: &rusqlite::Row<'_>, name: &str) -> rusqlite::Result<Option<String>> {
    row.get::<_, Option<String>>(name)
}

fn row_to_task(row: &rusqlite::Row<'_>) -> rusqlite::Result<J> {
    let status: String = row.get("status")?;
    let mut task = json!({
        "offPeakTaskId": row.get::<_, String>("off_peak_task_id")?,
        "title": row.get::<_, String>("title")?,
        "prompt": row.get::<_, String>("prompt")?,
        "permissionMode": row.get::<_, String>("permission_mode")?,
        "workspaceKey": row.get::<_, String>("workspace_key")?,
        "workspacePath": row.get::<_, String>("workspace_path")?,
        "status": status,
        "queuedAt": row.get::<_, i64>("queued_at")?,
        "schedulable": row.get::<_, i64>("schedulable").unwrap_or(0) == 1,
        "createdAt": row.get::<_, i64>("created_at")?,
        "updatedAt": row.get::<_, i64>("updated_at")?,
    });
    for (column, key) in [
        ("server_ticket_id", "serverTicketId"),
        ("conversation_id", "conversationId"),
        ("session_id", "sessionId"),
        ("session_title", "sessionTitle"),
        ("workspace_identity", "workspaceIdentity"),
        ("project_id", "projectId"),
        ("host_id", "hostId"),
        ("failure_reason", "failureReason"),
        ("target_task_id", "targetTaskId"),
    ] {
        // Older/foreign schema revisions may not carry every column; a missing one is ignored
        // rather than failing the whole list.
        if let Ok(Some(value)) = optional_text(row, column) {
            task[key] = json!(value);
        }
    }
    for (column, key) in [
        ("started_at", "startedAt"),
        ("ended_at", "endedAt"),
        ("files_changed", "filesChanged"),
        ("settled_at", "settledAt"),
        ("history_deleted_at", "historyDeletedAt"),
        ("registered_at", "registeredAt"),
        ("queue_position", "queuePosition"),
        ("next_poll_at", "nextPollAt"),
    ] {
        if let Ok(Some(value)) = row.get::<_, Option<i64>>(column) {
            task[key] = json!(value);
        }
    }
    if let Ok(Some(raw)) = row.get::<_, Option<String>>("additional_directories") {
        if let Ok(parsed) = serde_json::from_str::<J>(&raw) {
            if parsed.is_array() {
                task["additionalDirectories"] = parsed;
            }
        }
    }
    if let Ok(Some(raw)) = row.get::<_, Option<String>>("model_selection") {
        if let Ok(parsed) = serde_json::from_str::<J>(&raw) {
            if parsed.get("providerId").and_then(|v| v.as_str()).is_some()
                && parsed.get("modelId").and_then(|v| v.as_str()).is_some()
            {
                task["modelSelection"] = parsed;
            }
        }
    }
    if task.get("modelSelection").is_none() {
        task["modelSelectionIssue"] = json!({"code": "repair-required"});
    }
    Ok(task)
}

fn select_columns(conn: &Connection) -> &'static str {
    if table_exists(conn, "tasks") {
        "SELECT t.*, s.title AS session_title FROM off_peak_tasks t \
         LEFT JOIN tasks s ON s.workspace_key = t.workspace_key AND s.task_id = t.session_id"
    } else {
        "SELECT * FROM off_peak_tasks t"
    }
}

fn list(home: &Path) -> Result<J, String> {
    let conn = crate::hostdb::open(home)?;
    if !table_exists(&conn, "off_peak_tasks") {
        return Ok(json!([]));
    }
    let sql = format!("{} ORDER BY t.created_at DESC", select_columns(&conn));
    let mut stmt = conn.prepare(&sql).map_err(|e| e.to_string())?;
    let rows = stmt.query_map([], row_to_task).map_err(|e| e.to_string())?;
    let tasks: Vec<J> = rows.flatten().collect();
    Ok(J::Array(tasks))
}

fn get(home: &Path, id: &str) -> Result<J, String> {
    let conn = crate::hostdb::open(home)?;
    if !table_exists(&conn, "off_peak_tasks") {
        return Ok(J::Null);
    }
    let sql = format!("{} WHERE t.off_peak_task_id = ?", select_columns(&conn));
    conn.query_row(&sql, params![id], row_to_task)
        .optional()
        .map_err(|e| e.to_string())
        .map(|row| row.unwrap_or(J::Null))
}

fn update_status(home: &Path, id: &str, from: &[&str], to: &str) -> Result<J, String> {
    let conn = crate::hostdb::open(home)?;
    if !table_exists(&conn, "off_peak_tasks") {
        return Ok(J::Null);
    }
    let placeholders = from.iter().map(|_| "?").collect::<Vec<_>>().join(", ");
    let sql = format!(
        "UPDATE off_peak_tasks SET status = ?, updated_at = ? \
         WHERE off_peak_task_id = ? AND status IN ({placeholders})"
    );
    let mut values: Vec<Box<dyn rusqlite::ToSql>> = vec![
        Box::new(to.to_string()),
        Box::new(now_ms()),
        Box::new(id.to_string()),
    ];
    for status in from {
        values.push(Box::new(status.to_string()));
    }
    let changed = conn
        .execute(&sql, rusqlite::params_from_iter(values))
        .map_err(|e| e.to_string())?;
    if changed == 0 {
        return get(home, id);
    }
    get(home, id)
}

fn cancel(home: &Path, id: &str) -> Result<J, String> {
    let existing = get(home, id)?;
    if existing.is_null() {
        return Ok(J::Null);
    }
    if existing
        .get("status")
        .and_then(|v| v.as_str())
        .is_some_and(is_terminal)
    {
        return Ok(existing);
    }
    let conn = crate::hostdb::open(home)?;
    conn.execute(
        "UPDATE off_peak_tasks SET status='cancelled', ended_at=?, updated_at=? \
         WHERE off_peak_task_id=? AND status NOT IN ('completed','failed','cancelled')",
        params![now_ms(), now_ms(), id],
    )
    .map_err(|e| e.to_string())?;
    get(home, id)
}

fn delete(home: &Path, id: &str) -> Result<J, String> {
    let conn = crate::hostdb::open(home)?;
    if !table_exists(&conn, "off_peak_tasks") {
        return Ok(J::Null);
    }
    conn.execute(
        "DELETE FROM off_peak_tasks WHERE off_peak_task_id=?",
        params![id],
    )
    .map_err(|e| e.to_string())?;
    Ok(J::Null)
}

fn delete_history(home: &Path, id: &str) -> Result<J, String> {
    let conn = crate::hostdb::open(home)?;
    if !table_exists(&conn, "off_peak_tasks") {
        return Ok(J::Null);
    }
    conn.execute(
        "UPDATE off_peak_tasks SET history_deleted_at=?, updated_at=? WHERE off_peak_task_id=?",
        params![now_ms(), now_ms(), id],
    )
    .map_err(|e| e.to_string())?;
    get(home, id)
}

fn update_fields(home: &Path, id: &str, params_value: &J) -> Result<J, String> {
    let existing = get(home, id)?;
    if existing.is_null() {
        return Ok(J::Null);
    }
    let status = existing
        .get("status")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    if status != "queued" && status != "paused" {
        return Ok(J::Null);
    }
    let selection = match params_value.get("modelSelection") {
        Some(J::Null) => return Ok(J::Null),
        Some(value) => Some(value.clone()),
        None => existing.get("modelSelection").cloned(),
    };
    let Some(selection) = selection else {
        return Ok(J::Null);
    };
    let provider = selection
        .get("providerId")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let model = selection
        .get("modelId")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    if provider.is_empty() || model.is_empty() {
        return Ok(J::Null);
    }
    let mut sets: Vec<String> = vec!["updated_at = ?".into()];
    let mut values: Vec<Box<dyn rusqlite::ToSql>> = vec![Box::new(now_ms())];
    for (key, column) in [
        ("title", "title"),
        ("prompt", "prompt"),
        ("permissionMode", "permission_mode"),
    ] {
        if let Some(value) = params_value.get(key).and_then(|v| v.as_str()) {
            sets.push(format!("{column} = ?"));
            values.push(Box::new(value.to_string()));
        }
    }
    sets.push("model_selection = ?".into());
    values.push(Box::new(selection.to_string()));
    if let Some(level) = selection
        .get("options")
        .and_then(|v| v.get("reasoningLevel"))
        .and_then(|v| v.as_str())
    {
        sets.push("thought_level = ?".into());
        values.push(Box::new(level.to_string()));
    }
    sets.push("model = ?".into());
    values.push(Box::new(model.to_string()));
    values.push(Box::new(id.to_string()));
    let sql = format!(
        "UPDATE off_peak_tasks SET {} WHERE off_peak_task_id = ?",
        sets.join(", ")
    );
    let conn = crate::hostdb::open(home)?;
    conn.execute(&sql, rusqlite::params_from_iter(values))
        .map_err(|e| e.to_string())?;
    get(home, id)
}

/// Public, typed entry points used by `zcode-hostd`. The Tauri compatibility shell keeps using
/// [`dispatch`]; both share the same storage helpers.
pub fn get_task(home: &Path, id: &str) -> Result<J, String> {
    get(home, id)
}

pub fn list_tasks(home: &Path) -> Result<J, String> {
    list(home)
}

pub fn update_task(home: &Path, id: &str, params: &J) -> Result<J, String> {
    let existing = get(home, id)?;
    if existing.is_null() {
        return Err("offpeak.not-found".into());
    }
    let status = existing
        .get("status")
        .and_then(|v| v.as_str())
        .unwrap_or_default();
    if status != "queued" && status != "paused" {
        return Err(format!("offpeak.not-editable: {status}"));
    }
    let updated = update_fields(home, id, params)?;
    if updated.is_null() {
        return Err("offpeak.invalid-model-selection".into());
    }
    Ok(updated)
}

pub fn pause_task(home: &Path, id: &str) -> Result<J, String> {
    transition(home, id, &["queued"], "paused")
}

pub fn resume_task(home: &Path, id: &str) -> Result<J, String> {
    transition(home, id, &["paused"], "queued")
}

/// Delete is allowed in every state; a non-terminal row is cancelled first so a queued task
/// cannot be picked up after its row disappears.
pub fn delete_task(home: &Path, id: &str) -> Result<J, String> {
    let existing = get(home, id)?;
    if existing.is_null() {
        return Err("offpeak.not-found".into());
    }
    if !existing
        .get("status")
        .and_then(|v| v.as_str())
        .is_some_and(is_terminal)
    {
        cancel(home, id)?;
    }
    delete(home, id)
}

/// Honest capability report: peer ticket issuance/polling needs the Coding Plan service, which
/// this host does not fake. Local edits over rows written by the official desktop/CLI remain
/// available and are listed under `localCapabilities`.
pub fn support() -> J {
    json!({
        "supported": false,
        "reason": "coding-plan-remote-unsupported",
        "ticketService": false,
        "localCapabilities": ["list", "update", "pause", "resume", "delete"],
    })
}

fn transition(home: &Path, id: &str, from: &[&str], to: &str) -> Result<J, String> {
    let existing = get(home, id)?;
    if existing.is_null() {
        return Err("offpeak.not-found".into());
    }
    let status = existing
        .get("status")
        .and_then(|v| v.as_str())
        .unwrap_or_default();
    if !from.contains(&status) {
        return Err(format!("offpeak.invalid-state: {status}"));
    }
    update_status(home, id, from, to)
}

pub fn dispatch(home: &Path, method: &str, params: &J) -> Result<J, String> {
    let id = params
        .get("offPeakTaskId")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    match method {
        "list" => list(home),
        "get" => get(home, &id),
        "createTask" => Ok(json!({
            "ok": false,
            "failureStage": "ticket_request",
            "errorCategory": "network",
            "errorCode": "",
            "providerName": "",
        })),
        "getCodingPlanSupport" => Ok(json!({
            "supported": false,
            "reason": "connection_unavailable",
        })),
        "getTakeNumberAvailability" => Ok(json!({"canTakeNumber": false})),
        "pauseTask" => update_status(home, &id, &["queued"], "paused"),
        "continueTask" => update_status(home, &id, &["paused"], "queued"),
        "cancelTask" => cancel(home, &id),
        "deleteTask" => {
            let existing = get(home, &id)?;
            if !existing.is_null()
                && !existing
                    .get("status")
                    .and_then(|v| v.as_str())
                    .is_some_and(is_terminal)
            {
                cancel(home, &id)?;
            }
            delete(home, &id)
        }
        "deleteHistory" => delete_history(home, &id),
        "updateTask" => update_fields(home, &id, params),
        _ => Ok(J::Null),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_home(tag: &str) -> std::path::PathBuf {
        let home = std::env::temp_dir().join(format!(
            "zcode-offpeak-{tag}-{}-{}",
            std::process::id(),
            chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0)
        ));
        std::fs::create_dir_all(home.join(".zcode/v2")).unwrap();
        home
    }

    fn seed(home: &Path) {
        let conn = crate::hostdb::open(home).unwrap();
        conn.execute_batch(
            "CREATE TABLE IF NOT EXISTS tasks (
               workspace_key TEXT NOT NULL, task_id TEXT NOT NULL, title TEXT NOT NULL DEFAULT '',
               PRIMARY KEY (workspace_key, task_id));
             CREATE TABLE IF NOT EXISTS off_peak_tasks (
               off_peak_task_id TEXT PRIMARY KEY, server_ticket_id TEXT, title TEXT NOT NULL,
               conversation_id TEXT, session_id TEXT, prompt TEXT NOT NULL,
               permission_mode TEXT NOT NULL, model TEXT, thought_level TEXT,
               model_selection TEXT, workspace_key TEXT NOT NULL, workspace_path TEXT NOT NULL,
               workspace_identity TEXT, project_id TEXT, host_id TEXT,
               additional_directories TEXT, status TEXT NOT NULL, queued_at INTEGER NOT NULL,
               started_at INTEGER, ended_at INTEGER, failure_reason TEXT, files_changed INTEGER,
               settled_at INTEGER, history_deleted_at INTEGER, registered_at INTEGER,
               schedulable INTEGER NOT NULL DEFAULT 0, queue_position INTEGER,
               next_poll_at INTEGER, claim_running INTEGER NOT NULL DEFAULT 0,
               claimed_at INTEGER, attempt_count INTEGER NOT NULL DEFAULT 0, last_error TEXT,
               created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL);",
        )
        .unwrap();
        conn.execute(
            "INSERT INTO tasks(workspace_key, workspace_path, task_id, title, created_at, updated_at)
             VALUES('ws','/tmp/ws','sess_1','Bound task',1,1)",
            [],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO off_peak_tasks(
               off_peak_task_id,title,session_id,prompt,permission_mode,model_selection,
               workspace_key,workspace_path,status,queued_at,created_at,updated_at)
             VALUES('off_1','Nightly docs','sess_1','update docs','default',
               '{\"providerId\":\"glm\",\"modelId\":\"glm-4.6\"}','ws','/tmp/ws','queued',1,1,1)",
            [],
        )
        .unwrap();
    }

    #[test]
    fn list_get_and_lifecycle_updates() {
        let home = temp_home("lifecycle");
        seed(&home);
        let listed = list(&home).unwrap();
        let tasks = listed.as_array().unwrap();
        assert_eq!(tasks.len(), 1);
        assert_eq!(tasks[0]["sessionTitle"], "Bound task");
        assert_eq!(tasks[0]["modelSelection"]["providerId"], "glm");

        let paused = dispatch(&home, "pauseTask", &json!({"offPeakTaskId": "off_1"})).unwrap();
        assert_eq!(paused["status"], "paused");
        let resumed = dispatch(&home, "continueTask", &json!({"offPeakTaskId": "off_1"})).unwrap();
        assert_eq!(resumed["status"], "queued");
        let updated = dispatch(
            &home,
            "updateTask",
            &json!({
                "offPeakTaskId": "off_1",
                "title": "Renamed",
                "modelSelection": {"providerId": "glm", "modelId": "glm-4.7"},
            }),
        )
        .unwrap();
        assert_eq!(updated["title"], "Renamed");
        assert_eq!(updated["modelSelection"]["modelId"], "glm-4.7");

        let cancelled = dispatch(&home, "cancelTask", &json!({"offPeakTaskId": "off_1"})).unwrap();
        assert_eq!(cancelled["status"], "cancelled");
        let history = dispatch(&home, "deleteHistory", &json!({"offPeakTaskId": "off_1"})).unwrap();
        assert!(history["historyDeletedAt"].as_i64().is_some());
        dispatch(&home, "deleteTask", &json!({"offPeakTaskId": "off_1"})).unwrap();
        assert!(list(&home).unwrap().as_array().unwrap().is_empty());
    }

    #[test]
    fn create_reports_missing_ticket_service() {
        let home = temp_home("create");
        seed(&home);
        let out = dispatch(&home, "createTask", &json!({})).unwrap();
        assert_eq!(out["ok"], false);
        assert_eq!(out["failureStage"], "ticket_request");
        let support = dispatch(&home, "getCodingPlanSupport", &json!({})).unwrap();
        assert_eq!(support["supported"], false);
    }

    /// The typed RPC surface must explain a refusal instead of silently returning null: a
    /// terminal task is not editable, and pause/resume only accept their own source state.
    #[test]
    fn typed_rpc_rejects_invalid_transitions() {
        let home = temp_home("typed");
        seed(&home);
        let paused = pause_task(&home, "off_1").unwrap();
        assert_eq!(paused["status"], "paused");
        assert_eq!(
            pause_task(&home, "off_1").unwrap_err(),
            "offpeak.invalid-state: paused"
        );
        let resumed = resume_task(&home, "off_1").unwrap();
        assert_eq!(resumed["status"], "queued");
        assert_eq!(
            resume_task(&home, "off_1").unwrap_err(),
            "offpeak.invalid-state: queued"
        );
        assert_eq!(
            pause_task(&home, "missing").unwrap_err(),
            "offpeak.not-found"
        );

        let renamed = update_task(
            &home,
            "off_1",
            &json!({
                "offPeakTaskId": "off_1",
                "title": "Later",
                "modelSelection": {"providerId": "glm", "modelId": "glm-4.6"},
            }),
        )
        .unwrap();
        assert_eq!(renamed["title"], "Later");

        // Terminal rows keep their history but are not editable.
        cancel(&home, "off_1").unwrap();
        assert_eq!(
            update_task(&home, "off_1", &json!({"title": "nope"})).unwrap_err(),
            "offpeak.not-editable: cancelled"
        );
        // Delete works for terminal rows and is persistent.
        delete_task(&home, "off_1").unwrap();
        assert!(list_tasks(&home).unwrap().as_array().unwrap().is_empty());

        let support = support();
        assert_eq!(support["supported"], false);
        assert_eq!(support["ticketService"], false);
        assert!(support["localCapabilities"]
            .as_array()
            .unwrap()
            .iter()
            .any(|item| item == "pause"));
    }
}
