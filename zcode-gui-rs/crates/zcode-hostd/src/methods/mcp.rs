//! `mcp.*` — user/project MCP server management over the audited `zcode_core::mcp` merge
//! service. Every write is a read-merge-write of the single server map, so unrelated keys in
//! the same config file (and unrelated servers) are preserved byte-for-byte in meaning.

use std::path::{Path, PathBuf};
use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::{error_codes, McpListResult, McpServerEntry, RpcError};

use crate::host::Host;
use crate::methods::{bool_param, string_param};

impl Host {
    pub(crate) async fn mcp_list(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        self.mcp_result(&params)
    }

    pub(crate) async fn mcp_save(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let name = string_param(&params, "name")
            .ok_or_else(|| RpcError::invalid_params("name is required"))?;
        let config = params
            .get("config")
            .cloned()
            .ok_or_else(|| RpcError::invalid_params("config is required"))?;
        if !config.is_object() {
            return Err(mcp_error("mcp.save: config must be an object"));
        }
        let request = self.scoped_mcp_request(&params, "upsert", &name)?;
        let mut request = request;
        request["config"] = config;
        zcode_core::mcp::save(&self.home, &request).map_err(mcp_error)?;
        self.mcp_result(&params)
    }

    pub(crate) async fn mcp_delete(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let name = string_param(&params, "name")
            .ok_or_else(|| RpcError::invalid_params("name is required"))?;
        let request = self.scoped_mcp_request(&params, "delete", &name)?;
        zcode_core::mcp::save(&self.home, &request).map_err(mcp_error)?;
        self.mcp_result(&params)
    }

    pub(crate) async fn mcp_set_enabled(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let name = string_param(&params, "name")
            .ok_or_else(|| RpcError::invalid_params("name is required"))?;
        let enabled = bool_param(&params, "enabled")
            .ok_or_else(|| RpcError::invalid_params("enabled is required"))?;
        let mut request = self.scoped_mcp_request(&params, "set-enabled", &name)?;
        request["enabled"] = json!(enabled);
        let source = string_param(&params, "source").unwrap_or_else(|| "zcode".to_string());
        let scope = if request.get("projectPath").is_some() {
            "project"
        } else {
            "user"
        };
        request["location"] = json!({"source": source, "scope": scope});
        zcode_core::mcp::save(&self.home, &request).map_err(mcp_error)?;
        self.mcp_result(&params)
    }

    fn mcp_result(&self, params: &Value) -> Result<Value, RpcError> {
        let workspace = string_param(params, "workspacePath")
            .unwrap_or_else(|| self.default_workspace_string());
        let loaded = zcode_core::mcp::load(
            &self.home,
            &workspace,
            &json!({"workspacePath": &workspace}),
        )
        .map_err(mcp_error)?;
        let servers = mcp_entries(&loaded);
        encode(McpListResult { servers })
    }

    /// Build the `zcode_core::mcp::save` request for one server, validating the project path
    /// against the projects this host actually knows (a client cannot point writes at an
    /// arbitrary directory).
    fn scoped_mcp_request(
        &self,
        params: &Value,
        action: &str,
        name: &str,
    ) -> Result<Value, RpcError> {
        let mut request = json!({"action": action, "name": name});
        if let Some(source) = string_param(params, "source") {
            request["source"] = json!(source);
        }
        if let Some(project) = string_param(params, "projectPath") {
            let path = self.known_project_path(&project)?;
            request["projectPath"] = json!(path.to_string_lossy());
        }
        Ok(request)
    }

    fn known_project_path(&self, project: &str) -> Result<PathBuf, RpcError> {
        let candidate = Path::new(project);
        if !candidate.is_absolute() {
            return Err(mcp_error("projectPath must be absolute"));
        }
        let normalized = normalize_path(candidate);
        let known = zcode_core::hostdb::read_projects(&self.home, true)
            .unwrap_or_default()
            .iter()
            .flat_map(|project| {
                project
                    .get("roots")
                    .and_then(Value::as_array)
                    .into_iter()
                    .flatten()
                    .filter_map(|root| root.get("rootPath").and_then(Value::as_str))
                    .map(|path| normalize_path(Path::new(path)))
                    .collect::<Vec<_>>()
            })
            .chain(std::iter::once(normalize_path(&self.workspace)))
            .any(|root| root == normalized);
        if !known {
            return Err(mcp_error(format!(
                "projectPath is not a known project root: {project}"
            )));
        }
        Ok(candidate.to_path_buf())
    }

    fn default_workspace_string(&self) -> String {
        self.workspace.to_string_lossy().to_string()
    }
}

fn normalize_path(path: &Path) -> String {
    zcode_core::pathutil::normalize(path)
        .trim_end_matches(['/', '\\'])
        .to_string()
}

fn mcp_entries(loaded: &Value) -> Vec<McpServerEntry> {
    loaded
        .get("servers")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
        .map(|record| {
            let scope = record
                .pointer("/location/scope")
                .and_then(Value::as_str)
                .unwrap_or("user")
                .to_string();
            McpServerEntry {
                name: record
                    .get("name")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string(),
                enabled: record
                    .get("enabled")
                    .and_then(Value::as_bool)
                    .unwrap_or(true),
                scope,
                source: record
                    .pointer("/location/source")
                    .and_then(Value::as_str)
                    .unwrap_or("zcode")
                    .to_string(),
                config: record.get("config").cloned().unwrap_or(Value::Null),
                file_path: record
                    .pointer("/file/filePath")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string(),
                project_path: record
                    .pointer("/location/projectPath")
                    .and_then(Value::as_str)
                    .map(String::from),
                read_only: false,
            }
        })
        .collect()
}

fn mcp_error(error: impl Into<String>) -> RpcError {
    RpcError::domain(error_codes::MCP_ERROR, error, "mcp.error", false, None)
}

fn encode<T: serde::Serialize>(value: T) -> Result<Value, RpcError> {
    serde_json::to_value(value).map_err(|error| RpcError::internal(format!("mcp encode: {error}")))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;
    use zcode_rpc::McpMutationResult;

    #[tokio::test]
    async fn save_toggle_list_delete_round_trip_keeps_unrelated_keys() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let config_dir = home.path().join(".zcode/cli");
        std::fs::create_dir_all(&config_dir).unwrap();
        std::fs::write(
            config_dir.join("config.json"),
            r#"{"theme":"dark","mcp":{"servers":{}}}"#,
        )
        .unwrap();

        let saved = host
            .mcp_save(json!({
                "name": "files",
                "config": {"command": "npx", "args": ["-y", "@mcp/files"]},
            }))
            .await
            .unwrap();
        let saved: McpListResult = serde_json::from_value(saved).unwrap();
        assert_eq!(saved.servers.len(), 1);
        assert_eq!(saved.servers[0].name, "files");
        assert_eq!(saved.servers[0].scope, "user");
        assert!(saved.servers[0].enabled);

        let toggled = host
            .mcp_set_enabled(json!({"name": "files", "enabled": false}))
            .await
            .unwrap();
        let toggled: McpListResult = serde_json::from_value(toggled).unwrap();
        assert!(!toggled.servers[0].enabled);

        let text = std::fs::read_to_string(config_dir.join("config.json")).unwrap();
        assert!(text.contains("dark"), "unrelated key survived: {text}");

        let deleted = host.mcp_delete(json!({"name": "files"})).await.unwrap();
        let deleted: McpListResult = serde_json::from_value(deleted).unwrap();
        assert!(deleted.servers.is_empty());
        let text = std::fs::read_to_string(config_dir.join("config.json")).unwrap();
        assert!(text.contains("dark"));
    }

    #[tokio::test]
    async fn project_scope_writes_into_the_project_and_rejects_unknown_roots() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let project = workspace.path().to_string_lossy().to_string();
        // The launch workspace is always a known root even before the index exists.
        let saved = host
            .mcp_save(json!({
                "name": "project-files",
                "projectPath": project,
                "config": {"command": "npx"},
            }))
            .await
            .unwrap();
        let saved: McpListResult = serde_json::from_value(saved).unwrap();
        assert_eq!(saved.servers.len(), 1);
        assert_eq!(saved.servers[0].scope, "project");
        assert!(workspace.path().join(".zcode/config.json").is_file());

        let error = host
            .mcp_save(json!({
                "name": "escape",
                "projectPath": "/definitely/not/a/project",
                "config": {"command": "x"},
            }))
            .await
            .unwrap_err();
        assert_eq!(error.code, error_codes::MCP_ERROR);
    }

    #[tokio::test]
    async fn mutation_returns_the_typed_result_shape() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let value = host.mcp_delete(json!({"name": "missing"})).await.unwrap();
        let _: McpMutationResult = serde_json::from_value(value).unwrap();
    }
}
