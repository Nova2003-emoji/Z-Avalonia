//! `system.*` — open files in a detected editor or the platform file manager (M6.4).
//!
//! Path validation and process spawning live in [`zcode_core::systemopen`]: absolute existing
//! canonical paths only, no control characters, no `..`, argument-vector launches (never a shell
//! string) and a fixed editor allowlist.

use std::sync::Arc;

use serde_json::Value;
use zcode_core::systemopen;
use zcode_rpc::{error_codes, RpcError};

use crate::host::Host;
use crate::methods::string_param;

impl Host {
    pub(crate) async fn system_editors(
        self: &Arc<Self>,
        _params: Value,
    ) -> Result<Value, RpcError> {
        Ok(systemopen::editors_json())
    }

    pub(crate) async fn system_open_in_editor(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let editor = string_param(&params, "editor")
            .ok_or_else(|| RpcError::invalid_params("system.openInEditor: editor is required"))?;
        let path = string_param(&params, "path")
            .ok_or_else(|| RpcError::invalid_params("system.openInEditor: path is required"))?;
        systemopen::open_in_editor(&editor, &path).map_err(system_error)
    }

    pub(crate) async fn system_open_in_file_manager(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let path = string_param(&params, "path").ok_or_else(|| {
            RpcError::invalid_params("system.openInFileManager: path is required")
        })?;
        systemopen::open_in_file_manager(&path).map_err(system_error)
    }
}

fn system_error(message: String) -> RpcError {
    let code = if message.contains("not installed") {
        "system.editor-missing"
    } else if message.contains("does not exist") {
        "system.path-missing"
    } else if message.contains("absolute") || message.contains("'..'") || message.contains("control")
    {
        "system.invalid-path"
    } else {
        "system.error"
    };
    RpcError::domain(error_codes::SYSTEM_ERROR, message, code, false, None)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn lists_editors_and_rejects_bad_paths() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let editors = host.system_editors(json!({})).await.unwrap();
        assert!(editors["editors"].is_array());
        assert_eq!(editors["platform"], std::env::consts::OS);

        let missing = host
            .system_open_in_editor(json!({"editor": "vscode", "path": "/nope/never.txt"}))
            .await
            .unwrap_err();
        assert_eq!(missing.code, error_codes::SYSTEM_ERROR);
        assert_eq!(missing.data.as_ref().unwrap()["code"], "system.path-missing");

        let relative = host
            .system_open_in_file_manager(json!({"path": "relative"}))
            .await
            .unwrap_err();
        assert_eq!(relative.data.as_ref().unwrap()["code"], "system.invalid-path");
    }
}
