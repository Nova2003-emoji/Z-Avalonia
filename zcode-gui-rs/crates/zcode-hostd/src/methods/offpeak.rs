//! `offpeak.*` — local management of off-peak (Coding Plan) queued tasks.
//!
//! The official desktop/CLI own ticket issuance and polling; this host does not fake them.
//! It lists the shared `tasks-index.sqlite` rows and edits the local fields (title, prompt,
//! permission mode, model selection, pause/resume/delete) for rows that are still queued/paused.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_core::event::EventSink;
use zcode_core::offpeak;
use zcode_rpc::{error_codes, RpcError};

use crate::host::Host;
use crate::methods::string_param;

impl Host {
    pub(crate) async fn offpeak_list(
        self: &Arc<Self>,
        _params: Value,
    ) -> Result<Value, RpcError> {
        let tasks = offpeak::list_tasks(&self.home).map_err(offpeak_error)?;
        Ok(json!({ "tasks": tasks, "support": offpeak::support() }))
    }

    pub(crate) async fn offpeak_support(
        self: &Arc<Self>,
        _params: Value,
    ) -> Result<Value, RpcError> {
        Ok(offpeak::support())
    }

    pub(crate) async fn offpeak_update(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let id = require_id(&params)?;
        let task = offpeak::update_task(&self.home, &id, &params).map_err(offpeak_error)?;
        self.emit_offpeak_updated(&id, "updated");
        Ok(json!({ "task": task }))
    }

    pub(crate) async fn offpeak_pause(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let id = require_id(&params)?;
        let task = offpeak::pause_task(&self.home, &id).map_err(offpeak_error)?;
        self.emit_offpeak_updated(&id, "paused");
        Ok(json!({ "task": task }))
    }

    pub(crate) async fn offpeak_resume(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let id = require_id(&params)?;
        let task = offpeak::resume_task(&self.home, &id).map_err(offpeak_error)?;
        self.emit_offpeak_updated(&id, "resumed");
        Ok(json!({ "task": task }))
    }

    pub(crate) async fn offpeak_delete(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let id = require_id(&params)?;
        offpeak::delete_task(&self.home, &id).map_err(offpeak_error)?;
        self.emit_offpeak_updated(&id, "deleted");
        Ok(json!({ "offPeakTaskId": id, "deleted": true }))
    }

    fn emit_offpeak_updated(&self, id: &str, reason: &str) {
        self.bus.emit(
            zcode_rpc::events::OFFPEAK_UPDATED,
            json!({ "offPeakTaskId": id, "reason": reason }),
        );
    }
}

fn require_id(params: &Value) -> Result<String, RpcError> {
    string_param(params, "offPeakTaskId")
        .ok_or_else(|| RpcError::invalid_params("offPeakTaskId is required"))
}

/// Storage markers (`offpeak.not-found`, `offpeak.not-editable: <status>`, …) become domain codes.
pub(crate) fn offpeak_error(error: String) -> RpcError {
    let code = if error.starts_with("offpeak.not-found") {
        "offpeak.not-found"
    } else if error.starts_with("offpeak.not-editable") {
        "offpeak.not-editable"
    } else if error.starts_with("offpeak.invalid-state") {
        "offpeak.invalid-state"
    } else if error.starts_with("offpeak.invalid-model-selection") {
        "offpeak.invalid-model-selection"
    } else {
        "offpeak.storage"
    };
    RpcError::domain(
        if code == "offpeak.storage" {
            error_codes::STORAGE_ERROR
        } else {
            error_codes::OFFPEAK_ERROR
        },
        error,
        code,
        false,
        None,
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;
    use zcode_rpc::error_codes;

    fn database_path(home: &std::path::Path) -> std::path::PathBuf {
        home.join(".zcode/v2/tasks-index.sqlite")
    }

    /// hostdb owns the automations/tasks schema; the off-peak tables are created by the official
    /// desktop, so the fixture creates them the same way against the already-initialized db.
    fn seed(home: &std::path::Path) {
        std::fs::create_dir_all(home.join(".zcode/v2")).unwrap();
        let conn = rusqlite::Connection::open(database_path(home)).unwrap();
        conn.execute_batch(
            "CREATE TABLE IF NOT EXISTS off_peak_tasks (
               off_peak_task_id TEXT PRIMARY KEY, server_ticket_id TEXT, title TEXT NOT NULL,
               conversation_id TEXT, session_id TEXT, prompt TEXT NOT NULL,
               permission_mode TEXT NOT NULL, model TEXT, thought_level TEXT,
               model_selection TEXT, workspace_key TEXT NOT NULL, workspace_path TEXT NOT NULL,
               workspace_identity TEXT, project_id TEXT, host_id TEXT,
               additional_directories TEXT, target_task_id TEXT, status TEXT NOT NULL,
               queued_at INTEGER NOT NULL, started_at INTEGER, ended_at INTEGER,
               failure_reason TEXT, files_changed INTEGER, settled_at INTEGER,
               history_deleted_at INTEGER, registered_at INTEGER,
               schedulable INTEGER NOT NULL DEFAULT 0, queue_position INTEGER,
               next_poll_at INTEGER, claim_running INTEGER NOT NULL DEFAULT 0,
               claimed_at INTEGER, attempt_count INTEGER NOT NULL DEFAULT 0, last_error TEXT,
               created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL);",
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

    #[tokio::test]
    async fn offpeak_local_lifecycle_is_persisted_and_reported() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _, mut rx) = crate::test_support::test_host_with_bus(
            home.path().to_path_buf(),
            workspace.path().to_path_buf(),
        );
        // Initialise the desktop tasks-index schema through hostd, then add the off-peak rows
        // the official desktop would have written.
        let empty = host.offpeak_list(json!({})).await.unwrap();
        assert!(empty["tasks"].as_array().unwrap().is_empty());
        seed(home.path());

        let listed = host.offpeak_list(json!({})).await.unwrap();
        assert_eq!(listed["tasks"].as_array().unwrap().len(), 1);
        assert_eq!(listed["support"]["supported"], false);
        assert_eq!(listed["support"]["ticketService"], false);

        let paused = host
            .offpeak_pause(json!({ "offPeakTaskId": "off_1" }))
            .await
            .unwrap();
        assert_eq!(paused["task"]["status"], "paused");
        let resumed = host
            .offpeak_resume(json!({ "offPeakTaskId": "off_1" }))
            .await
            .unwrap();
        assert_eq!(resumed["task"]["status"], "queued");

        let updated = host
            .offpeak_update(json!({
                "offPeakTaskId": "off_1",
                "title": "Renamed",
                "modelSelection": { "providerId": "glm", "modelId": "glm-4.7" },
            }))
            .await
            .unwrap();
        assert_eq!(updated["task"]["title"], "Renamed");
        assert_eq!(updated["task"]["modelSelection"]["modelId"], "glm-4.7");

        let support = host.offpeak_support(json!({})).await.unwrap();
        assert_eq!(support["supported"], false);

        let deleted = host
            .offpeak_delete(json!({ "offPeakTaskId": "off_1" }))
            .await
            .unwrap();
        assert_eq!(deleted["deleted"], true);
        assert!(host.offpeak_list(json!({})).await.unwrap()["tasks"]
            .as_array()
            .unwrap()
            .is_empty());

        let mut reasons = Vec::new();
        while let Ok(frame) = rx.try_recv() {
            if frame.get("method").and_then(Value::as_str) == Some("evt.offpeak.updated") {
                reasons.push(
                    frame
                        .pointer("/params/reason")
                        .and_then(Value::as_str)
                        .unwrap_or_default()
                        .to_string(),
                );
            }
        }
        assert_eq!(reasons, vec!["paused", "resumed", "updated", "deleted"]);
    }

    #[tokio::test]
    async fn offpeak_refusals_are_explicit() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.offpeak_list(json!({})).await.unwrap();
        seed(home.path());

        let error = host
            .offpeak_pause(json!({ "offPeakTaskId": "missing" }))
            .await
            .unwrap_err();
        assert_eq!(error.code, error_codes::OFFPEAK_ERROR);
        assert_eq!(error.data.as_ref().unwrap()["code"], "offpeak.not-found");

        let error = host.offpeak_pause(json!({})).await.unwrap_err();
        assert_eq!(error.code, error_codes::INVALID_PARAMS);

        host.offpeak_pause(json!({ "offPeakTaskId": "off_1" }))
            .await
            .unwrap();
        let error = host
            .offpeak_pause(json!({ "offPeakTaskId": "off_1" }))
            .await
            .unwrap_err();
        assert_eq!(error.data.as_ref().unwrap()["code"], "offpeak.invalid-state");

        host.offpeak_delete(json!({ "offPeakTaskId": "off_1" }))
            .await
            .unwrap();
        let error = host
            .offpeak_update(json!({ "offPeakTaskId": "off_1", "title": "x" }))
            .await
            .unwrap_err();
        assert_eq!(error.data.as_ref().unwrap()["code"], "offpeak.not-found");
    }
}
