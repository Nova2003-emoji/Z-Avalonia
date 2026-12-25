//! `memory.*` — the local memory files managed by [`zcode_core::memory`] (M6.4).
//!
//! Scope is `global` (`<home>/.zcode/memories`) or `workspace`
//! (`<workspace>/.zcode/memories`). The core module owns path validation, symlink refusal and
//! atomic writes; this layer only maps parameters and domain errors.

use std::sync::Arc;

use serde_json::Value;
use zcode_core::memory;
use zcode_rpc::{error_codes, RpcError};

use crate::host::Host;
use crate::methods::string_param;

impl Host {
    pub(crate) async fn memory_list(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        memory::list(&self.home, &workspace, string_param(&params, "scope").as_deref())
            .map_err(memory_error)
    }

    pub(crate) async fn memory_read(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let scope = string_param(&params, "scope")
            .ok_or_else(|| RpcError::invalid_params("memory.read: scope is required"))?;
        let name = string_param(&params, "name")
            .ok_or_else(|| RpcError::invalid_params("memory.read: name is required"))?;
        memory::read(&self.home, &workspace, &scope, &name).map_err(memory_error)
    }

    pub(crate) async fn memory_save(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let scope = string_param(&params, "scope")
            .ok_or_else(|| RpcError::invalid_params("memory.save: scope is required"))?;
        let name = string_param(&params, "name")
            .ok_or_else(|| RpcError::invalid_params("memory.save: name is required"))?;
        let content = params
            .get("content")
            .and_then(Value::as_str)
            .ok_or_else(|| RpcError::invalid_params("memory.save: content is required"))?;
        memory::save(&self.home, &workspace, &scope, &name, content).map_err(memory_error)
    }

    pub(crate) async fn memory_delete(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let scope = string_param(&params, "scope")
            .ok_or_else(|| RpcError::invalid_params("memory.delete: scope is required"))?;
        let name = string_param(&params, "name")
            .ok_or_else(|| RpcError::invalid_params("memory.delete: name is required"))?;
        memory::delete(&self.home, &workspace, &scope, &name).map_err(memory_error)
    }

    pub(crate) async fn memory_clear(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let scope = string_param(&params, "scope")
            .ok_or_else(|| RpcError::invalid_params("memory.clear: scope is required"))?;
        memory::clear(&self.home, &workspace, &scope).map_err(memory_error)
    }
}

fn memory_error(message: String) -> RpcError {
    let code = if message.contains("not found") {
        "memory.not-found"
    } else if message.contains("symlink") || message.contains("escapes") {
        "memory.unsafe-path"
    } else if message.contains("too large") || message.contains("exceeds") {
        "memory.too-large"
    } else {
        "memory.invalid"
    };
    RpcError::domain(error_codes::MEMORY_ERROR, message, code, false, None)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn crud_round_trip_and_scope_isolation() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let saved = host
            .memory_save(json!({
                "scope": "global", "name": "profile", "content": "# Profile\nlikes Rust"
            }))
            .await
            .unwrap();
        assert_eq!(saved["memory"]["name"], "profile.md");
        let read = host
            .memory_read(json!({"scope": "global", "name": "profile.md"}))
            .await
            .unwrap();
        assert!(read["content"].as_str().unwrap().contains("Rust"));
        let listed = host.memory_list(json!({"scope": "global"})).await.unwrap();
        assert_eq!(listed["memories"].as_array().unwrap().len(), 1);

        let other = host
            .memory_save(json!({"scope": "workspace", "name": "profile", "content": "ws"}))
            .await
            .unwrap();
        assert_eq!(other["memory"]["name"], "profile.md");
        let all = host.memory_list(json!({})).await.unwrap();
        assert_eq!(all["memories"].as_array().unwrap().len(), 2);

        host.memory_delete(json!({"scope": "global", "name": "profile"}))
            .await
            .unwrap();
        assert!(host
            .memory_read(json!({"scope": "global", "name": "profile"}))
            .await
            .is_err());
        let cleared = host
            .memory_clear(json!({"scope": "workspace"}))
            .await
            .unwrap();
        assert_eq!(cleared["cleared"], 1);
    }

    #[tokio::test]
    async fn traversal_is_a_domain_error() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host
            .memory_save(json!({"scope": "global", "name": "../escape", "content": "x"}))
            .await
            .unwrap_err();
        assert_eq!(error.code, error_codes::MEMORY_ERROR);
        assert_eq!(error.data.as_ref().unwrap()["code"], "memory.invalid");
        let unknown = host
            .memory_clear(json!({"scope": "system"}))
            .await
            .unwrap_err();
        assert_eq!(unknown.code, error_codes::MEMORY_ERROR);
    }
}
