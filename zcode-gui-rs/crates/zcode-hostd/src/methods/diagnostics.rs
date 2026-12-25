//! `diagnostics.crashes` / `diagnostics.exportLogs` (M6.4).
//!
//! Crashes are read from `<home>/.zcode/gui-crashes`, the same directory the panic hook writes.
//! The export is a redacted, local-only snapshot; [`zcode_core::diagnostics`] removes token-shaped
//! values and shortens the home path before anything is written.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_core::diagnostics;
use zcode_rpc::{error_codes, RpcError};

use crate::host::Host;
use crate::metrics;
use crate::methods::string_param;

impl Host {
    pub(crate) async fn diagnostics_crashes(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let file = string_param(&params, "file");
        match string_param(&params, "action").as_deref() {
            Some("read") | Some("get") => {
                let file = file.ok_or_else(|| {
                    RpcError::invalid_params("diagnostics.crashes: file is required to read")
                })?;
                diagnostics::read_crash(&self.home, &file).map_err(diagnostics_error)
            }
            _ => {
                let mut listed = diagnostics::list_crashes(&self.home);
                listed["directory"] = json!(zcode_core::pathutil::normalize(
                    &zcode_core::crash::crash_dir(&self.home)
                ));
                Ok(listed)
            }
        }
    }

    pub(crate) async fn diagnostics_export_logs(
        self: &Arc<Self>,
        _params: Value,
    ) -> Result<Value, RpcError> {
        let settings = self.host_state.settings();
        let status = self.supervisor.status().await;
        let stat = metrics::read_self();
        let host = json!({
            "pid": std::process::id(),
            "version": env!("CARGO_PKG_VERSION"),
            "epoch": self.epoch(),
            "idleTtlSecs": self.supervisor.idle_ttl().as_secs(),
            "agentMode": self.supervisor.mode().as_str(),
            "rssMb": stat.rss_mb,
            "privateMb": stat.private_mb,
            "threads": stat.threads,
        });
        let agent = serde_json::to_value(status).unwrap_or(Value::Null);
        let crashes = diagnostics::list_crashes(&self.home);
        diagnostics::export(&self.home, &settings, &agent, &host, &crashes)
            .map_err(diagnostics_error)
    }
}

fn diagnostics_error(message: String) -> RpcError {
    let code = if message.contains("not found") {
        "diagnostics.not-found"
    } else if message.contains("invalid") || message.contains("escapes") {
        "diagnostics.invalid"
    } else if message.contains("too large") {
        "diagnostics.too-large"
    } else {
        "diagnostics.error"
    };
    RpcError::domain(error_codes::DIAGNOSTICS_ERROR, message, code, false, None)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn list_read_and_export() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.setting_update(json!({"patch": {
            "apiKey": "plain-secret",
            "replyLanguage": "zh-CN"
        }}))
        .await
        .unwrap();

        let dir = zcode_core::crash::crash_dir(home.path());
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(
            dir.join("crash-7-7-panic.json"),
            serde_json::to_vec(&json!({"kind":"panic","message":"boom"})).unwrap(),
        )
        .unwrap();

        let listed = host.diagnostics_crashes(json!({})).await.unwrap();
        assert_eq!(listed["crashes"].as_array().unwrap().len(), 1);
        let read = host
            .diagnostics_crashes(json!({"action": "read", "file": "crash-7-7-panic.json"}))
            .await
            .unwrap();
        assert_eq!(read["report"]["message"], "boom");
        let traversal = host
            .diagnostics_crashes(json!({"action": "read", "file": "../secret.json"}))
            .await
            .unwrap_err();
        assert_eq!(traversal.code, error_codes::DIAGNOSTICS_ERROR);

        let exported = host.diagnostics_export_logs(json!({})).await.unwrap();
        assert!(exported["bytes"].as_u64().unwrap() > 0);
        let body = std::fs::read_to_string(exported["path"].as_str().unwrap()).unwrap();
        assert!(!body.contains("plain-secret"));
        assert!(body.contains("zh-CN"));
        assert!(body.contains("zcode-diagnostics"));
    }
}
