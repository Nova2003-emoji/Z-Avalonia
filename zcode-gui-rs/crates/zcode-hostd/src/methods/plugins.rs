//! `plugins.*` — CLI-level plugin management (L1 scope, no Electron/WebView plugin UI).
//!
//! Every method is a thin, validated forward to the agent's `plugins/*` API, which already owns
//! the marketplace cache, the plugin roots and the enable/trust state. hostd contributes:
//! - the workspace reference (`{workspacePath, workspaceKey}`) the agent's strict schemas require;
//! - argument validation, so a missing marketplace / plugin id fails as `invalid params` instead
//!   of a zod error string from the agent;
//! - a longer timeout for install/update/marketplace mutations.
//!
//! Plugin *UI pages* (extension panels rendered inside the conversation) are intentionally not
//! emulated: they need a Chromium sandbox. `plugins/overview` still reports `capability`, and the
//! settings page prints that state verbatim.

use std::sync::Arc;

use serde_json::{json, Map, Value};
use zcode_rpc::RpcError;

use crate::host::{agent_error, Host};
use crate::methods::{bool_param, string_param};

/// Install/update/marketplace operations download and verify packages; the agent's own default
/// timeout is far too short for cold caches.
const PLUGIN_MUTATION_TIMEOUT_SECS: u64 = 300;

impl Host {
    pub(crate) async fn plugins_list(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.forward_plugins(&params, "plugins/list", &["configScope"]).await
    }

    pub(crate) async fn plugins_overview(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let mut value = self
            .forward_plugins(
                &params,
                "plugins/overview",
                &["configScope", "includeExtensionSummary"],
            )
            .await?;
        annotate_plugin_ui_sandbox(&mut value);
        Ok(value)
    }

    pub(crate) async fn plugins_reference_catalog(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.forward_plugins(&params, "plugins/referenceCatalog", &["sessionId"])
            .await
    }

    pub(crate) async fn plugins_describe(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        require(&params, "pluginName")?;
        require(&params, "marketplace")?;
        self.forward_plugins(&params, "plugins/describe", &["pluginName", "marketplace"])
            .await
    }

    pub(crate) async fn plugins_install(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        require(&params, "pluginName")?;
        require(&params, "marketplace")?;
        self.forward_plugins_mutation(
            &params,
            "plugins/install",
            &["pluginName", "marketplace", "scope", "dryRun", "operationId"],
        )
        .await
    }

    pub(crate) async fn plugins_uninstall(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        if string_param(&params, "pluginId").is_none()
            && string_param(&params, "pluginName").is_none()
        {
            return Err(RpcError::invalid_params(
                "plugins.uninstall requires pluginId or pluginName",
            ));
        }
        self.forward_plugins_mutation(
            &params,
            "plugins/uninstall",
            &["pluginId", "pluginName", "marketplace", "removeCache"],
        )
        .await
    }

    pub(crate) async fn plugins_update(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.forward_plugins_mutation(&params, "plugins/update", &["pluginId", "marketplace"])
            .await
    }

    pub(crate) async fn plugins_set_enabled(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        require(&params, "pluginId")?;
        if bool_param(&params, "enabled").is_none() {
            return Err(RpcError::invalid_params(
                "plugins.setEnabled requires enabled",
            ));
        }
        self.forward_plugins(
            &params,
            "plugins/setEnabled",
            &["pluginId", "enabled", "scope", "operationId"],
        )
        .await
    }

    pub(crate) async fn plugins_configure(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        require(&params, "pluginId")?;
        let options = params
            .get("options")
            .filter(|value| value.is_object())
            .ok_or_else(|| {
                RpcError::invalid_params("plugins.configure requires options (a JSON object)")
            })?;
        let mut forwarded = params.clone();
        forwarded["options"] = options.clone();
        self.forward_plugins(
            &forwarded,
            "plugins/configure",
            &["pluginId", "options", "clearOptionKeys", "scope", "dryRun"],
        )
        .await
    }

    pub(crate) async fn plugins_reset_config(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        require(&params, "pluginId")?;
        self.forward_plugins(&params, "plugins/resetConfig", &["pluginId", "scope"])
            .await
    }

    pub(crate) async fn plugins_validate(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.forward_plugins(
            &params,
            "plugins/validate",
            &["pluginName", "marketplace", "source"],
        )
        .await
    }

    pub(crate) async fn plugins_restore_builtin(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        require(&params, "pluginId")?;
        self.forward_plugins(&params, "plugins/restoreBuiltin", &["pluginId"])
            .await
    }

    pub(crate) async fn plugins_cancel_operation(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        require(&params, "operationId")?;
        // `plugins/cancelOperation` takes no workspace in the CLI schema.
        let agent = self.ensure_agent(&self.workspace).await?;
        let forwarded = json!({"operationId": string_param(&params, "operationId")});
        agent
            .request("plugins/cancelOperation", forwarded)
            .await
            .map_err(agent_error)
    }

    pub(crate) async fn plugins_marketplace_add(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        require(&params, "source")?;
        self.forward_plugins_mutation(
            &params,
            "plugins/marketplace/add",
            &["source", "dryRun", "operationId"],
        )
        .await
    }

    pub(crate) async fn plugins_marketplace_remove(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        require(&params, "marketplace")?;
        self.forward_plugins_mutation(
            &params,
            "plugins/marketplace/remove",
            &["marketplace"],
        )
        .await
    }

    pub(crate) async fn plugins_marketplace_update(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.forward_plugins_mutation(
            &params,
            "plugins/marketplace/update",
            &["marketplace", "operationId"],
        )
        .await
    }

    pub(crate) async fn plugins_workspace_trust(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        require(&params, "pluginRoot")?;
        let digest = require_digest(&params, "declarationDigest")?;
        let trusted = bool_param(&params, "trusted").ok_or_else(|| {
            RpcError::invalid_params("plugins.workspaceTrust requires trusted")
        })?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        agent
            .request(
                "plugins/workspaceTrust",
                json!({
                    "workspace": Host::workspace_shape(&workspace),
                    "pluginRoot": string_param(&params, "pluginRoot").unwrap_or_default(),
                    "declarationDigest": digest,
                    "trusted": trusted,
                }),
            )
            .await
            .map_err(agent_error)
    }

    /// Forward one `plugins/*` read with the workspace reference the CLI schema requires.
    async fn forward_plugins(
        self: &Arc<Self>,
        params: &Value,
        method: &str,
        fields: &[&str],
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let mut payload = Map::new();
        payload.insert("workspace".into(), Host::workspace_shape(&workspace));
        for field in fields {
            if let Some(value) = params.get(*field) {
                payload.insert((*field).to_string(), value.clone());
            }
        }
        agent
            .request(method, Value::Object(payload))
            .await
            .map_err(agent_error)
    }

    async fn forward_plugins_mutation(
        self: &Arc<Self>,
        params: &Value,
        method: &str,
        fields: &[&str],
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let mut payload = Map::new();
        payload.insert("workspace".into(), Host::workspace_shape(&workspace));
        for field in fields {
            if let Some(value) = params.get(*field) {
                payload.insert((*field).to_string(), value.clone());
            }
        }
        self.request_long(
            agent,
            method,
            Value::Object(payload),
            PLUGIN_MUTATION_TIMEOUT_SECS,
        )
        .await
    }
}

fn annotate_plugin_ui_sandbox(value: &mut Value) {
    let Some(object) = value.as_object_mut() else {
        return;
    };
    let entry = object
        .entry("capability".to_string())
        .or_insert_with(|| json!({ "supported": true }));
    if let Some(capability) = entry.as_object_mut() {
        capability.insert("uiSandboxSupported".to_string(), Value::Bool(false));
    }
}

fn require(params: &Value, key: &str) -> Result<(), RpcError> {
    match string_param(params, key) {
        Some(_) => Ok(()),
        None => Err(RpcError::invalid_params(format!("{key} is required"))),
    }
}

pub(crate) fn require_digest(params: &Value, key: &str) -> Result<String, RpcError> {
    let value = string_param(params, key)
        .ok_or_else(|| RpcError::invalid_params(format!("{key} is required")))?;
    if value.len() != 64 || !value.chars().all(|c| c.is_ascii_hexdigit()) {
        return Err(RpcError::invalid_params(format!(
            "{key} must be a 64-character sha256 hex digest"
        )));
    }
    Ok(value)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn list_passes_the_workspace_reference() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) =
            test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        // Warm the agent through a normal RPC so the mock factory has one live agent.
        let _ = host
            .session_create(json!({"workspacePath": workspace.path(), "draftSessionId": "s1"}))
            .await
            .unwrap();
        let agent = factory.agents()[0].clone();

        host.plugins_list(json!({"configScope": "user"})).await.unwrap();

        let sent = agent
            .requests
            .lock()
            .unwrap()
            .iter()
            .find(|(method, _)| method == "plugins/list")
            .cloned()
            .expect("plugins/list should be sent");
        assert_eq!(
            sent.1["workspace"]["workspacePath"],
            json!(workspace.path().to_string_lossy())
        );
        assert_eq!(sent.1["configScope"], "user");
    }

    #[tokio::test]
    async fn install_requires_a_marketplace() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) =
            test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host
            .plugins_install(json!({"pluginName": "pdf"}))
            .await
            .unwrap_err();
        assert_eq!(error.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }

    #[tokio::test]
    async fn workspace_trust_rejects_short_digests() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) =
            test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host
            .plugins_workspace_trust(json!({
                "pluginRoot": "plugins/pdf",
                "declarationDigest": "abc",
                "trusted": true,
            }))
            .await
            .unwrap_err();
        assert_eq!(error.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }

    #[test]
    fn overview_marks_ui_sandbox_unsupported() {
        let mut payload = json!({
            "marketplaces": [],
            "capability": { "supported": true }
        });
        annotate_plugin_ui_sandbox(&mut payload);
        assert_eq!(payload["capability"]["supported"], true);
        assert_eq!(payload["capability"]["uiSandboxSupported"], false);

        let mut without_cap = json!({ "marketplaces": [] });
        annotate_plugin_ui_sandbox(&mut without_cap);
        assert_eq!(without_cap["capability"]["supported"], true);
        assert_eq!(without_cap["capability"]["uiSandboxSupported"], false);
    }
}
