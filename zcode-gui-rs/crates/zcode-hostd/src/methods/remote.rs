//! `remote.*` — SSH remote workspaces (M6.2).
//!
//! The engine lives in `zcode_core::remote` and is UI-agnostic. These handlers are thin: they
//! validate parameters, call the manager, and map failures to `-32160 remote.error`. State is
//! persisted by the manager in `<home>/remote-state.json`; events are `evt.remote.status` /
//! `evt.remote.closed` (plus `evt.task.index` so the project sidebar refreshes).

use std::sync::Arc;

use serde_json::Value;
use zcode_rpc::{error_codes, RpcError};

use crate::host::Host;
use crate::methods::{bool_param, string_param};

fn remote_error(message: String) -> RpcError {
    let domain = message
        .split(':')
        .next()
        .filter(|code| code.starts_with("remote."))
        .unwrap_or("remote.error")
        .to_string();
    RpcError::domain(error_codes::REMOTE_ERROR, message, &domain, false, None)
}

impl Host {
    pub(crate) async fn remote_list_hosts(
        self: &Arc<Self>,
        _params: Value,
    ) -> Result<Value, RpcError> {
        Ok(self.remote.list_hosts().await)
    }

    pub(crate) async fn remote_save_host(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.remote.save_host(&params).await.map_err(remote_error)
    }

    pub(crate) async fn remote_remove_host(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let host_id = string_param(&params, "hostId")
            .or_else(|| string_param(&params, "id"))
            .ok_or_else(|| RpcError::invalid_params("hostId is required"))?;
        self.remote
            .remove_host(&host_id)
            .await
            .map_err(remote_error)
    }

    pub(crate) async fn remote_connect(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let host_id = string_param(&params, "hostId")
            .or_else(|| string_param(&params, "id"))
            .ok_or_else(|| RpcError::invalid_params("hostId is required"))?;
        self.remote
            .connect_host(&host_id)
            .await
            .map_err(remote_error)
    }

    pub(crate) async fn remote_disconnect(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let host_id = string_param(&params, "hostId")
            .or_else(|| string_param(&params, "id"))
            .ok_or_else(|| RpcError::invalid_params("hostId is required"))?;
        self.remote
            .disconnect_host(&host_id)
            .await
            .map_err(remote_error)
    }

    pub(crate) async fn remote_status(
        self: &Arc<Self>,
        _params: Value,
    ) -> Result<Value, RpcError> {
        Ok(self.remote.status().await)
    }

    pub(crate) async fn remote_read_directory(
        self: &Arc<Self>,
        _params: Value,
    ) -> Result<Value, RpcError> {
        Ok(self.remote.read_directory().await)
    }

    pub(crate) async fn remote_add_project(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.remote.add_project(&params).await.map_err(remote_error)
    }

    pub(crate) async fn remote_remove_project(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let entry_id = string_param(&params, "entryId")
            .or_else(|| string_param(&params, "id"))
            .ok_or_else(|| RpcError::invalid_params("entryId is required"))?;
        self.remote
            .remove_project(&entry_id)
            .await
            .map_err(remote_error)
    }

    pub(crate) async fn remote_set_auto_reconnect(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let enabled = bool_param(&params, "enabled")
            .or_else(|| bool_param(&params, "autoReconnect"))
            .ok_or_else(|| RpcError::invalid_params("enabled is required"))?;
        Ok(self.remote.set_auto_reconnect(enabled).await)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;
    use serde_json::json;

    #[tokio::test]
    async fn save_list_and_remove_host_round_trip_over_rpc() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let saved = host
            .remote_save_host(json!({
                "id": "host-1",
                "displayName": "Build box",
                "target": {"host": "builder.example.com", "username": "ci"},
            }))
            .await
            .unwrap();
        assert_eq!(saved["id"], "host-1");

        let listed = host.remote_list_hosts(json!({})).await.unwrap();
        assert_eq!(listed["hosts"].as_array().unwrap().len(), 1);
        assert_eq!(listed["hosts"][0]["connectionStatus"], "offline");

        // Persistence file is under the host profile, never ~/.zcode.
        assert!(home.path().join("remote-state.json").exists());

        let removed = host
            .remote_remove_host(json!({"hostId": "host-1"}))
            .await
            .unwrap();
        assert_eq!(removed["removed"], "host-1");
        assert!(host
            .remote_list_hosts(json!({}))
            .await
            .unwrap()["hosts"]
            .as_array()
            .unwrap()
            .is_empty());
    }

    #[tokio::test]
    async fn save_host_rejects_injectable_target() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let error = host
            .remote_save_host(json!({
                "id": "evil",
                "target": {"host": "-oProxyCommand=touch /tmp/pwn"},
            }))
            .await
            .unwrap_err();
        assert_eq!(error.code, error_codes::REMOTE_ERROR);
        assert!(error.message.contains("must not start with '-'"));
    }

    #[tokio::test]
    async fn status_reports_auto_reconnect_and_disable_persists() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let status = host.remote_status(json!({})).await.unwrap();
        assert_eq!(status["autoReconnect"], true);

        host.remote_set_auto_reconnect(json!({"enabled": false}))
            .await
            .unwrap();
        assert_eq!(
            host.remote_status(json!({})).await.unwrap()["autoReconnect"],
            false
        );
    }

    #[tokio::test]
    async fn unknown_host_and_missing_params_are_explicit() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let missing = host.remote_remove_host(json!({})).await.unwrap_err();
        assert_eq!(missing.code, error_codes::INVALID_PARAMS);

        let unknown = host
            .remote_disconnect(json!({"hostId": "remote:server:none"}))
            .await
            .unwrap();
        assert_eq!(unknown["alreadyDisconnected"], true);
    }
}
