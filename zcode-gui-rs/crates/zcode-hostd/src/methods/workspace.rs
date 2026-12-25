//! `workspace.updatePreferences` and `workspace.updateDynamicWorkflowPolicy` (M6.4).
//!
//! The official desktop splits workspace interaction preferences across three strict agent
//! requests; this surface batches whichever fields the caller sent:
//!
//! * `workspace/updateInteractionPreferences {workspace, preferences:{askUserQuestionAutoResolutionEnabled}}`
//! * `workspace/updateModelIoPreferences     {workspace, preferences:{fullRetentionEnabled}}`
//! * `workspace/updateOffPeakToolPolicy      {workspace, enabled}`
//! * `workspace/updateDynamicWorkflowPolicy  {workspace, enabled, mode?}`
//!
//! Reply language is read back through `session/readReplyLanguage {sessionId}` when a session is
//! supplied, so the settings page can show the effective language without another round-trip.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::RpcError;

use crate::host::{agent_error, Host};
use crate::methods::{bool_param, string_param};

const DWF_MODES: &[&str] = &["disabled", "onDemand", "alwaysOn"];

impl Host {
    pub(crate) async fn workspace_update_dynamic_workflow_policy(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let enabled = bool_param(&params, "enabled").ok_or_else(|| {
            RpcError::invalid_params("workspace.updateDynamicWorkflowPolicy: enabled is required")
        })?;
        let mut payload = json!({
            "workspace": Host::workspace_shape(&workspace),
            "enabled": enabled,
        });
        if let Some(mode) = string_param(&params, "mode") {
            if !DWF_MODES.contains(&mode.as_str()) {
                return Err(RpcError::invalid_params(format!(
                    "workspace.updateDynamicWorkflowPolicy: mode must be {}",
                    DWF_MODES.join("|")
                )));
            }
            payload["mode"] = json!(mode);
        }
        let result = agent
            .request("workspace/updateDynamicWorkflowPolicy", payload)
            .await
            .map_err(agent_error)?;
        Ok(json!({
            "enabled": result.get("enabled").cloned().unwrap_or(json!(enabled)),
            "mode": if enabled { result.get("mode").cloned().unwrap_or(Value::Null) } else { Value::Null },
            "workspace": result.get("workspace").cloned().unwrap_or(Value::Null),
        }))
    }

    pub(crate) async fn workspace_update_preferences(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let shape = Host::workspace_shape(&workspace);

        let mut applied: Vec<&str> = Vec::new();
        let mut result = json!({});

        if let Some(enabled) = bool_param(&params, "askUserQuestionAutoResolutionEnabled") {
            let value = agent
                .request(
                    "workspace/updateInteractionPreferences",
                    json!({
                        "workspace": shape,
                        "preferences": {"askUserQuestionAutoResolutionEnabled": enabled},
                    }),
                )
                .await
                .map_err(agent_error)?;
            result["interaction"] = value;
            applied.push("interaction");
        }

        if let Some(enabled) = bool_param(&params, "fullRetentionEnabled") {
            let value = agent
                .request(
                    "workspace/updateModelIoPreferences",
                    json!({
                        "workspace": shape,
                        "preferences": {"fullRetentionEnabled": enabled},
                    }),
                )
                .await
                .map_err(agent_error)?;
            result["modelIo"] = value;
            applied.push("modelIo");
        }

        if let Some(enabled) = bool_param(&params, "offPeakToolEnabled") {
            let value = agent
                .request(
                    "workspace/updateOffPeakToolPolicy",
                    json!({"workspace": shape, "enabled": enabled}),
                )
                .await
                .map_err(agent_error)?;
            result["offPeak"] = value;
            applied.push("offPeak");
        }

        if let Some(enabled) = bool_param(&params, "dynamicWorkflowEnabled") {
            let mut payload = json!({"workspace": shape, "enabled": enabled});
            if let Some(mode) = string_param(&params, "dynamicWorkflowMode") {
                if !DWF_MODES.contains(&mode.as_str()) {
                    return Err(RpcError::invalid_params(format!(
                        "workspace.updatePreferences: dynamicWorkflowMode must be {}",
                        DWF_MODES.join("|")
                    )));
                }
                payload["mode"] = json!(mode);
            }
            let value = agent
                .request("workspace/updateDynamicWorkflowPolicy", payload)
                .await
                .map_err(agent_error)?;
            result["dynamicWorkflow"] = value;
            applied.push("dynamicWorkflow");
        }

        let mut reply_language = Value::Null;
        if let Some(session_id) = string_param(&params, "sessionId") {
            if let Ok(value) = agent
                .request("session/readReplyLanguage", json!({"sessionId": session_id}))
                .await
            {
                reply_language = value
                    .get("replyLanguage")
                    .or_else(|| value.get("language"))
                    .cloned()
                    .unwrap_or(Value::Null);
            }
        }

        if applied.is_empty() && reply_language.is_null() {
            return Err(RpcError::invalid_params(
                "workspace.updatePreferences: provide at least one preference or sessionId",
            ));
        }

        Ok(json!({
            "applied": applied,
            "results": result,
            "replyLanguage": reply_language,
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn batches_each_preference_and_reads_reply_language() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();
        agent.respond(
            "workspace/updateInteractionPreferences",
            json!({"askUserQuestionAutoResolutionEnabled": false, "snoozedInteractionCount": 0}),
        );
        agent.respond(
            "workspace/updateModelIoPreferences",
            json!({"fullRetentionEnabled": true, "updatedSessionCount": 1}),
        );
        agent.respond("workspace/updateOffPeakToolPolicy", json!({"enabled": true}));
        agent.respond(
            "workspace/updateDynamicWorkflowPolicy",
            json!({"enabled": true, "mode": "onDemand"}),
        );
        agent.respond("session/readReplyLanguage", json!({"replyLanguage": "zh-CN"}));

        let value = host
            .workspace_update_preferences(json!({
                "askUserQuestionAutoResolutionEnabled": false,
                "fullRetentionEnabled": true,
                "offPeakToolEnabled": true,
                "dynamicWorkflowEnabled": true,
                "dynamicWorkflowMode": "onDemand",
                "sessionId": "s1",
            }))
            .await
            .unwrap();
        assert_eq!(value["applied"].as_array().unwrap().len(), 4);
        assert_eq!(value["replyLanguage"], "zh-CN");
        assert_eq!(value["results"]["dynamicWorkflow"]["mode"], "onDemand");

        let requests = agent.requests.lock().unwrap().clone();
        let names: Vec<&str> = requests.iter().map(|(name, _)| name.as_str()).collect();
        assert!(names.contains(&"workspace/updateInteractionPreferences"));
        assert!(names.contains(&"workspace/updateModelIoPreferences"));
        assert!(names.contains(&"workspace/updateOffPeakToolPolicy"));
        assert!(names.contains(&"workspace/updateDynamicWorkflowPolicy"));
        assert!(names.contains(&"session/readReplyLanguage"));
    }

    #[tokio::test]
    async fn rejects_empty_patch_and_bad_dwf_mode() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let empty = host.workspace_update_preferences(json!({})).await.unwrap_err();
        assert_eq!(empty.code, zcode_rpc::error_codes::INVALID_PARAMS);
        let bad = host
            .workspace_update_preferences(json!({
                "dynamicWorkflowEnabled": true, "dynamicWorkflowMode": "sometimes"
            }))
            .await
            .unwrap_err();
        assert_eq!(bad.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }

    #[tokio::test]
    async fn dynamic_workflow_policy_validates_mode() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.ensure_agent(workspace.path()).await.unwrap();
        factory.agents()[0].respond(
            "workspace/updateDynamicWorkflowPolicy",
            json!({"enabled": true, "mode": "alwaysOn"}),
        );
        let value = host
            .workspace_update_dynamic_workflow_policy(json!({
                "enabled": true, "mode": "alwaysOn"
            }))
            .await
            .unwrap();
        assert_eq!(value["mode"], "alwaysOn");
        let bad = host
            .workspace_update_dynamic_workflow_policy(json!({"enabled": true, "mode": "x"}))
            .await
            .unwrap_err();
        assert_eq!(bad.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }
}
