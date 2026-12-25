//! `workflows.*` and `session.workflowRun*` (M6.4).
//!
//! Saved dynamic workflows live in the agent's project/global workflow directory; the agent owns
//! parsing and the script format. hostd only validates the envelope, injects the workspace object
//! its strict schemas require (`{workspacePath, workspaceKey}`), and forwards the call. Run
//! inspection uses the v4 conversation gateway (`v4/conversation/workflowRun*`).

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::RpcError;

use crate::host::{agent_error, Host};
use crate::methods::{bool_param, string_param};

const MAX_RUNS_LIMIT: u64 = 50;

impl Host {
    pub(crate) async fn workflows_list(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) = self.workflow_agent(&params).await?;
        let mut payload = json!({"workspace": Host::workspace_shape(&workspace)});
        copy_string(&params, &mut payload, "scope");
        agent
            .request("workflows/list", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn workflows_get(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) = self.workflow_agent(&params).await?;
        let name = require_name(&params, "workflows.get")?;
        let mut payload = json!({
            "workspace": Host::workspace_shape(&workspace),
            "name": name,
        });
        copy_string(&params, &mut payload, "scope");
        agent
            .request("workflows/get", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn workflows_save(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) = self.workflow_agent(&params).await?;
        let name = require_name(&params, "workflows.save")?;
        let run_id = string_param(&params, "runId")
            .ok_or_else(|| RpcError::invalid_params("workflows.save: runId is required"))?;
        let meta = params
            .get("meta")
            .filter(|value| value.is_object())
            .cloned()
            .ok_or_else(|| {
                RpcError::invalid_params("workflows.save: meta must be an object {description, whenToUse?, args?}")
            })?;
        let mut payload = json!({
            "workspace": Host::workspace_shape(&workspace),
            "runId": run_id,
            "name": name,
            "meta": meta,
        });
        copy_string(&params, &mut payload, "scope");
        if let Some(overwrite) = bool_param(&params, "overwrite") {
            payload["overwrite"] = json!(overwrite);
        }
        agent
            .request("workflows/save", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn workflows_delete(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) = self.workflow_agent(&params).await?;
        let name = require_name(&params, "workflows.delete")?;
        let mut payload = json!({
            "workspace": Host::workspace_shape(&workspace),
            "name": name,
        });
        copy_string(&params, &mut payload, "scope");
        agent
            .request("workflows/delete", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn workflows_move(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) = self.workflow_agent(&params).await?;
        let name = require_name(&params, "workflows.move")?;
        let payload = json!({
            "workspace": Host::workspace_shape(&workspace),
            "name": name,
        });
        agent
            .request("workflows/move", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn workflows_update_meta(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) = self.workflow_agent(&params).await?;
        let name = require_name(&params, "workflows.updateMeta")?;
        let meta = params
            .get("meta")
            .filter(|value| value.is_object())
            .cloned()
            .ok_or_else(|| {
                RpcError::invalid_params("workflows.updateMeta: meta must be an object")
            })?;
        let mut payload = json!({
            "workspace": Host::workspace_shape(&workspace),
            "name": name,
            "meta": meta,
        });
        copy_string(&params, &mut payload, "scope");
        agent
            .request("workflows/updateMeta", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn workflows_runs(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) = self.workflow_agent(&params).await?;
        let limit = params
            .get("limit")
            .and_then(Value::as_u64)
            .unwrap_or(MAX_RUNS_LIMIT)
            .clamp(1, MAX_RUNS_LIMIT);
        let mut payload = json!({
            "workspace": Host::workspace_shape(&workspace),
            "limit": limit,
        });
        copy_string(&params, &mut payload, "name");
        copy_string(&params, &mut payload, "scope");
        agent
            .request("workflows/runs", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn workflows_for_run(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) = self.workflow_agent(&params).await?;
        let run_id = string_param(&params, "runId")
            .ok_or_else(|| RpcError::invalid_params("workflows.forRun: runId is required"))?;
        let mut payload = json!({
            "workspace": Host::workspace_shape(&workspace),
            "runId": run_id,
        });
        if let Some(candidates) = params.get("candidates").filter(|value| value.is_array()) {
            payload["candidates"] = candidates.clone();
        }
        agent
            .request("workflows/forRun", payload)
            .await
            .map_err(agent_error)
    }

    async fn workflow_agent(
        self: &Arc<Self>,
        params: &Value,
    ) -> Result<(Arc<dyn crate::supervisor::AgentApi>, std::path::PathBuf), RpcError> {
        let workspace = self.workspace_from_params(params)?;
        let agent = self.ensure_agent(&workspace).await?;
        Ok((agent, workspace))
    }

    // ── v4 conversation workflow-run inspection ─────────────────────────────────────────

    pub(crate) async fn session_workflow_runs(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let session_id = require_session(&params, "session.workflowRuns")?;
        let mut payload = json!({
            "workspace": Host::workspace_shape(&workspace),
            "sessionId": session_id,
        });
        if let Some(limit) = params.get("limit").and_then(Value::as_u64) {
            payload["limit"] = json!(limit.clamp(1, 200));
        }
        agent
            .request("v4/conversation/workflowRuns", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn session_workflow_run_events(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) = self.workflow_run_agent(&params).await?;
        let mut payload = run_payload(&workspace, &params, "session.workflowRunEvents")?;
        if let Some(after) = params.get("afterSequence").and_then(Value::as_u64) {
            payload["afterSequence"] = json!(after);
        }
        if let Some(limit) = params.get("limit").and_then(Value::as_u64) {
            payload["limit"] = json!(limit.clamp(1, 500));
        }
        agent
            .request("v4/conversation/workflowRunEvents", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn session_workflow_run_artifacts(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) =
            self.workflow_run_agent(&params).await?;
        let payload = run_payload(&workspace, &params, "session.workflowRunArtifacts")?;
        agent
            .request("v4/conversation/workflowRunArtifacts", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn session_workflow_run_artifact_read(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) =
            self.workflow_run_agent(&params).await?;
        let mut payload = run_payload(&workspace, &params, "session.workflowRunArtifactRead")?;
        copy_string(&params, &mut payload, "artifactId");
        if let Some(version) = params.get("version").and_then(Value::as_u64) {
            payload["version"] = json!(version);
        }
        agent
            .request("v4/conversation/workflowRunArtifactRead", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn session_workflow_run_node_result(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let (agent, workspace) =
            self.workflow_run_agent(&params).await?;
        let mut payload = run_payload(&workspace, &params, "session.workflowRunNodeResult")?;
        copy_string(&params, &mut payload, "nodeId");
        agent
            .request("v4/conversation/workflowRunNodeResult", payload)
            .await
            .map_err(agent_error)
    }

    async fn workflow_run_agent(
        self: &Arc<Self>,
        params: &Value,
    ) -> Result<(Arc<dyn crate::supervisor::AgentApi>, std::path::PathBuf), RpcError> {
        let workspace = self.workspace_from_params(params)?;
        let agent = self.ensure_agent(&workspace).await?;
        Ok((agent, workspace))
    }
}

fn run_payload(workspace: &std::path::Path, params: &Value, method: &str) -> Result<Value, RpcError> {
    let session_id = require_session(params, method)?;
    let run_id = string_param(params, "runId")
        .ok_or_else(|| RpcError::invalid_params(format!("{method}: runId is required")))?;
    Ok(json!({
        "workspace": Host::workspace_shape(workspace),
        "sessionId": session_id,
        "runId": run_id,
    }))
}

fn require_session(params: &Value, method: &str) -> Result<String, RpcError> {
    string_param(params, "sessionId")
        .ok_or_else(|| RpcError::invalid_params(format!("{method}: sessionId is required")))
}

fn require_name(params: &Value, method: &str) -> Result<String, RpcError> {
    string_param(params, "name")
        .ok_or_else(|| RpcError::invalid_params(format!("{method}: name is required")))
}

fn copy_string(source: &Value, target: &mut Value, key: &str) {
    if let Some(value) = source.get(key).and_then(Value::as_str) {
        if let Some(map) = target.as_object_mut() {
            map.insert(key.to_string(), json!(value));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn list_and_get_inject_the_workspace_object() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();
        agent.respond(
            "workflows/list",
            json!({"workflows":[{"name":"deploy","scope":"project"}],"invalid":[],"dir":"/tmp/w"}),
        );
        agent.respond(
            "workflows/get",
            json!({"ok":true,"name":"deploy","scope":"project","path":"/tmp/w/deploy.js","meta":{"description":"d"},"script":"x"}),
        );

        let listed = host.workflows_list(json!({"scope": "project"})).await.unwrap();
        assert_eq!(listed["workflows"][0]["name"], "deploy");
        let sent = agent.requests.lock().unwrap().last().cloned().unwrap();
        assert_eq!(sent.0, "workflows/list");
        assert_eq!(sent.1["scope"], "project");
        assert!(sent.1["workspace"]["workspacePath"].as_str().is_some());

        let got = host.workflows_get(json!({"name": "deploy"})).await.unwrap();
        assert_eq!(got["script"], "x");
        let sent = agent.requests.lock().unwrap().last().cloned().unwrap();
        assert_eq!(sent.0, "workflows/get");
        assert_eq!(sent.1["name"], "deploy");
    }

    #[tokio::test]
    async fn mutations_validate_required_fields() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let missing_name = host.workflows_get(json!({})).await.unwrap_err();
        assert_eq!(missing_name.code, zcode_rpc::error_codes::INVALID_PARAMS);
        let missing_run = host.workflows_save(json!({"name": "x"})).await.unwrap_err();
        assert_eq!(missing_run.code, zcode_rpc::error_codes::INVALID_PARAMS);
        let missing_meta = host
            .workflows_update_meta(json!({"name": "x"}))
            .await
            .unwrap_err();
        assert_eq!(missing_meta.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }

    #[tokio::test]
    async fn run_inspection_uses_the_v4_gateway() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();
        agent.respond(
            "v4/conversation/workflowRuns",
            json!({"runs":[{"runId":"run-1","status":"completed"}]}),
        );
        agent.respond(
            "v4/conversation/workflowRunEvents",
            json!({"events":[{"sequence":1,"type":"start"}]}),
        );
        agent.respond(
            "v4/conversation/workflowRunArtifacts",
            json!({"artifacts":[{"id":"art-1","kind":"file"}]}),
        );
        agent.respond(
            "v4/conversation/workflowRunArtifactRead",
            json!({"artifactId":"art-1","content":"hello"}),
        );
        agent.respond(
            "v4/conversation/workflowRunNodeResult",
            json!({"nodeId":"n1","status":"completed"}),
        );

        let runs = host
            .session_workflow_runs(json!({"sessionId": "s1", "limit": 999}))
            .await
            .unwrap();
        assert_eq!(runs["runs"][0]["runId"], "run-1");
        let sent = agent.requests.lock().unwrap().last().cloned().unwrap();
        assert_eq!(sent.1["workspace"]["workspacePath"].as_str(), workspace.path().to_str());
        assert_eq!(sent.1["sessionId"], "s1");
        assert_eq!(sent.1["limit"], 200);

        let events = host
            .session_workflow_run_events(json!({
                "sessionId": "s1", "runId": "run-1", "afterSequence": 0, "limit": 10
            }))
            .await
            .unwrap();
        assert_eq!(events["events"][0]["type"], "start");
        let artifacts = host
            .session_workflow_run_artifacts(json!({"sessionId": "s1", "runId": "run-1"}))
            .await
            .unwrap();
        assert_eq!(artifacts["artifacts"][0]["id"], "art-1");
        let read = host
            .session_workflow_run_artifact_read(json!({
                "sessionId": "s1", "runId": "run-1", "artifactId": "art-1", "version": 2
            }))
            .await
            .unwrap();
        assert_eq!(read["content"], "hello");
        let node = host
            .session_workflow_run_node_result(json!({
                "sessionId": "s1", "runId": "run-1", "nodeId": "n1"
            }))
            .await
            .unwrap();
        assert_eq!(node["nodeId"], "n1");
        let missing = host
            .session_workflow_run_events(json!({"sessionId": "s1"}))
            .await
            .unwrap_err();
        assert_eq!(missing.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }
}
