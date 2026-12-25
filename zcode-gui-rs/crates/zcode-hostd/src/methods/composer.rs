//! `commands.query` / `mentions.query` — the `/` slash-command and `@`-mention candidate
//! surfaces behind the composer.
//!
//! Two data sources, exactly like the official desktop:
//! - the agent's `v4/commands/query` request (idempotency status of previously issued commands),
//!   plus the `slashCommands` catalog the agent puts in every conversation snapshot;
//! - an aggregated mention catalog: workspace file search (hostd's own `fsservice`, so no bytes
//!   leave the process), `skills/referenceCatalog` and `plugins/referenceCatalog`, optionally
//!   narrowed to one plugin tool through `plugins/mentionItems`.
//!
//! Candidate sources are independent: a failing catalog is reported in `warnings` instead of
//! failing the whole picker, which is what makes `@` usable while the agent is still cold.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::RpcError;

use crate::host::{agent_error, Host};
use crate::methods::string_param;

/// Hard caps mirrored from the agent contract (`commands.query` accepts 1..=64 keys).
const MAX_COMMAND_KEYS: usize = 64;
const DEFAULT_MENTION_LIMIT: usize = 50;
const MAX_MENTION_LIMIT: usize = 200;

impl Host {
    pub(crate) async fn commands_query(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let session_id = string_param(&params, "sessionId");

        // Status query: the exact `v4/commands/query` shape the agent validates (`commands` is a
        // 1..=64 array of `{sessionId|null, commandId}`; `clock` is a global-only probe).
        if let Some(commands) = params.get("commands").filter(|value| !value.is_null()) {
            let commands = commands.as_array().ok_or_else(|| {
                RpcError::invalid_params("commands.query: commands must be an array")
            })?;
            if commands.is_empty() || commands.len() > MAX_COMMAND_KEYS {
                return Err(RpcError::invalid_params(format!(
                    "commands.query: commands must hold 1..={MAX_COMMAND_KEYS} keys"
                )));
            }
            let mut keys = Vec::with_capacity(commands.len());
            for item in commands {
                // A bare string is the ergonomic form: it belongs to the request's session (or the
                // global/createSession bucket when no session is named).
                let key = match item {
                    Value::String(command_id) => {
                        if command_id.trim().is_empty() {
                            return Err(RpcError::invalid_params(
                                "commands.query: commandId must not be empty",
                            ));
                        }
                        json!({"sessionId": session_id, "commandId": command_id})
                    }
                    Value::Object(object) => {
                        let command_id = object
                            .get("commandId")
                            .and_then(Value::as_str)
                            .map(str::trim)
                            .filter(|value| !value.is_empty())
                            .ok_or_else(|| {
                                RpcError::invalid_params(
                                    "commands.query: every key needs a commandId",
                                )
                            })?;
                        let key_session = object
                            .get("sessionId")
                            .and_then(Value::as_str)
                            .map(String::from)
                            .or_else(|| session_id.clone());
                        json!({"sessionId": key_session, "commandId": command_id})
                    }
                    _ => {
                        return Err(RpcError::invalid_params(
                            "commands.query: keys are strings or {sessionId, commandId} objects",
                        ))
                    }
                };
                keys.push(key);
            }
            let clock = params.get("clock").and_then(Value::as_bool) == Some(true);
            let agent = self.ensure_agent(&workspace).await?;
            let mut payload = json!({"commands": keys});
            if clock {
                payload["clock"] = json!(true);
            }
            let result = agent
                .request("v4/commands/query", payload)
                .await
                .map_err(agent_error)?;
            return Ok(json!({
                "source": "agent",
                "results": result.get("results").cloned().unwrap_or_else(|| json!([])),
                "clock": result.get("clock").cloned().unwrap_or(Value::Null),
            }));
        }

        // Catalog query: the `slashCommands` the agent publishes through its session state.
        // The v4 conversation snapshot does not carry the catalog, so this falls back to
        // `session/read` (index profile, one message) when nothing was cached yet.
        let mut slash_commands = match session_id.as_deref() {
            Some(id) => self.session_projection(id).await.slash_commands,
            None => Vec::new(),
        };
        if slash_commands.is_empty() {
            if let (Some(id), Some(agent)) = (session_id.as_deref(), self.current_agent().await) {
                match agent
                    .request(
                        "session/read",
                        json!({
                            "sessionId": id,
                            "messageLimit": 1,
                            "contentProfile": "index",
                        }),
                    )
                    .await
                {
                    Ok(read) => {
                        if let Some(commands) = read.get("slashCommands").and_then(Value::as_array) {
                            self.record_slash_commands(id, commands).await;
                            slash_commands = commands.clone();
                        }
                    }
                    Err(error) => {
                        return Err(agent_error(error));
                    }
                }
            }
        }
        let needle = string_param(&params, "query")
            .unwrap_or_default()
            .to_lowercase();
        let limit = params
            .get("limit")
            .and_then(Value::as_u64)
            .map(|value| value as usize)
            .unwrap_or(DEFAULT_MENTION_LIMIT)
            .clamp(1, MAX_MENTION_LIMIT);
        let commands: Vec<Value> = slash_commands
            .iter()
            .filter(|command| matches_needle(command, &needle, &["name", "description", "inputHint"]))
            .take(limit)
            .cloned()
            .collect();
        Ok(json!({
            "source": "snapshot",
            "commands": commands,
            "results": [],
            "cached": !slash_commands.is_empty(),
        }))
    }

    pub(crate) async fn mentions_query(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(&params)?;
        let session_id = string_param(&params, "sessionId");
        let query = string_param(&params, "query").unwrap_or_default();
        let limit = params
            .get("limit")
            .and_then(Value::as_u64)
            .map(|value| value as usize)
            .unwrap_or(DEFAULT_MENTION_LIMIT)
            .clamp(1, MAX_MENTION_LIMIT);
        let needle = query.to_lowercase();
        let mut warnings: Vec<String> = Vec::new();
        let mut items: Vec<Value> = Vec::new();
        let mut sources = json!({"files": 0, "skills": 0, "plugins": 0, "pluginItems": 0});

        // 1) Workspace files. Empty `@` does not search: `fsservice::search` requires a query and
        // walking the whole tree on every keystroke would be dishonest about its cost.
        let mut file_hits = 0usize;
        if !needle.is_empty() {
            match zcode_core::fsservice::search(&workspace, &query, None, "file", limit, false) {
                Ok(value) => {
                    for item in value
                        .get("items")
                        .and_then(Value::as_array)
                        .into_iter()
                        .flatten()
                    {
                        let Some(relative) = item.get("relativePath").and_then(Value::as_str)
                        else {
                            continue;
                        };
                        file_hits += 1;
                        items.push(json!({
                            "kind": "file",
                            "id": relative,
                            "label": relative,
                            "description": item.get("name").and_then(Value::as_str).unwrap_or(""),
                            "insertText": format!("@{relative}"),
                            "source": "workspace",
                        }));
                    }
                }
                Err(error) => warnings.push(format!("workspace search unavailable: {error}")),
            }
        }
        sources["files"] = json!(file_hits);

        // 2) Plugin mention provider (`plugins/mentionItems`): needs one plugin tool, so it only
        // runs when the caller names both. Items carry the agent's own `insertText`.
        if let (Some(plugin_id), Some(tool)) = (
            string_param(&params, "pluginId"),
            string_param(&params, "tool"),
        ) {
            let session = session_id.clone().ok_or_else(|| {
                RpcError::invalid_params("mentions.query: pluginId and tool require sessionId")
            })?;
            let agent = self.ensure_agent(&workspace).await?;
            match agent
                .request(
                    "plugins/mentionItems",
                    json!({
                        "sessionId": session,
                        "pluginId": plugin_id,
                        "tool": tool,
                        "query": query,
                    }),
                )
                .await
            {
                Ok(result) => {
                    let mut count = 0usize;
                    for item in result
                        .get("items")
                        .and_then(Value::as_array)
                        .into_iter()
                        .flatten()
                    {
                        count += 1;
                        items.push(json!({
                            "kind": "pluginItem",
                            "id": item.get("id").cloned().unwrap_or(Value::Null),
                            "label": item.get("label").cloned().unwrap_or(Value::Null),
                            "description": item.get("description").cloned().unwrap_or(Value::Null),
                            "insertText": item.get("insertText").cloned().unwrap_or(Value::Null),
                            "source": "plugins",
                        }));
                    }
                    sources["pluginItems"] = json!(count);
                }
                Err(error) => warnings.push(format!("plugins/mentionItems unavailable: {error}")),
            }
        }

        // 3) + 4) Skill and plugin catalogs. Both fail closed for an unknown session on the agent
        // side; a cold/absent session simply degrades to the workspace catalog or a warning.
        if let Some(agent) = self.current_agent().await {
            let catalog_params = match &session_id {
                Some(id) => json!({
                    "workspace": Host::workspace_shape(&workspace),
                    "sessionId": id,
                }),
                None => json!({"workspace": Host::workspace_shape(&workspace)}),
            };
            match agent
                .request("skills/referenceCatalog", catalog_params.clone())
                .await
            {
                Ok(result) => {
                    let mut count = 0usize;
                    for skill in result
                        .get("skills")
                        .and_then(Value::as_array)
                        .into_iter()
                        .flatten()
                    {
                        let Some(name) = skill.get("name").and_then(Value::as_str) else {
                            continue;
                        };
                        if !matches_needle(skill, &needle, &["name", "description", "path"]) {
                            continue;
                        }
                        count += 1;
                        items.push(json!({
                            "kind": "skill",
                            "id": skill.get("id").cloned().unwrap_or(Value::Null),
                            "label": name,
                            "description": skill.get("description").cloned().unwrap_or(json!("")),
                            "insertText": format!("@{name}"),
                            "source": "skills",
                        }));
                    }
                    sources["skills"] = json!(count);
                }
                Err(error) => warnings.push(format!("skills catalog unavailable: {error}")),
            }

            match agent
                .request("plugins/referenceCatalog", catalog_params)
                .await
            {
                Ok(result) => {
                    let mut count = 0usize;
                    for plugin in result
                        .get("plugins")
                        .and_then(Value::as_array)
                        .into_iter()
                        .flatten()
                    {
                        let label = plugin
                            .get("displayName")
                            .and_then(Value::as_str)
                            .filter(|value| !value.is_empty())
                            .or_else(|| plugin.get("name").and_then(Value::as_str))
                            .unwrap_or("");
                        if label.is_empty()
                            || !matches_needle(plugin, &needle, &["name", "displayName", "description"])
                        {
                            continue;
                        }
                        count += 1;
                        items.push(json!({
                            "kind": "plugin",
                            "id": plugin.get("pluginId").cloned().unwrap_or(Value::Null),
                            "label": label,
                            "description": plugin.get("description").cloned().unwrap_or(json!("")),
                            "insertText": format!("@{label}"),
                            "source": "plugins",
                        }));
                    }
                    sources["plugins"] = json!(count);
                }
                Err(error) => warnings.push(format!("plugins catalog unavailable: {error}")),
            }
        } else {
            warnings.push("agent is cold: skill/plugin catalogs skipped".into());
        }

        // Name matches sort first so `@read` puts `README.md` above a plugin whose description
        // merely mentions "read".
        items.sort_by_key(|item| {
            let label = item
                .get("label")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_lowercase();
            let rank = if needle.is_empty() || label.starts_with(&needle) {
                0
            } else if label.contains(&needle) {
                1
            } else {
                2
            };
            (rank, label)
        });
        items.truncate(limit);

        Ok(json!({
            "items": items,
            "sources": sources,
            "warnings": warnings,
        }))
    }
}

/// Case-insensitive substring match over a few display fields of one catalog entry.
fn matches_needle(item: &Value, needle: &str, fields: &[&str]) -> bool {
    if needle.is_empty() {
        return true;
    }
    fields.iter().any(|field| {
        item.get(*field)
            .and_then(Value::as_str)
            .map(|value| value.to_lowercase().contains(needle))
            .unwrap_or(false)
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;
    use serde_json::json;

    #[test]
    fn needle_matching_reads_only_named_fields() {
        let item = json!({"name": "Compact", "description": "压缩上下文"});
        assert!(matches_needle(&item, "comp", &["name", "description"]));
        assert!(matches_needle(&item, "压缩", &["description"]));
        assert!(!matches_needle(&item, "zzz", &["name", "description"]));
        assert!(matches_needle(&item, "", &["name"]));
    }

    #[tokio::test]
    async fn command_catalog_comes_from_the_session_snapshot() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) =
            test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.record_projection(
            "s1",
            &json!({
                "slashCommands": [
                    {"name": "compact", "description": "Compact the conversation", "source": "builtin"},
                    {"name": "goal", "description": "Show the session goal", "source": "builtin"}
                ]
            }),
        )
        .await;

        let all = host.commands_query(json!({"sessionId": "s1"})).await.unwrap();
        assert_eq!(all["source"], "snapshot");
        assert_eq!(all["commands"].as_array().unwrap().len(), 2);
        assert_eq!(all["cached"], true);

        let filtered = host
            .commands_query(json!({"sessionId": "s1", "query": "compact"}))
            .await
            .unwrap();
        assert_eq!(filtered["commands"].as_array().unwrap().len(), 1);
        assert_eq!(filtered["commands"][0]["name"], "compact");

        // A session without a snapshot answers honestly with an empty catalog.
        let empty = host.commands_query(json!({"sessionId": "s2"})).await.unwrap();
        assert_eq!(empty["commands"].as_array().unwrap().len(), 0);
        assert_eq!(empty["cached"], false);
    }

    #[tokio::test]
    async fn catalog_falls_back_to_session_read_when_nothing_is_cached() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) =
            test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let _ = host
            .session_create(json!({"workspacePath": workspace.path(), "draftSessionId": "s1"}))
            .await
            .unwrap();
        let agent = factory.agents()[0].clone();
        agent.respond(
            "session/read",
            json!({"slashCommands": [
                {"name": "compact", "description": "Compact", "source": "builtin"},
                {"name": "goal", "description": "Goal", "source": "builtin"}
            ]}),
        );

        let result = host
            .commands_query(json!({"sessionId": "s1", "query": "comp"}))
            .await
            .unwrap();
        assert_eq!(result["cached"], true);
        assert_eq!(result["commands"].as_array().unwrap().len(), 1);
        assert_eq!(result["commands"][0]["name"], "compact");

        let sent = agent
            .requests
            .lock()
            .unwrap()
            .iter()
            .find(|(method, _)| method == "session/read")
            .cloned()
            .expect("session/read should be used for the catalog");
        assert_eq!(sent.1["contentProfile"], "index");
        assert_eq!(sent.1["messageLimit"], 1);

        // Second call is served from the cache: only one session/read on the wire.
        let again = host.commands_query(json!({"sessionId": "s1"})).await.unwrap();
        assert_eq!(again["commands"].as_array().unwrap().len(), 2);
        let reads = agent
            .requests
            .lock()
            .unwrap()
            .iter()
            .filter(|(method, _)| method == "session/read")
            .count();
        assert_eq!(reads, 1);
    }

    #[tokio::test]
    async fn status_probes_forward_the_agent_key_shape() {        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) =
            test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        // Warm the agent so the forwarding path has one to talk to.
        let _ = host
            .session_create(json!({"workspacePath": workspace.path(), "draftSessionId": "s1"}))
            .await
            .unwrap();
        let agent = factory.agents()[0].clone();
        agent.respond(
            "v4/commands/query",
            json!({"results": [{"key": {"sessionId": null, "commandId": "cmd-1"}, "result": "unknown"}]}),
        );

        let result = host
            .commands_query(json!({"sessionId": "s1", "commands": ["cmd-1"]}))
            .await
            .unwrap();
        assert_eq!(result["source"], "agent");
        assert_eq!(result["results"][0]["result"], "unknown");

        let sent = agent
            .requests
            .lock()
            .unwrap()
            .iter()
            .find(|(method, _)| method == "v4/commands/query")
            .cloned()
            .expect("v4/commands/query should be sent");
        assert_eq!(sent.1["commands"][0]["sessionId"], "s1");
        assert_eq!(sent.1["commands"][0]["commandId"], "cmd-1");
    }

    #[tokio::test]
    async fn mention_candidates_cover_files_and_survive_a_cold_agent() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        std::fs::write(workspace.path().join("README.md"), "e2e workspace\n").unwrap();
        let (host, _) =
            test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let result = host
            .mentions_query(json!({"query": "readme", "sessionId": "s1"}))
            .await
            .unwrap();
        let items = result["items"].as_array().unwrap();
        assert!(
            items.iter().any(|item| item["kind"] == "file"
                && item["insertText"] == "@README.md"),
            "file candidate missing: {result}"
        );
        assert_eq!(result["sources"]["files"], 1);
        let warnings = result["warnings"].as_array().unwrap();
        assert!(
            warnings.iter().any(|warning| warning
                .as_str()
                .unwrap_or("")
                .contains("agent is cold")),
            "cold agent warning missing: {result}"
        );
    }
}
