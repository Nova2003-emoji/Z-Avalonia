//! `worktree.*` methods. All Git facts and the safe-delete policy live in
//! `zcode_core::worktree`; this module only performs the host-level in-use checks and normalizes
//! the JSON into Domain RPC v1 payloads.

use std::sync::Arc;

use serde_json::Value;
use zcode_rpc::{WorktreeCreateResult, WorktreeEntry, WorktreeError, WorktreeListResult,
    WorktreeRemoveResult, RpcError};

use crate::host::Host;
use crate::methods::string_param;

impl Host {
    pub(crate) async fn worktree_list(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let source = self.workspace_from_params(&params)?;
        let value = zcode_core::worktree::list(&self.home, &source.to_string_lossy())
            .await
            .map_err(worktree_error)?;
        encode(WorktreeListResult {
            source_root: value
                .get("sourceRoot")
                .and_then(Value::as_str)
                .map(String::from),
            worktrees: entries(&value),
        })
    }

    pub(crate) async fn worktree_create(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let source = string_param(&params, "sourcePath")
            .map(std::path::PathBuf::from)
            .map(Ok)
            .unwrap_or_else(|| self.workspace_from_params(&params))?;
        let start_ref = string_param(&params, "startRef");
        let carry = params
            .get("carryChanges")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let value = zcode_core::worktree::create_with(
            &self.home,
            &source.to_string_lossy(),
            start_ref.as_deref(),
            carry,
        )
        .await;
        encode(create_result(&value))
    }

    pub(crate) async fn worktree_remove(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let path = string_param(&params, "path")
            .ok_or_else(|| RpcError::invalid_params("path is required"))?;
        let force = params
            .get("force")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let terminals: Vec<String> = self
            .pty
            .list_under(&path)
            .as_array()
            .map(|items| items.iter().filter_map(|id| id.as_str().map(String::from)).collect())
            .unwrap_or_default();
        let running_sessions: Vec<String> = {
            let state = self.state.lock().await;
            state
                .subscriptions
                .values()
                .filter_map(|subscription| subscription.session_id.clone())
                .collect()
        };
        let in_use = zcode_core::worktree::WorktreeRemovalUse {
            running_sessions,
            terminals,
        };
        let value = zcode_core::worktree::remove_with_use(&self.home, &path, force, &in_use).await;
        encode(WorktreeRemoveResult {
            ok: value.get("ok").and_then(Value::as_bool).unwrap_or(false),
            error: value.get("error").and_then(parse_error),
        })
    }
}

fn entries(value: &Value) -> Vec<WorktreeEntry> {
    value
        .get("worktrees")
        .and_then(Value::as_array)
        .map(|items| items.iter().filter_map(parse_entry).collect())
        .unwrap_or_default()
}

fn parse_entry(value: &Value) -> Option<WorktreeEntry> {
    Some(WorktreeEntry {
        path: value.get("path").and_then(Value::as_str)?.to_string(),
        bucket: value
            .get("bucket")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string(),
        source_root: value
            .get("sourceRoot")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string(),
        head: value.get("head").and_then(Value::as_str).map(String::from),
        branch_name: value
            .get("branchName")
            .and_then(Value::as_str)
            .map(String::from),
        state: value
            .get("state")
            .and_then(Value::as_str)
            .unwrap_or("ok")
            .to_string(),
        dirty: value.get("dirty").and_then(Value::as_bool),
        only_ignored: value.get("onlyIgnored").and_then(Value::as_bool),
    })
}

fn create_result(value: &Value) -> WorktreeCreateResult {
    WorktreeCreateResult {
        ok: value.get("ok").and_then(Value::as_bool).unwrap_or(false),
        worktree: value.get("worktree").and_then(parse_entry),
        cwd: value.get("cwd").and_then(Value::as_str).map(String::from),
        error: value.get("error").and_then(parse_error),
    }
}

fn parse_error(value: &Value) -> Option<WorktreeError> {
    Some(WorktreeError {
        code: value
            .get("code")
            .and_then(Value::as_str)
            .unwrap_or("git-failed")
            .to_string(),
        detail: value
            .get("detail")
            .and_then(Value::as_str)
            .map(String::from),
    })
}

fn encode<T: serde::Serialize>(value: T) -> Result<Value, RpcError> {
    serde_json::to_value(value)
        .map_err(|error| RpcError::internal(format!("worktree encode: {error}")))
}

pub(crate) fn worktree_error(message: String) -> RpcError {
    RpcError::domain(
        zcode_rpc::error_codes::WORKTREE_ERROR,
        message,
        "worktree.failed",
        false,
        None,
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;
    use serde_json::json;

    fn run_git(dir: &std::path::Path, args: &[&str]) {
        let status = std::process::Command::new("git")
            .args(args)
            .current_dir(dir)
            .status()
            .expect("git available");
        assert!(status.success(), "git {args:?} failed");
    }

    #[tokio::test]
    async fn create_list_and_remove_a_managed_worktree() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        run_git(workspace.path(), &["init", "-q"]);
        run_git(workspace.path(), &["config", "user.email", "e2e@example.com"]);
        run_git(workspace.path(), &["config", "user.name", "E2E"]);
        run_git(workspace.path(), &["config", "commit.gpgsign", "false"]);
        std::fs::write(workspace.path().join("README.md"), "hello\n").unwrap();
        run_git(workspace.path(), &["add", "README.md"]);
        run_git(workspace.path(), &["commit", "-q", "-m", "chore: init"]);

        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let created = host.worktree_create(json!({})).await.unwrap();
        let created: WorktreeCreateResult = serde_json::from_value(created).unwrap();
        assert!(created.ok, "worktree created: {created:?}");
        let worktree = created.worktree.expect("entry");
        assert!(worktree.path.starts_with(&home.path().to_string_lossy().to_string()));
        assert_eq!(worktree.state, "ok");
        let cwd = created.cwd.expect("cwd");

        let listed = host.worktree_list(json!({})).await.unwrap();
        let listed: WorktreeListResult = serde_json::from_value(listed).unwrap();
        assert!(
            listed.worktrees.iter().any(|entry| entry.path == worktree.path),
            "listed: {:?}",
            listed.worktrees
        );

        // A terminal cwd inside the worktree blocks removal (host-level in-use guard).
        let opened = host
            .pty_open(json!({"cwd": cwd, "cols": 80, "rows": 24}))
            .await
            .unwrap();
        let pty_id = opened["ptyId"].as_str().unwrap().to_string();
        let blocked = host
            .worktree_remove(json!({"path": worktree.path}))
            .await
            .unwrap();
        let blocked: WorktreeRemoveResult = serde_json::from_value(blocked).unwrap();
        assert!(!blocked.ok, "in-use worktree must not be removed");
        assert_eq!(blocked.error.unwrap().code, "worktree-in-use");
        host.pty_close(json!({"ptyId": pty_id})).await.unwrap();

        let removed = host
            .worktree_remove(json!({"path": worktree.path, "force": true}))
            .await
            .unwrap();
        let removed: WorktreeRemoveResult = serde_json::from_value(removed).unwrap();
        assert!(removed.ok, "clean worktree removed: {removed:?}");
        assert!(!std::path::Path::new(&worktree.path).exists());
    }

    #[tokio::test]
    async fn remove_requires_path() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host.worktree_remove(json!({})).await.unwrap_err();
        assert_eq!(error.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }
}
