//! `session.goal` and `session.inputPrediction` (M6.4).
//!
//! `session/goal` is a strict agent request:
//! `{sessionId, action: show|set|replace|pause|resume|clear, objective?, inputId?,
//! expectedRevision?}`. The reply carries `{response, snapshot, startedTurn?}`; the caller
//! re-reads the conversation snapshot through the normal subscription.
//!
//! `v4/conversation/inputPrediction` takes `{sessionId, revision, draft?, requestId?}` and
//! returns `{decision, candidates:[{text, confidence}], topConfidence, requestId?}`.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::RpcError;

use crate::host::{agent_error, Host};
use crate::methods::string_param;

const GOAL_ACTIONS: &[&str] = &["show", "set", "replace", "pause", "resume", "clear"];

impl Host {
    pub(crate) async fn session_goal(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("session.goal: sessionId is required"))?;
        let action = string_param(&params, "action").unwrap_or_else(|| "show".into());
        if !GOAL_ACTIONS.contains(&action.as_str()) {
            return Err(RpcError::invalid_params(format!(
                "session.goal: action must be one of {}",
                GOAL_ACTIONS.join("|")
            )));
        }
        let mut payload = json!({ "sessionId": session_id, "action": action });
        if let Some(objective) = string_param(&params, "objective") {
            if action == "set" || action == "replace" {
                payload["objective"] = json!(objective);
            }
        }
        if action == "set" || action == "replace" {
            let objective = payload
                .get("objective")
                .and_then(Value::as_str)
                .map(str::trim)
                .unwrap_or_default();
            if objective.is_empty() {
                return Err(RpcError::invalid_params(
                    "session.goal: objective is required for set/replace",
                ));
            }
        }
        if let Some(value) = params.get("inputId").and_then(Value::as_str) {
            payload["inputId"] = json!(value);
        }
        if let Some(revision) = params.get("expectedRevision").and_then(Value::as_u64) {
            payload["expectedRevision"] = json!(revision);
        }
        agent
            .request("session/goal", payload)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn session_input_prediction(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let session_id = string_param(&params, "sessionId").ok_or_else(|| {
            RpcError::invalid_params("session.inputPrediction: sessionId is required")
        })?;
        let revision = params
            .get("revision")
            .and_then(Value::as_u64)
            .ok_or_else(|| {
                RpcError::invalid_params("session.inputPrediction: revision is required")
            })?;
        let mut payload = json!({ "sessionId": session_id, "revision": revision });
        if let Some(draft) = params.get("draft").and_then(Value::as_str) {
            // The agent caps the draft; reject something absurd before sending it on the wire.
            if draft.len() > 64 * 1024 {
                return Err(RpcError::invalid_params(
                    "session.inputPrediction: draft exceeds 64 KiB",
                ));
            }
            payload["draft"] = json!(draft);
        }
        if let Some(request_id) = params.get("requestId").and_then(Value::as_str) {
            payload["requestId"] = json!(request_id);
        }
        agent
            .request("v4/conversation/inputPrediction", payload)
            .await
            .map_err(agent_error)
    }
}

#[cfg(test)]
mod tests {
    use crate::test_support::test_host;
    use serde_json::json;

    #[tokio::test]
    async fn goal_actions_are_validated_and_forwarded() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();
        agent.respond(
            "session/goal",
            json!({"response":"Goal active","snapshot":{},"startedTurn":true}),
        );

        let shown = host
            .session_goal(json!({"sessionId": "s1", "action": "show"}))
            .await
            .unwrap();
        assert_eq!(shown["response"], "Goal active");
        let sent = agent.requests.lock().unwrap().last().cloned().unwrap();
        assert_eq!(sent.0, "session/goal");
        assert_eq!(sent.1["action"], "show");

        let set = host
            .session_goal(json!({
                "sessionId": "s1", "action": "set", "objective": "ship M6.4"
            }))
            .await
            .unwrap();
        assert_eq!(set["response"], "Goal active");
        assert_eq!(
            agent.requests.lock().unwrap().last().unwrap().1["objective"],
            "ship M6.4"
        );

        let missing = host
            .session_goal(json!({"sessionId": "s1", "action": "set"}))
            .await
            .unwrap_err();
        assert_eq!(missing.code, zcode_rpc::error_codes::INVALID_PARAMS);
        let unknown = host
            .session_goal(json!({"sessionId": "s1", "action": "explode"}))
            .await
            .unwrap_err();
        assert_eq!(unknown.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }

    #[tokio::test]
    async fn input_prediction_requires_revision_and_forwards_candidates() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();
        agent.respond(
            "v4/conversation/inputPrediction",
            json!({
                "decision":"suggest",
                "candidates":[{"text":"run the tests","confidence":0.8}],
                "topConfidence":0.8
            }),
        );
        let predicted = host
            .session_input_prediction(json!({
                "sessionId": "s1", "revision": 4, "draft": "run the", "requestId": "p1"
            }))
            .await
            .unwrap();
        assert_eq!(predicted["candidates"][0]["text"], "run the tests");
        let sent = agent.requests.lock().unwrap().last().cloned().unwrap();
        assert_eq!(sent.0, "v4/conversation/inputPrediction");
        assert_eq!(sent.1["revision"], 4);
        assert_eq!(sent.1["draft"], "run the");
        assert_eq!(sent.1["requestId"], "p1");

        let missing = host
            .session_input_prediction(json!({"sessionId": "s1"}))
            .await
            .unwrap_err();
        assert_eq!(missing.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }
}
