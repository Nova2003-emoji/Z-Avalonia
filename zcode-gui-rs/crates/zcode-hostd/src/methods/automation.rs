//! `automation.*` — cron automations stored in the desktop task index.
//!
//! Storage, schedule math and the dispatch watcher live in `zcode_core::automation`; this module
//! only validates parameters, maps storage errors to the domain error space and publishes the
//! `evt.automation.updated` / `evt.task.index` revisions the sidebar already consumes.

use std::path::PathBuf;
use std::sync::Arc;

use serde_json::{json, Value};
use zcode_core::automation;
use zcode_rpc::{error_codes, RpcError};

use crate::host::Host;
use crate::methods::{emit_task_index_all, string_param};

impl Host {
    pub(crate) async fn automation_list(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let filter = params
            .get("workspacePath")
            .and_then(Value::as_str)
            .filter(|path| !path.trim().is_empty())
            .map(|path| json!({ "workspacePath": path }));
        let rows = automation::list(&self.home, filter.as_ref()).map_err(automation_error)?;
        Ok(json!({ "automations": rows }))
    }

    pub(crate) async fn automation_create(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        if string_param(&params, "title").is_none() {
            return Err(RpcError::invalid_params("title is required"));
        }
        if string_param(&params, "prompt").is_none() {
            return Err(RpcError::invalid_params("prompt is required"));
        }
        let row =
            automation::create(&self.home, &params, &self.workspace).map_err(automation_error)?;
        let id = row
            .get("automationId")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string();
        self.emit_automation_updated(&id, "created");
        emit_task_index_all(self);
        Ok(json!({ "automation": row }))
    }

    pub(crate) async fn automation_update(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        require_id(&params)?;
        let row = automation::update(&self.home, &params)
            .map_err(automation_error)?
            .ok_or_else(|| automation_not_found(&params))?;
        let id = row
            .get("automationId")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string();
        self.emit_automation_updated(&id, "updated");
        emit_task_index_all(self);
        Ok(json!({ "automation": row }))
    }

    pub(crate) async fn automation_delete(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let id = require_id(&params)?;
        let deleted = automation::delete(&self.home, &id, Some(&params))
            .map_err(automation_error)?;
        if deleted {
            self.emit_automation_updated(&id, "deleted");
            emit_task_index_all(self);
        }
        Ok(json!({ "automationId": id, "deleted": deleted }))
    }

    pub(crate) async fn automation_pause(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.automation_set_enabled(params, false, "paused").await
    }

    pub(crate) async fn automation_resume(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.automation_set_enabled(params, true, "resumed").await
    }

    async fn automation_set_enabled(
        self: &Arc<Self>,
        params: Value,
        enabled: bool,
        reason: &str,
    ) -> Result<Value, RpcError> {
        let id = require_id(&params)?;
        let row = automation::set_enabled(&self.home, &id, enabled, Some(&params))
            .map_err(automation_error)?
            .ok_or_else(|| automation_not_found(&params))?;
        self.emit_automation_updated(&id, reason);
        emit_task_index_all(self);
        Ok(json!({ "automation": row }))
    }

    pub(crate) async fn automation_restart(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let id = require_id(&params)?;
        let row = automation::restart(&self.home, &id, Some(&params))
            .map_err(automation_error)?
            .ok_or_else(|| automation_not_found(&params))?;
        self.emit_automation_updated(&id, "restarted");
        emit_task_index_all(self);
        Ok(json!({ "automation": row }))
    }

    /// Manual trigger. The claim is only taken once an agent is ready, so a failed start leaves
    /// the automation claimable instead of parking it in `running`.
    pub(crate) async fn automation_run_now(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let id = require_id(&params)?;
        let workspace = self.automation_workspace(&id, &params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let Some(raw) = agent.raw_handle().map(std::sync::Arc::new) else {
            return Err(RpcError::domain(
                error_codes::AUTOMATION_ERROR,
                "automation.agent-unavailable",
                "automation.agent-unavailable",
                false,
                None,
            ));
        };
        let Some((automation, run)) =
            automation::claim_manual(&self.home, &id, Some(&params), automation::now_ms())
                .map_err(automation_error)?
        else {
            return Ok(json!({ "status": "duplicate", "automationId": id }));
        };
        let automation = self.complete_model_selection(&agent, automation);
        let run_id = run
            .get("runId")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string();
        let title = automation
            .get("title")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string();
        self.emit_automation_updated(&id, "run");
        let host = self.clone();
        let spawn_id = id.clone();
        let spawn_run_id = run_id.clone();
        tokio::spawn(async move {
            automation::dispatch_run(
                raw,
                host.home.clone(),
                automation,
                spawn_run_id.clone(),
                "manual".into(),
            )
            .await;
            host.after_automation_run(&spawn_id, &title, &spawn_run_id)
                .await;
        });
        Ok(json!({
            "status": "queued",
            "automationId": id,
            "runId": run_id,
        }))
    }

    pub(crate) async fn automation_runs(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let id = require_id(&params)?;
        let runs = automation::list_runs(&self.home, &id, Some(&params))
            .map_err(automation_error)?;
        Ok(json!({ "automationId": id, "runs": runs }))
    }

    pub(crate) async fn automation_delete_run(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let run_id = string_param(&params, "runId")
            .ok_or_else(|| RpcError::invalid_params("runId is required"))?;
        automation::delete_run(&self.home, &run_id).map_err(automation_error)?;
        Ok(json!({ "runId": run_id, "deleted": true }))
    }

    /// Fill a missing selection/reasoning level from the agent's preferred model. A bare
    /// `{providerId, modelId}` is rejected by agents whose model declares `optionSpecs`, so the
    /// saved selection must be completed before dispatch — never silently dropped.
    pub(crate) fn complete_model_selection(
        self: &Arc<Self>,
        agent: &Arc<dyn crate::supervisor::AgentApi>,
        automation: Value,
    ) -> Value {
        let Some(default) = self.default_model_selection(agent) else {
            return automation;
        };
        let mut automation = automation;
        let selection = automation
            .get("modelSelection")
            .filter(|value| value.is_object())
            .cloned();
        let Some(mut selection) = selection else {
            automation["modelSelection"] = default;
            return automation;
        };
        if selection.get("options").is_none() {
            let same_model = selection.get("providerId") == default.get("providerId")
                && selection.get("modelId") == default.get("modelId");
            if same_model {
                if let Some(options) = default.get("options") {
                    selection["options"] = options.clone();
                    automation["modelSelection"] = selection;
                }
            }
        }
        automation
    }

    /// The automation's own workspace, falling back to the request/default workspace. Resuming a
    /// run in the wrong folder would silently work on the wrong files, so the stored row wins.
    fn automation_workspace(&self, id: &str, params: &Value) -> Result<PathBuf, RpcError> {
        let row = automation::list(&self.home, None)
            .map_err(automation_error)?
            .into_iter()
            .find(|row| row.get("automationId").and_then(Value::as_str) == Some(id))
            .ok_or_else(|| automation_not_found(params))?;
        let path = row
            .get("workspacePath")
            .and_then(Value::as_str)
            .filter(|path| !path.trim().is_empty())
            .map(PathBuf::from)
            .unwrap_or_else(|| self.workspace.clone());
        Ok(path)
    }

}

fn require_id(params: &Value) -> Result<String, RpcError> {
    string_param(params, "automationId")
        .ok_or_else(|| RpcError::invalid_params("automationId is required"))
}

fn automation_not_found(params: &Value) -> RpcError {
    let id = params
        .get("automationId")
        .and_then(Value::as_str)
        .unwrap_or_default();
    RpcError::domain(
        error_codes::AUTOMATION_ERROR,
        format!("automation.not-found: {id}"),
        "automation.not-found",
        false,
        None,
    )
}

/// Storage text starts with a stable marker (`automation-limit`, `automation.not-found`) or is
/// free-form (cron validation). Only the marker becomes the domain code; the message is kept.
pub(crate) fn automation_error(error: String) -> RpcError {
    let code = if error.starts_with("[automation-limit]") {
        "automation.limit"
    } else if error.contains("not-found") {
        "automation.not-found"
    } else if error.contains("Invalid cron") || error.contains("Invalid schedule rule") {
        "automation.invalid-schedule"
    } else if error.contains("delayMinutes") || error.contains("Relative-delay") {
        "automation.invalid-delay"
    } else {
        "automation.storage"
    };
    RpcError::domain(
        if code == "automation.storage" {
            error_codes::STORAGE_ERROR
        } else {
            error_codes::AUTOMATION_ERROR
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

    #[tokio::test]
    async fn automation_crud_and_lifecycle_emit_events() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _, mut rx) = crate::test_support::test_host_with_bus(
            home.path().to_path_buf(),
            workspace.path().to_path_buf(),
        );

        let created = host
            .automation_create(json!({
                "title": "Morning",
                "prompt": "say hi",
                "cronExpr": "0 9 * * *",
                "workspacePath": workspace.path().to_string_lossy(),
            }))
            .await
            .unwrap();
        let id = created["automation"]["automationId"]
            .as_str()
            .unwrap()
            .to_string();
        assert_eq!(created["automation"]["lifecycleStatus"], "active");

        let listed = host.automation_list(json!({})).await.unwrap();
        assert_eq!(listed["automations"].as_array().unwrap().len(), 1);

        let paused = host
            .automation_pause(json!({ "automationId": id }))
            .await
            .unwrap();
        assert_eq!(paused["automation"]["enabled"], false);
        assert_eq!(paused["automation"]["lifecycleStatus"], "paused");

        let resumed = host
            .automation_resume(json!({ "automationId": id }))
            .await
            .unwrap();
        assert_eq!(resumed["automation"]["enabled"], true);

        let updated = host
            .automation_update(json!({ "automationId": id, "title": "Renamed" }))
            .await
            .unwrap();
        assert_eq!(updated["automation"]["title"], "Renamed");

        let runs = host
            .automation_runs(json!({ "automationId": id }))
            .await
            .unwrap();
        assert!(runs["runs"].as_array().unwrap().is_empty());

        let deleted = host
            .automation_delete(json!({ "automationId": id }))
            .await
            .unwrap();
        assert_eq!(deleted["deleted"], true);

        let mut reasons = Vec::new();
        while let Ok(frame) = rx.try_recv() {
            if frame.get("method").and_then(Value::as_str) == Some("evt.automation.updated") {
                reasons.push(
                    frame
                        .pointer("/params/reason")
                        .and_then(Value::as_str)
                        .unwrap_or_default()
                        .to_string(),
                );
            }
        }
        assert_eq!(
            reasons,
            vec!["created", "paused", "resumed", "updated", "deleted"]
        );
    }

    #[tokio::test]
    async fn automation_rejects_invalid_input() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let error = host.automation_create(json!({ "title": "x" })).await.unwrap_err();
        assert_eq!(error.code, error_codes::INVALID_PARAMS);

        let error = host
            .automation_create(json!({
                "title": "x",
                "prompt": "y",
                "cronExpr": "not a cron",
            }))
            .await
            .unwrap_err();
        assert_eq!(error.code, error_codes::AUTOMATION_ERROR);
        assert_eq!(error.data.as_ref().unwrap()["code"], "automation.invalid-schedule");

        let error = host
            .automation_update(json!({ "automationId": "automation-missing" }))
            .await
            .unwrap_err();
        assert_eq!(error.data.as_ref().unwrap()["code"], "automation.not-found");

        let error = host
            .automation_delete(json!({ "automationId": "automation-missing" }))
            .await
            .unwrap();
        assert_eq!(error["deleted"], false);
    }

    #[tokio::test]
    async fn run_now_without_a_dispatchable_agent_does_not_claim() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let created = host
            .automation_create(json!({
                "title": "Manual",
                "prompt": "run",
                "cronExpr": "0 9 * * *",
                "workspacePath": workspace.path().to_string_lossy(),
            }))
            .await
            .unwrap();
        let id = created["automation"]["automationId"].as_str().unwrap();

        // The test agent is an in-memory double without a raw handle: runNow must refuse before
        // claiming, leaving the automation claimable.
        let error = host
            .automation_run_now(json!({ "automationId": id }))
            .await
            .unwrap_err();
        assert_eq!(error.data.as_ref().unwrap()["code"], "automation.agent-unavailable");
        let listed = host.automation_list(json!({})).await.unwrap();
        assert_eq!(listed["automations"][0]["dispatchStatus"], "idle");
        assert_eq!(listed["automations"][0]["runCount"], 0);
    }
}
