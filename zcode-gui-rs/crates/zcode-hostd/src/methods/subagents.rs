//! `subagents.*` — built-in/User/workspace/plugin subagent management over
//! `zcode_core::subagents`. Save/delete keep the audited containment checks (no file outside
//! `~/.zcode/agents` or `<ws>/.zcode/agents` can be touched); plugin agents stay read-only.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::{error_codes, RpcError, SubagentsListResult};

use crate::host::Host;
use crate::methods::string_param;

impl Host {
    pub(crate) async fn subagents_list(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        self.subagents_result(&params)
    }

    pub(crate) async fn subagents_save(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        if params
            .get("config")
            .filter(|value| value.is_object())
            .is_none()
        {
            return Err(RpcError::invalid_params("config is required"));
        }
        // `filePath` is the current on-disk file when editing; map it to the core's
        // `oldFilePath` so a rename removes the old file instead of orphaning it.
        let mut request = params.clone();
        if request.get("oldFilePath").is_none() {
            if let Some(path) = string_param(&params, "filePath") {
                request["oldFilePath"] = json!(path);
            }
        }
        let method = if request.get("oldFilePath").is_some() {
            "updateAgent"
        } else {
            "createAgent"
        };
        self.subagents_dispatch(&request, method)?;
        self.subagents_result(&params)
    }

    pub(crate) async fn subagents_delete(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.subagents_dispatch(&params, "deleteAgent")?;
        self.subagents_result(&params)
    }

    pub(crate) async fn subagents_set_enabled(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.subagents_dispatch(&params, "setEnabled")?;
        self.subagents_result(&params)
    }

    pub(crate) async fn subagents_set_built_in_model_override(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.subagents_dispatch(&params, "setBuiltInModelOverride")?;
        self.subagents_result(&params)
    }

    fn subagents_workspace(&self, params: &Value) -> String {
        string_param(params, "workspacePath")
            .unwrap_or_else(|| self.workspace.to_string_lossy().to_string())
    }

    fn subagents_dispatch(&self, params: &Value, method: &str) -> Result<Value, RpcError> {
        let workspace = self.subagents_workspace(params);
        zcode_core::subagents::dispatch(&self.home, &workspace, method, params).map_err(|error| {
            RpcError::domain(
                error_codes::SUBAGENT_ERROR,
                error,
                "subagents.error",
                false,
                None,
            )
        })
    }

    fn subagents_result(&self, params: &Value) -> Result<Value, RpcError> {
        let listed = self.subagents_dispatch(params, "list")?;
        let value = SubagentsListResult {
            agents: array(listed.get("agents")),
            plugin_agents: array(listed.get("pluginAgents")),
            capability: listed
                .get("capability")
                .cloned()
                .unwrap_or_else(|| json!({"userScopeAvailable": true})),
            diagnostics: array(listed.get("diagnostics")),
        };
        serde_json::to_value(value)
            .map_err(|error| RpcError::internal(format!("subagents encode: {error}")))
    }
}

fn array(value: Option<&Value>) -> Vec<Value> {
    value.and_then(Value::as_array).cloned().unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    fn config(name: &str) -> Value {
        json!({
            "name": name,
            "description": "test agent",
            "systemPrompt": "You are a test agent.",
            "tools": ["Read"],
            "color": "blue",
            "maxTurns": 5,
        })
    }

    #[tokio::test]
    async fn create_toggle_delete_and_builtin_override_round_trip() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let created = host
            .subagents_save(json!({"config": config("review-bot"), "scope": "user"}))
            .await
            .unwrap();
        let created: SubagentsListResult = serde_json::from_value(created).unwrap();
        let agent = created
            .agents
            .iter()
            .find(|agent| agent["name"] == "review-bot")
            .unwrap();
        let id = agent["id"].as_str().unwrap().to_string();
        let path = agent["path"].as_str().unwrap().to_string();
        assert!(std::path::Path::new(&path).is_file());

        let toggled = host
            .subagents_set_enabled(json!({"agentId": id, "enabled": false}))
            .await
            .unwrap();
        let toggled: SubagentsListResult = serde_json::from_value(toggled).unwrap();
        assert_eq!(
            toggled
                .agents
                .iter()
                .find(|agent| agent["id"] == json!(id))
                .unwrap()["enabled"],
            json!(false)
        );

        let overridden = host
            .subagents_set_built_in_model_override(json!({
                "agentName": "general-purpose",
                "modelSelection": {"providerId": "glm", "modelId": "glm-4.6"},
            }))
            .await
            .unwrap();
        let overridden: SubagentsListResult = serde_json::from_value(overridden).unwrap();
        assert_eq!(
            overridden
                .agents
                .iter()
                .find(|agent| agent["name"] == "general-purpose")
                .unwrap()["modelSelection"]["modelId"],
            "glm-4.6"
        );

        host.subagents_delete(json!({"filePath": path, "agentId": id}))
            .await
            .unwrap();
        assert!(!std::path::Path::new(&path).exists());
    }

    #[tokio::test]
    async fn delete_outside_the_agent_roots_is_refused() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let outside = home.path().join("outside.md");
        std::fs::write(&outside, "x").unwrap();
        let error = host
            .subagents_delete(json!({"filePath": outside.to_string_lossy()}))
            .await
            .unwrap_err();
        assert_eq!(error.code, error_codes::SUBAGENT_ERROR);
        assert!(outside.is_file(), "the outside file must survive");
    }
}
