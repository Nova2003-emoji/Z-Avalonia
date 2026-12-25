//! `git.*` methods. Every command goes through `zcode_core::git` (already audited path
//! normalization, literal pathspecs, diff size caps) — this module only normalizes the JSON into
//! the typed Domain RPC v1 payloads.

use std::sync::atomic::Ordering;
use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::{error_codes, GitBranchesResult, GitBranch, GitChange, GitCommitMessageResult,
    GitCommitResult, GitDiffResult, GitStatus, GitStatusResult, RpcError};

use crate::host::Host;
use crate::methods::string_param;

/// Sources queried by `git.status`. `zcode_core::git` returns conflicted/untracked entries from
/// the `unstaged` source with their own `section` field, so two calls cover all four sections.
const SECTIONS: [&str; 2] = ["staged", "unstaged"];

impl Host {
    pub(crate) async fn git_status(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let query = json!({"workspacePath": workspace.to_string_lossy()});
        let summary = zcode_core::git::dispatch("getRepositorySummary", &query)
            .await
            .map_err(git_error)?;
        let status = parse_status(&summary);
        let changes = if status.is_repository {
            self.collect_changes(&workspace).await?
        } else {
            Vec::new()
        };
        encode(GitStatusResult {
            status,
            changes,
            revision: self.git_revision.load(Ordering::Relaxed),
        })
    }

    pub(crate) async fn git_changes(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        self.git_status(params).await
    }

    pub(crate) async fn git_diff(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let path = string_param(&params, "path")
            .ok_or_else(|| RpcError::invalid_params("path is required"))?;
        let source = if params.get("staged").and_then(Value::as_bool).unwrap_or(false) {
            "staged"
        } else {
            "unstaged"
        };
        let query = json!({
            "workspacePath": workspace.to_string_lossy(),
            "path": path,
            "sourceId": source,
        });
        let value = zcode_core::git::dispatch("getDiff", &query)
            .await
            .map_err(git_error)?;
        let availability = value
            .get("availability")
            .and_then(Value::as_str)
            .unwrap_or("unavailable")
            .to_string();
        encode(GitDiffResult {
            path: value
                .get("path")
                .and_then(Value::as_str)
                .unwrap_or(&path)
                .to_string(),
            truncated: availability == "truncated",
            availability,
            patch: value.get("patch").and_then(Value::as_str).map(String::from),
            summary: value
                .get("summary")
                .and_then(Value::as_str)
                .map(String::from),
        })
    }

    pub(crate) async fn git_stage(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        self.git_write(params, "stagePaths", false).await
    }

    pub(crate) async fn git_unstage(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        self.git_write(params, "unstagePaths", false).await
    }

    pub(crate) async fn git_discard(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        self.git_write(params, "discardPaths", true).await
    }

    pub(crate) async fn git_commit(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let message = string_param(&params, "message")
            .ok_or_else(|| RpcError::invalid_params("message is required"))?;
        let paths = paths_param(&params);
        let staged_only = params
            .get("stagedOnly")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let query = json!({
            "workspacePath": workspace.to_string_lossy(),
            "message": message,
            "paths": paths,
            "stagedOnly": staged_only,
        });
        let value = zcode_core::git::dispatch("commit", &query)
            .await
            .map_err(git_error)?;
        self.git_revision.fetch_add(1, Ordering::Relaxed);
        let status = self.git_status(json!({"workspacePath": workspace.to_string_lossy()})).await?;
        let status = serde_json::from_value::<GitStatusResult>(status)
            .map_err(|error| RpcError::internal(format!("git.status decode: {error}")))?;
        encode(GitCommitResult {
            commit_hash: value
                .get("commitHash")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string(),
            status: status.status,
            message,
        })
    }

    pub(crate) async fn git_branches(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let query = json!({"workspacePath": workspace.to_string_lossy()});
        let value = zcode_core::git::dispatch("getLocalBranches", &query)
            .await
            .map_err(git_error)?;
        let branches = value
            .get("branches")
            .and_then(Value::as_array)
            .map(|items| {
                items
                    .iter()
                    .filter_map(|item| {
                        let name = item.get("name").and_then(Value::as_str)?;
                        Some(GitBranch {
                            name: name.to_string(),
                            is_current: item
                                .get("isCurrent")
                                .and_then(Value::as_bool)
                                .unwrap_or(false),
                            upstream_name: item
                                .get("upstreamName")
                                .and_then(Value::as_str)
                                .map(String::from),
                            commit_hash: item
                                .get("commitHash")
                                .and_then(Value::as_str)
                                .map(String::from),
                            commit_timestamp_ms: item
                                .get("commitTimestampMs")
                                .and_then(Value::as_i64),
                        })
                    })
                    .collect()
            })
            .unwrap_or_default();
        encode(GitBranchesResult {
            head_ref_type: value
                .get("headRefType")
                .and_then(Value::as_str)
                .unwrap_or("branch")
                .to_string(),
            current_branch_name: value
                .get("currentBranchName")
                .and_then(Value::as_str)
                .map(String::from),
            branches,
        })
    }

    /// AI commit message: reuse the audited prompt builder/validator in `zcode_core::commitmsg`
    /// with the live agent (`workspace/generateText`), exactly like the Tauri shell.
    pub(crate) async fn git_commit_message(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let handle = std::sync::Arc::new(agent.raw_handle().ok_or_else(|| {
            RpcError::domain(
                error_codes::AGENT_UNAVAILABLE,
                "commit message generation requires a live agent",
                "agent.unavailable",
                true,
                Some(500),
            )
        })?);
        let value = zcode_core::commitmsg::generate(
            &handle,
            Some(&self.host_state),
            &workspace.to_string_lossy(),
            &params,
        )
        .await
        .map_err(git_error)?;
        encode(GitCommitMessageResult {
            message: value
                .get("message")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string(),
            provider_id: value
                .get("providerId")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string(),
            model: value
                .get("model")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string(),
        })
    }

    async fn git_write(
        self: &Arc<Self>,
        params: Value,
        method: &str,
        with_staged: bool,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let paths = paths_param(&params);
        if paths.is_empty() {
            return Err(RpcError::invalid_params("paths must not be empty"));
        }
        let mut query = json!({
            "workspacePath": workspace.to_string_lossy(),
            "paths": paths,
        });
        if with_staged {
            query["staged"] = json!(params
                .get("staged")
                .and_then(Value::as_bool)
                .unwrap_or(false));
        }
        zcode_core::git::dispatch(method, &query)
            .await
            .map_err(git_error)?;
        let revision = self.git_revision.fetch_add(1, Ordering::Relaxed) + 1;
        Ok(json!({"ok": true, "revision": revision}))
    }

    async fn collect_changes(&self, workspace: &std::path::Path) -> Result<Vec<GitChange>, RpcError> {
        let mut changes = Vec::new();
        let mut seen = std::collections::HashSet::new();
        for section in SECTIONS {
            let query = json!({
                "workspacePath": workspace.to_string_lossy(),
                "sourceId": section,
            });
            let value = zcode_core::git::dispatch("getChanges", &query)
                .await
                .map_err(git_error)?;
            let Some(items) = value.as_array() else {
                continue;
            };
            for item in items {
                let Some(path) = item.get("path").and_then(Value::as_str) else {
                    continue;
                };
                let entry_section = item
                    .get("section")
                    .and_then(Value::as_str)
                    .unwrap_or(section);
                if !seen.insert((path.to_string(), entry_section.to_string())) {
                    continue;
                }
                changes.push(GitChange {
                    path: path.to_string(),
                    repo_relative_path: item
                        .get("repoRelativePath")
                        .and_then(Value::as_str)
                        .unwrap_or(path)
                        .to_string(),
                    section: entry_section.to_string(),
                    kind: item
                        .get("kind")
                        .and_then(Value::as_str)
                        .unwrap_or("modified")
                        .to_string(),
                    x: item
                        .get("x")
                        .and_then(Value::as_str)
                        .unwrap_or_default()
                        .to_string(),
                    y: item
                        .get("y")
                        .and_then(Value::as_str)
                        .unwrap_or_default()
                        .to_string(),
                    added: item.get("added").and_then(Value::as_i64).unwrap_or(0),
                    removed: item.get("removed").and_then(Value::as_i64).unwrap_or(0),
                    is_staged: item
                        .get("isStaged")
                        .and_then(Value::as_bool)
                        .unwrap_or(false),
                    is_untracked: item
                        .get("isUntracked")
                        .and_then(Value::as_bool)
                        .unwrap_or(false),
                    is_conflicted: item
                        .get("isConflicted")
                        .and_then(Value::as_bool)
                        .unwrap_or(false),
                });
            }
        }
        Ok(changes)
    }
}

fn parse_status(summary: &Value) -> GitStatus {
    GitStatus {
        workspace_path: summary
            .get("workspacePath")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string(),
        repo_root: summary
            .get("repoRoot")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string(),
        branch_name: summary
            .get("branchName")
            .and_then(Value::as_str)
            .map(String::from),
        tracking_branch_name: summary
            .get("trackingBranchName")
            .and_then(Value::as_str)
            .map(String::from),
        head_ref_type: summary
            .get("headRefType")
            .and_then(Value::as_str)
            .unwrap_or("branch")
            .to_string(),
        ahead: summary.get("ahead").and_then(Value::as_i64).unwrap_or(0),
        behind: summary.get("behind").and_then(Value::as_i64).unwrap_or(0),
        is_dirty: summary
            .get("isDirty")
            .and_then(Value::as_bool)
            .unwrap_or(false),
        is_git_available: summary
            .get("isGitAvailable")
            .and_then(Value::as_bool)
            .unwrap_or(false),
        is_repository: summary
            .get("isRepository")
            .and_then(Value::as_bool)
            .unwrap_or(false),
    }
}

/// `paths` array or single `path`, trimmed and de-duplicated.
fn paths_param(params: &Value) -> Vec<String> {
    let mut paths: Vec<String> = Vec::new();
    if let Some(items) = params.get("paths").and_then(Value::as_array) {
        for item in items {
            if let Some(path) = item.as_str().map(str::trim).filter(|p| !p.is_empty()) {
                if !paths.iter().any(|existing| existing == path) {
                    paths.push(path.to_string());
                }
            }
        }
    }
    if let Some(path) = string_param(params, "path") {
        if !paths.iter().any(|existing| existing == &path) {
            paths.push(path);
        }
    }
    paths
}

fn encode<T: serde::Serialize>(value: T) -> Result<Value, RpcError> {
    serde_json::to_value(value).map_err(|error| RpcError::internal(format!("git encode: {error}")))
}

pub(crate) fn git_error(message: String) -> RpcError {
    let not_repo = message.contains("not inside a Git repository");
    RpcError::domain(
        error_codes::GIT_ERROR,
        message,
        if not_repo { "git.not-repository" } else { "git.failed" },
        false,
        None,
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    fn run_git(dir: &std::path::Path, args: &[&str]) {
        let status = std::process::Command::new("git")
            .args(args)
            .current_dir(dir)
            .status()
            .expect("git available");
        assert!(status.success(), "git {args:?} failed");
    }

    fn init_repo(dir: &std::path::Path) {
        run_git(dir, &["init", "-q"]);
        run_git(dir, &["config", "user.email", "e2e@example.com"]);
        run_git(dir, &["config", "user.name", "E2E"]);
        run_git(dir, &["config", "commit.gpgsign", "false"]);
        std::fs::write(dir.join("README.md"), "hello\n").unwrap();
        run_git(dir, &["add", "README.md"]);
        run_git(dir, &["commit", "-q", "-m", "chore: init"]);
    }

    #[tokio::test]
    async fn status_reports_branch_and_changes_then_stage_commit() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        init_repo(workspace.path());
        std::fs::write(workspace.path().join("tracked.txt"), "a\n").unwrap();
        std::fs::write(workspace.path().join("README.md"), "hello\nworld\n").unwrap();

        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let status = host.git_status(json!({})).await.unwrap();
        let status: GitStatusResult = serde_json::from_value(status).unwrap();
        assert!(status.status.is_repository, "workspace is a repo");
        assert!(status.status.is_dirty);
        assert!(status.status.branch_name.is_some());
        assert!(
            status
                .changes
                .iter()
                .any(|change| change.repo_relative_path == "tracked.txt"
                    && change.section == "untracked"),
            "untracked file listed: {:?}",
            status.changes
        );
        assert!(
            status
                .changes
                .iter()
                .any(|change| change.repo_relative_path == "README.md"
                    && change.section == "unstaged"),
            "modified file listed: {:?}",
            status.changes
        );
        // `getChanges(unstaged)` also returns conflicted/untracked rows; the host must not emit
        // the same file three times.
        let mut keys: Vec<(String, String)> = status
            .changes
            .iter()
            .map(|change| (change.path.clone(), change.section.clone()))
            .collect();
        let total = keys.len();
        keys.sort();
        keys.dedup();
        assert_eq!(total, keys.len(), "duplicate changes: {:?}", status.changes);
        let revision = status.revision;

        let staged = host
            .git_stage(json!({"paths": ["README.md"]}))
            .await
            .unwrap();
        assert_eq!(staged["ok"], true);
        assert!(staged["revision"].as_u64().unwrap() > revision);

        let after = host.git_status(json!({})).await.unwrap();
        let after: GitStatusResult = serde_json::from_value(after).unwrap();
        assert!(after
            .changes
            .iter()
            .any(|change| change.repo_relative_path == "README.md" && change.section == "staged"));

        let diff = host
            .git_diff(json!({"path": "README.md", "staged": true}))
            .await
            .unwrap();
        let diff: GitDiffResult = serde_json::from_value(diff).unwrap();
        assert_eq!(diff.availability, "patch");
        assert!(diff.patch.unwrap_or_default().contains("+world"));

        let commit = host
            .git_commit(json!({"message": "feat: add readme line", "paths": ["README.md"]}))
            .await
            .unwrap();
        let commit: GitCommitResult = serde_json::from_value(commit).unwrap();
        assert_eq!(commit.message, "feat: add readme line");
        assert_eq!(commit.commit_hash.len(), 40);
        assert!(commit.status.is_repository);

        let branches = host.git_branches(json!({})).await.unwrap();
        let branches: GitBranchesResult = serde_json::from_value(branches).unwrap();
        assert!(branches.branches.iter().any(|branch| branch.is_current));
    }

    #[tokio::test]
    async fn non_repository_status_is_explicit_and_empty() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let value = host.git_status(json!({})).await.unwrap();
        let status: GitStatusResult = serde_json::from_value(value).unwrap();
        assert!(!status.status.is_repository);
        assert!(status.changes.is_empty());
    }

    #[tokio::test]
    async fn stage_requires_paths() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host.git_stage(json!({"paths": []})).await.unwrap_err();
        assert_eq!(error.code, error_codes::INVALID_PARAMS);
    }
}
