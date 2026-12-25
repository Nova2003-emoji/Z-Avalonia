//! `pty.*` methods. The PTY itself is `zcode_core::terminal` (`portable-pty`: Linux PTY,
//! Windows ConPTY). Output/exit are pushed as `evt.pty.data` / `evt.pty.exit`, so the Avalonia
//! client never spawns a shell itself.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::{error_codes, PtyOpenResult, RpcError};

use crate::host::Host;
use crate::methods::string_param;

const DEFAULT_COLS: u16 = 120;
const DEFAULT_ROWS: u16 = 32;
const MAX_DIMENSION: u16 = 500;

impl Host {
    pub(crate) async fn pty_open(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let requested_cwd = string_param(&params, "cwd")
            .or_else(|| string_param(&params, "workspacePath"));
        let cols = dimension(&params, "cols", DEFAULT_COLS);
        let rows = dimension(&params, "rows", DEFAULT_ROWS);
        let default_cwd = resolve_pty_cwd(
            requested_cwd.as_deref(),
            &self.workspace,
            &self.home,
        );
        let value = self
            .pty
            .create(cols, rows, Some(default_cwd.as_str()), &default_cwd)
            .map_err(pty_error)?;
        let pty_id = value
            .get("id")
            .and_then(Value::as_str)
            .ok_or_else(|| RpcError::internal("pty.open: response has no id"))?
            .to_string();
        let shell = value
            .get("shell")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string();
        let result = PtyOpenResult {
            pty_id,
            shell,
            cols,
            rows,
            cwd: default_cwd,
        };
        serde_json::to_value(result)
            .map_err(|error| RpcError::internal(format!("pty.open encode: {error}")))
    }

    pub(crate) async fn pty_write(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let pty_id = string_param(&params, "ptyId")
            .ok_or_else(|| RpcError::invalid_params("ptyId is required"))?;
        let data = params
            .get("data")
            .and_then(Value::as_str)
            .ok_or_else(|| RpcError::invalid_params("data is required"))?;
        self.pty.write(&pty_id, data).map_err(pty_error)?;
        Ok(json!({"ok": true, "bytes": data.len()}))
    }

    pub(crate) async fn pty_resize(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let pty_id = string_param(&params, "ptyId")
            .ok_or_else(|| RpcError::invalid_params("ptyId is required"))?;
        let cols = dimension(&params, "cols", DEFAULT_COLS);
        let rows = dimension(&params, "rows", DEFAULT_ROWS);
        self.pty.resize(&pty_id, cols, rows).map_err(pty_error)?;
        Ok(json!({"ok": true, "cols": cols, "rows": rows}))
    }

    pub(crate) async fn pty_close(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let pty_id = string_param(&params, "ptyId")
            .ok_or_else(|| RpcError::invalid_params("ptyId is required"))?;
        let existed = self.pty.ids().iter().any(|id| id == &pty_id);
        self.pty.dispose(&pty_id).map_err(pty_error)?;
        Ok(json!({"ok": true, "closed": existed}))
    }
}

/// Resolve the working directory for a new PTY: explicit valid directory, active workspace,
/// host home, or OS user home. Never falls back to the `zcode-hostd` binary directory.
fn resolve_pty_cwd(
    requested: Option<&str>,
    workspace: &std::path::Path,
    home: &std::path::Path,
) -> String {
    if let Some(dir) = requested
        .map(str::trim)
        .filter(|value| !value.is_empty() && std::path::Path::new(value).is_dir())
    {
        return dir.to_string();
    }
    if !workspace.as_os_str().is_empty() && workspace.is_dir() {
        return workspace.to_string_lossy().to_string();
    }
    if !home.as_os_str().is_empty() && home.is_dir() {
        return home.to_string_lossy().to_string();
    }
    if let Some(env_home) = std::env::var_os("USERPROFILE").or_else(|| std::env::var_os("HOME")) {
        let path = std::path::PathBuf::from(env_home);
        if path.is_dir() {
            return path.to_string_lossy().to_string();
        }
    }
    requested
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(String::from)
        .unwrap_or_else(|| workspace.to_string_lossy().to_string())
}

fn dimension(params: &Value, key: &str, fallback: u16) -> u16 {
    params
        .get(key)
        .and_then(Value::as_u64)
        .map(|value| value.clamp(1, u64::from(MAX_DIMENSION)) as u16)
        .unwrap_or(fallback)
}

fn pty_error(message: String) -> RpcError {
    let missing = message.contains("not found");
    RpcError::domain(
        error_codes::PTY_ERROR,
        message,
        if missing { "pty.not-found" } else { "pty.failed" },
        false,
        None,
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host_with_bus;
    use std::time::{Duration, Instant};
    use tokio::sync::mpsc;

    fn wait_for_event<F>(
        rx: &mut mpsc::UnboundedReceiver<Value>,
        predicate: F,
        timeout: Duration,
    ) -> Option<Value>
    where
        F: Fn(&Value) -> bool,
    {
        let deadline = Instant::now() + timeout;
        while Instant::now() < deadline {
            while let Ok(frame) = rx.try_recv() {
                if predicate(&frame) {
                    return Some(frame);
                }
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        None
    }

    #[test]
    fn resolve_pty_cwd_prefers_explicit_then_workspace_then_home() {
        let workspace = tempfile::tempdir().unwrap();
        let home = tempfile::tempdir().unwrap();
        let explicit = tempfile::tempdir().unwrap();
        assert_eq!(
            resolve_pty_cwd(Some(explicit.path().to_str().unwrap()), workspace.path(), home.path()),
            explicit.path().to_string_lossy()
        );
        assert_eq!(
            resolve_pty_cwd(Some("   "), workspace.path(), home.path()),
            workspace.path().to_string_lossy()
        );
        assert_eq!(
            resolve_pty_cwd(None, workspace.path(), home.path()),
            workspace.path().to_string_lossy()
        );
        let missing = workspace.path().join("does-not-exist");
        assert_eq!(
            resolve_pty_cwd(None, &missing, home.path()),
            home.path().to_string_lossy()
        );
    }

    #[tokio::test]
    async fn open_write_resize_close_emits_output_and_reaps() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _factory, mut rx) =
            test_host_with_bus(home.path().to_path_buf(), workspace.path().to_path_buf());

        let opened = host
            .pty_open(json!({"cwd": workspace.path().to_string_lossy(), "cols": 100, "rows": 30}))
            .await
            .unwrap();
        let pty_id = opened["ptyId"].as_str().unwrap().to_string();
        assert_eq!(opened["cols"], 100);
        assert_eq!(opened["rows"], 30);

        host.pty_write(json!({"ptyId": pty_id, "data": "echo pty-ok\n"}))
            .await
            .unwrap();

        let data = wait_for_event(
            &mut rx,
            |frame| {
                frame["method"] == "evt.pty.data"
                    && frame["params"]["ptyId"] == pty_id.as_str()
                    && frame["params"]["data"]
                        .as_str()
                        .is_some_and(|text| text.contains("pty-ok"))
            },
            Duration::from_secs(10),
        )
        .expect("evt.pty.data carried the echo output");
        assert!(data["params"]["seq"].as_u64().unwrap() >= 1);

        host.pty_resize(json!({"ptyId": pty_id, "cols": 80, "rows": 24}))
            .await
            .unwrap();
        assert_eq!(host.pty.ids(), vec![pty_id.clone()]);

        let closed = host.pty_close(json!({"ptyId": pty_id})).await.unwrap();
        assert_eq!(closed["closed"], true);
        assert!(host.pty.ids().is_empty(), "no live PTY session after close");

        // The wait thread still reports the exit for a closed terminal, so the UI can retire it.
        let exit = wait_for_event(
            &mut rx,
            |frame| frame["method"] == "evt.pty.exit" && frame["params"]["ptyId"] == pty_id.as_str(),
            Duration::from_secs(10),
        );
        assert!(exit.is_some(), "evt.pty.exit emitted after close");
    }

    #[tokio::test]
    async fn host_shutdown_closes_every_pty() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _factory, _rx) =
            test_host_with_bus(home.path().to_path_buf(), workspace.path().to_path_buf());
        let first = host.pty_open(json!({})).await.unwrap();
        let second = host.pty_open(json!({})).await.unwrap();
        assert_eq!(host.pty.ids().len(), 2);
        assert!(first["ptyId"].is_string() && second["ptyId"].is_string());

        host.shutdown().await;
        assert!(host.pty.ids().is_empty(), "shutdown reaps every PTY");
    }

    #[tokio::test]
    async fn unknown_pty_id_is_a_domain_error() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _factory, _rx) =
            test_host_with_bus(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host
            .pty_write(json!({"ptyId": "does-not-exist", "data": "x"}))
            .await
            .unwrap_err();
        assert_eq!(error.code, error_codes::PTY_ERROR);
        assert_eq!(error.data.unwrap()["code"], "pty.not-found");
    }

    #[tokio::test]
    async fn missing_pty_id_is_invalid_params() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _factory, _rx) =
            test_host_with_bus(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host.pty_open(json!({})).await;
        assert!(error.is_ok());
        let error = host.pty_close(json!({})).await.unwrap_err();
        assert_eq!(error.code, error_codes::INVALID_PARAMS);
    }
}
