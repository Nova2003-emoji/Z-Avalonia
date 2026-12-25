//! `fs.*` — workspace-scoped file tree, preview, write, search and live watch.
//!
//! Path containment and ignore rules live in `zcode_core::fsservice`; watching reuses
//! `zcode_core::filewatch` and publishes `evt.fs.changed` through the host event bus.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::{
    error_codes, FsEntry, FsListResult, FsReadResult, FsSearchItem, FsSearchResult, FsWatchResult,
    RpcError,
};

use crate::host::Host;
use crate::methods::{bool_param, string_param};

impl Host {
    pub(crate) async fn fs_list(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let path = string_param(&params, "path");
        let depth = params
            .get("depth")
            .and_then(Value::as_u64)
            .unwrap_or(1)
            .clamp(1, 8) as usize;
        let value =
            zcode_core::fsservice::list(&workspace, path.as_deref(), depth).map_err(fs_error)?;
        let entries = value
            .get("entries")
            .and_then(Value::as_array)
            .map(|items| items.iter().filter_map(parse_entry).collect())
            .unwrap_or_default();
        encode(FsListResult {
            path: value
                .get("path")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string(),
            relative_path: value
                .get("relativePath")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string(),
            entries,
            truncated: value
                .get("truncated")
                .and_then(Value::as_bool)
                .unwrap_or(false),
        })
    }

    pub(crate) async fn fs_read(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let path = string_param(&params, "path")
            .ok_or_else(|| RpcError::invalid_params("path is required"))?;
        let max_bytes = params.get("maxBytes").and_then(Value::as_u64);
        let value = zcode_core::fsservice::read(&workspace, &path, max_bytes).map_err(fs_error)?;
        encode(FsReadResult {
            path: value
                .get("path")
                .and_then(Value::as_str)
                .unwrap_or(&path)
                .to_string(),
            relative_path: value
                .get("relativePath")
                .and_then(Value::as_str)
                .unwrap_or(&path)
                .to_string(),
            content: value
                .get("content")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string(),
            offset: value.get("offset").and_then(Value::as_u64).unwrap_or(0),
            bytes_read: value.get("bytesRead").and_then(Value::as_u64).unwrap_or(0),
            total_bytes: value.get("totalBytes").and_then(Value::as_u64).unwrap_or(0),
            truncated: value
                .get("truncated")
                .and_then(Value::as_bool)
                .unwrap_or(false),
            is_binary: value
                .get("isBinary")
                .and_then(Value::as_bool)
                .unwrap_or(false),
            mtime_ms: value.get("mtimeMs").and_then(Value::as_i64).unwrap_or(0),
        })
    }

    pub(crate) async fn fs_write(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let path = string_param(&params, "path")
            .ok_or_else(|| RpcError::invalid_params("path is required"))?;
        let content = params
            .get("content")
            .and_then(Value::as_str)
            .ok_or_else(|| RpcError::invalid_params("content is required"))?;
        let value = zcode_core::fsservice::write(&workspace, &path, content).map_err(fs_error)?;
        encode(value)
    }

    pub(crate) async fn fs_search(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let query = string_param(&params, "query")
            .ok_or_else(|| RpcError::invalid_params("query is required"))?;
        let mode = string_param(&params, "mode").unwrap_or_else(|| "content".to_string());
        let mode = if mode == "file" { "file" } else { "content" };
        let scope = string_param(&params, "path");
        let limit = params
            .get("limit")
            .and_then(Value::as_u64)
            .unwrap_or(200)
            .clamp(1, 1000) as usize;
        let case_sensitive = bool_param(&params, "caseSensitive").unwrap_or(false);
        let value = zcode_core::fsservice::search(
            &workspace,
            &query,
            scope.as_deref(),
            mode,
            limit,
            case_sensitive,
        )
        .map_err(fs_error)?;
        let items = value
            .get("items")
            .and_then(Value::as_array)
            .map(|items| items.iter().filter_map(parse_search_item).collect())
            .unwrap_or_default();
        encode(FsSearchResult {
            items,
            truncated: value
                .get("truncated")
                .and_then(Value::as_bool)
                .unwrap_or(false),
            query: value
                .get("query")
                .and_then(Value::as_str)
                .unwrap_or(&query)
                .to_string(),
            mode: value
                .get("mode")
                .and_then(Value::as_str)
                .unwrap_or(mode)
                .to_string(),
        })
    }

    pub(crate) async fn fs_watch(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let relative = string_param(&params, "path");
        let (root, path) = zcode_core::fsservice::resolve_in_workspace(
            &workspace,
            relative.as_deref().unwrap_or(""),
        )
        .map_err(fs_error)?;
        if !path.is_dir() {
            return Err(RpcError::invalid_params("fs.not-a-directory"));
        }
        let recursive = bool_param(&params, "recursive").unwrap_or(true);
        let value = self
            .watchers
            .watch(&path.to_string_lossy(), recursive)
            .map_err(fs_error)?;
        let watch_id = value
            .get("id")
            .and_then(Value::as_str)
            .ok_or_else(|| RpcError::internal("fs.watch: missing watch id"))?
            .to_string();
        encode(FsWatchResult {
            watch_id,
            path: zcode_core::pathutil::normalize(&path),
            recursive,
        })
        .map(|mut value| {
            value["workspaceRoot"] = json!(zcode_core::pathutil::normalize(&root));
            value
        })
    }

    pub(crate) async fn fs_unwatch(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let watch_id = string_param(&params, "watchId")
            .ok_or_else(|| RpcError::invalid_params("watchId is required"))?;
        self.watchers.unwatch(&watch_id);
        Ok(json!({"ok": true, "watchId": watch_id}))
    }
}

fn parse_entry(value: &Value) -> Option<FsEntry> {
    Some(FsEntry {
        name: value.get("name").and_then(Value::as_str)?.to_string(),
        path: value.get("path").and_then(Value::as_str)?.to_string(),
        relative_path: value
            .get("relativePath")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string(),
        kind: value
            .get("kind")
            .and_then(Value::as_str)
            .unwrap_or("file")
            .to_string(),
        size: value.get("size").and_then(Value::as_u64).unwrap_or(0),
        mtime_ms: value.get("mtimeMs").and_then(Value::as_i64).unwrap_or(0),
        is_symlink: value
            .get("isSymlink")
            .and_then(Value::as_bool)
            .unwrap_or(false),
    })
}

fn parse_search_item(value: &Value) -> Option<FsSearchItem> {
    Some(FsSearchItem {
        path: value.get("path").and_then(Value::as_str)?.to_string(),
        relative_path: value
            .get("relativePath")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string(),
        line: value.get("line").and_then(Value::as_u64),
        preview: value
            .get("preview")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string(),
    })
}

fn encode<T: serde::Serialize>(value: T) -> Result<Value, RpcError> {
    serde_json::to_value(value).map_err(|error| RpcError::internal(format!("fs encode: {error}")))
}

pub(crate) fn fs_error(message: String) -> RpcError {
    let domain = message
        .split(':')
        .next()
        .filter(|code| code.starts_with("fs."))
        .unwrap_or("fs.failed")
        .to_string();
    RpcError::domain(error_codes::FS_ERROR, message, &domain, false, None)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::{test_host, test_host_with_bus};
    use serde_json::json;

    #[tokio::test]
    async fn list_read_write_and_search_round_trip() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        std::fs::create_dir_all(workspace.path().join("src")).unwrap();
        std::fs::write(workspace.path().join("src/main.rs"), "fn main() {}\n").unwrap();
        std::fs::write(workspace.path().join("README.md"), "hello workspace\n").unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let listed = host.fs_list(json!({})).await.unwrap();
        let listed: FsListResult = serde_json::from_value(listed).unwrap();
        assert!(listed.entries.iter().any(|entry| entry.name == "src"));
        assert!(listed.entries.iter().any(|entry| entry.name == "README.md"));

        let read = host.fs_read(json!({"path": "README.md"})).await.unwrap();
        let read: FsReadResult = serde_json::from_value(read).unwrap();
        assert_eq!(read.content, "hello workspace\n");
        assert!(!read.is_binary);

        let written = host
            .fs_write(json!({"path": "notes/new.txt", "content": "note\n"}))
            .await;
        // Missing parent directories are rejected, not created implicitly.
        assert!(written.is_err());
        let written = host
            .fs_write(json!({"path": "notes.txt", "content": "note\n"}))
            .await
            .unwrap();
        assert_eq!(written["bytesWritten"], 5);
        assert_eq!(
            std::fs::read_to_string(workspace.path().join("notes.txt")).unwrap(),
            "note\n"
        );

        let escape = host
            .fs_write(json!({"path": "../escape.txt", "content": "x"}))
            .await;
        assert!(escape.is_err(), "path traversal must be rejected");

        let searched = host
            .fs_search(json!({"query": "workspace", "mode": "content"}))
            .await
            .unwrap();
        let searched: FsSearchResult = serde_json::from_value(searched).unwrap();
        assert_eq!(searched.items.len(), 1);
        assert_eq!(searched.items[0].relative_path, "README.md");
        assert_eq!(searched.items[0].line, Some(1));

        let by_name = host
            .fs_search(json!({"query": "main", "mode": "file"}))
            .await
            .unwrap();
        let by_name: FsSearchResult = serde_json::from_value(by_name).unwrap();
        assert_eq!(by_name.items[0].relative_path, "src/main.rs");
    }

    #[tokio::test]
    async fn watch_emits_fs_changed_and_unwatch_stops_the_poller() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _, mut bus) =
            test_host_with_bus(home.path().to_path_buf(), workspace.path().to_path_buf());
        let watched = host.fs_watch(json!({"recursive": true})).await.unwrap();
        let watch_id = watched["watchId"].as_str().unwrap().to_string();
        assert_eq!(host.watchers.len(), 1);

        std::fs::write(workspace.path().join("changed.txt"), "first").unwrap();
        let frame = tokio::time::timeout(std::time::Duration::from_secs(10), async {
            loop {
                let frame = bus.recv().await.expect("event bus open");
                if frame["method"] == zcode_rpc::events::FS_CHANGED
                    && frame["params"]["watchId"] == watch_id
                {
                    return frame;
                }
            }
        })
        .await
        .expect("fs.changed event");
        assert!(
            frame["params"]["changedPath"]
                .as_str()
                .unwrap_or_default()
                .ends_with("changed.txt"),
            "{frame}"
        );
        assert!(frame["params"]["paths"].is_array());

        host.fs_unwatch(json!({"watchId": watch_id})).await.unwrap();
        assert_eq!(host.watchers.len(), 0);
    }

    #[tokio::test]
    async fn unwatch_requires_an_id_and_shutdown_stops_every_watcher() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        assert!(host.fs_unwatch(json!({})).await.is_err());

        host.fs_watch(json!({})).await.unwrap();
        host.fs_watch(json!({"recursive": false})).await.unwrap();
        assert_eq!(host.watchers.len(), 2);
        host.shutdown().await;
        assert_eq!(host.watchers.len(), 0);
    }
}
