//! `workspace.hooksTrustGrant` / `workspace.mcpTrust` — the workspace trust review.
//!
//! Both surfaces exist because running workspace code (hooks) and connecting third-party MCP
//! servers require an explicit, digest-bound grant:
//!
//! - **MCP**: `workspace/mcp/trust {workspace, serverName, declarationDigest, trusted}`. The
//!   digest comes from `mcp/list` `mode:"status"` → `statuses[name].workspaceTrust`, so hostd
//!   re-publishes that list (`action:"list"`) as the review source and forwards the grant.
//! - **Hooks**: `workspace/hooks/trustGrant {workspace, bundleDigest, hookDeclarationDigest}`.
//!   The hook declaration digest is computed by the agent from the workspace config, so hostd
//!   offers the two paths the desktop actually has:
//!   * `action:"approve"` answers the agent's own `workspaceHookReview` interaction (identity and
//!     `bundleDigest` are lifted verbatim from the conversation snapshot) with the v4 command
//!     `respondWorkspaceHookReview`;
//!   * `action:"grant"` forwards a digest pair the caller already has.
//!
//! Nothing here writes files: the trust store belongs to the agent.

use std::sync::Arc;

use serde_json::{json, Map, Value};
use zcode_rpc::RpcError;

use crate::host::{agent_error, command_retry, Host};
use crate::methods::{bool_param, plugins::require_digest, string_param};

impl Host {
    pub(crate) async fn workspace_hooks_trust_grant(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let action = string_param(&params, "action").unwrap_or_else(|| {
            if params.get("hookDeclarationDigest").is_some() {
                "grant".into()
            } else {
                "list".into()
            }
        });
        match action.as_str() {
            "list" => self.hooks_review_list(&params).await,
            "approve" => self.hooks_review_approve(&params).await,
            "grant" => {
                let bundle_digest = require_digest(&params, "bundleDigest")?;
                let declaration_digest = require_digest(&params, "hookDeclarationDigest")?;
                let workspace = self.workspace_from_params(&params)?;
                let agent = self.ensure_agent(&workspace).await?;
                let result = agent
                    .request(
                        "workspace/hooks/trustGrant",
                        json!({
                            "workspace": Host::workspace_shape(&workspace),
                            "bundleDigest": bundle_digest,
                            "hookDeclarationDigest": declaration_digest,
                        }),
                    )
                    .await
                    .map_err(agent_error)?;
                Ok(json!({
                    "path": "digest-grant",
                    "accepted": result.get("accepted").cloned().unwrap_or(json!(false)),
                    "reasonCode": result.get("reasonCode").cloned().unwrap_or(Value::Null),
                }))
            }
            other => Err(RpcError::invalid_params(format!(
                "workspace.hooksTrustGrant: unknown action '{other}' (list|approve|grant)"
            ))),
        }
    }

    /// Publish the pending hook review the agent put in this session's snapshot.
    async fn hooks_review_list(self: &Arc<Self>, params: &Value) -> Result<Value, RpcError> {
        let session_id = string_param(params, "sessionId");
        let projection = match session_id.as_deref() {
            Some(session) => self.session_projection(session).await,
            None => self.latest_hook_projection().await,
        };
        Ok(json!({
            "admission": projection.hook_admission,
            "review": projection.hook_review,
            "mcpAdmission": projection.mcp_admission,
        }))
    }

    /// Trust the reviewed hook items by answering the agent's review flow.
    async fn hooks_review_approve(self: &Arc<Self>, params: &Value) -> Result<Value, RpcError> {
        let session_id = string_param(params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("workspace.hooksTrustGrant: sessionId is required to approve a review"))?;
        let review_item_ids: Vec<String> = params
            .get("reviewItemIds")
            .and_then(Value::as_array)
            .map(|items| {
                items
                    .iter()
                    .filter_map(Value::as_str)
                    .map(str::trim)
                    .filter(|value| !value.is_empty())
                    .map(String::from)
                    .collect()
            })
            .unwrap_or_default();
        if review_item_ids.is_empty() {
            return Err(RpcError::invalid_params(
                "workspace.hooksTrustGrant: reviewItemIds must list at least one reviewed hook",
            ));
        }

        // The review flow identity comes from the agent's own pending interaction; anything the
        // caller supplies only overrides it (e.g. a replayed review).
        let projection = self.session_projection(&session_id).await;
        let review = projection.hook_review.unwrap_or(Value::Null);
        let field = |key: &str| {
            string_param(params, key)
                .or_else(|| {
                    review
                        .get(key)
                        .and_then(Value::as_str)
                        .map(String::from)
                })
        };
        let review_flow_id = field("reviewFlowId").ok_or_else(|| {
            RpcError::invalid_params(
                "workspace.hooksTrustGrant: reviewFlowId is required (no pending hook review in this session)",
            )
        })?;
        let interaction_id = field("interactionId").ok_or_else(|| {
            RpcError::invalid_params("workspace.hooksTrustGrant: interactionId is required")
        })?;
        let bundle_digest = field("bundleDigest")
            .ok_or_else(|| RpcError::invalid_params("workspace.hooksTrustGrant: bundleDigest is required"))?;
        let workspace_identity = field("workspaceIdentity");
        let generation = params
            .get("generation")
            .and_then(Value::as_u64)
            .or_else(|| review.get("generation").and_then(Value::as_u64))
            .ok_or_else(|| RpcError::invalid_params("workspace.hooksTrustGrant: generation is required"))?;
        let task_id = field("taskId");
        let run_id = field("runId");

        let mut payload = Map::new();
        payload.insert("reviewFlowId".into(), json!(review_flow_id));
        payload.insert("generation".into(), json!(generation));
        payload.insert("interactionId".into(), json!(interaction_id));
        payload.insert("bundleDigest".into(), json!(bundle_digest));
        payload.insert(
            "decision".into(),
            json!({"action": "trust_selected", "reviewItemIds": review_item_ids}),
        );
        if let Some(workspace_identity) = workspace_identity {
            payload.insert("workspaceIdentity".into(), json!(workspace_identity));
        }
        if let Some(task_id) = task_id {
            payload.insert("taskId".into(), json!(task_id));
        }
        if let Some(run_id) = run_id {
            payload.insert("runId".into(), json!(run_id));
        }

        let workspace = self.workspace_from_params(params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let envelope = Host::command_envelope(
            agent.client_id(),
            &workspace,
            Some(&session_id),
            "respondWorkspaceHookReview",
            Value::Object(payload),
        );
        let ack = command_retry(&agent, envelope).await?;
        Ok(json!({
            "path": "review-command",
            "accepted": ack.get("status").and_then(Value::as_str) == Some("accepted"),
            "reasonCode": ack.get("reasonCode").cloned().unwrap_or(Value::Null),
            "ack": ack,
        }))
    }

    /// The hook review can arrive before any session is pinned in the caller; pick whichever
    /// session currently carries a review so `action:"list"` is still useful.
    async fn latest_hook_projection(&self) -> crate::host::SessionProjection {
        let session = {
            let state = self.state.lock().await;
            state
                .projections
                .iter()
                .find(|(_, projection)| {
                    projection.hook_review.is_some()
                        || !projection.hook_admission.is_null()
                })
                .map(|(session, _)| session.clone())
        };
        match session {
            Some(session) => self.session_projection(&session).await,
            None => Default::default(),
        }
    }

    pub(crate) async fn workspace_mcp_trust(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let action = string_param(&params, "action").unwrap_or_else(|| {
            if params.get("serverName").is_some() {
                "set".into()
            } else {
                "list".into()
            }
        });
        match action.as_str() {
            "list" => self.mcp_trust_list(&params).await,
            "set" | "trust" | "revoke" => {
                let server_name = string_param(&params, "serverName").ok_or_else(|| {
                    RpcError::invalid_params("workspace.mcpTrust: serverName is required")
                })?;
                let digest = require_digest(&params, "declarationDigest")?;
                let trusted = bool_param(&params, "trusted").ok_or_else(|| {
                    RpcError::invalid_params(
                        "workspace.mcpTrust: trusted is required (true grants, false revokes)",
                    )
                })?;
                let workspace = self.workspace_from_params(&params)?;
                let agent = self.ensure_agent(&workspace).await?;
                let result = agent
                    .request(
                        "workspace/mcp/trust",
                        json!({
                            "workspace": Host::workspace_shape(&workspace),
                            "serverName": server_name,
                            "declarationDigest": digest,
                            "trusted": trusted,
                        }),
                    )
                    .await
                    .map_err(agent_error)?;
                Ok(json!({
                    "accepted": result.get("accepted").cloned().unwrap_or(json!(false)),
                    "reasonCode": result.get("reasonCode").cloned().unwrap_or(Value::Null),
                }))
            }
            other => Err(RpcError::invalid_params(format!(
                "workspace.mcpTrust: unknown action '{other}' (list|set)"
            ))),
        }
    }

    /// The trust window's data: the agent's live MCP status snapshot (which embeds
    /// `workspaceTrust.declarationDigest`) for every configured server.
    async fn mcp_trust_list(self: &Arc<Self>, params: &Value) -> Result<Value, RpcError> {
        let workspace = self.workspace_from_params(params)?;
        let configured = zcode_core::mcp::load(
            &self.home,
            &workspace.to_string_lossy(),
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap_or_else(|_| json!({"servers": []}));
        let mut wire = Vec::new();
        let mut warnings = Vec::new();
        for server in configured
            .get("servers")
            .and_then(Value::as_array)
            .into_iter()
            .flatten()
        {
            match mcp_wire_declaration(server) {
                Some(declaration) => wire.push(declaration),
                None => warnings.push(format!(
                    "{}: declaration cannot be sent to the agent (missing command/url)",
                    server.get("name").and_then(Value::as_str).unwrap_or("?")
                )),
            }
        }

        let agent = self.ensure_agent(&workspace).await?;
        let statuses = agent
            .request(
                "mcp/list",
                json!({
                    "workspace": Host::workspace_shape(&workspace),
                    "mode": "status",
                    "mcpServers": wire,
                }),
            )
            .await
            .map_err(agent_error)?;

        let mut servers = Vec::new();
        if let Some(map) = statuses.get("statuses").and_then(Value::as_object) {
            for (name, snapshot) in map {
                let trust = snapshot.get("workspaceTrust");
                servers.push(json!({
                    "name": name,
                    "status": snapshot.get("status").cloned().unwrap_or(Value::Null),
                    "transport": snapshot.get("transport").cloned().unwrap_or(Value::Null),
                    "toolCount": snapshot.get("toolCount").cloned().unwrap_or(json!(0)),
                    "trusted": trust
                        .and_then(|value| value.get("trusted"))
                        .and_then(Value::as_bool)
                        .unwrap_or(false),
                    "declarationDigest": trust
                        .and_then(|value| value.get("declarationDigest"))
                        .cloned()
                        .unwrap_or(Value::Null),
                    "display": trust
                        .and_then(|value| value.get("display"))
                        .cloned()
                        .unwrap_or(Value::Null),
                    "sourcePaths": trust
                        .and_then(|value| value.get("sourcePaths"))
                        .cloned()
                        .unwrap_or_else(|| json!([])),
                    "configuredEnabled": trust
                        .and_then(|value| value.get("configuredEnabled"))
                        .cloned()
                        .unwrap_or(Value::Null),
                    "error": snapshot.get("error").cloned().unwrap_or(Value::Null),
                }));
            }
        }
        servers.sort_by(|left, right| {
            left.get("name")
                .and_then(Value::as_str)
                .unwrap_or("")
                .cmp(right.get("name").and_then(Value::as_str).unwrap_or(""))
        });
        Ok(json!({"servers": servers, "warnings": warnings}))
    }
}

/// Translate one `mcp.list` config record into the agent's strict declaration shape.
fn mcp_wire_declaration(server: &Value) -> Option<Value> {
    let name = server.get("name").and_then(Value::as_str)?;
    let config = server.get("config")?;
    let transport = config
        .get("type")
        .and_then(Value::as_str)
        .unwrap_or("stdio");
    if transport == "http" || transport == "sse" {
        let url = config.get("url").and_then(Value::as_str)?;
        return Some(json!({
            "name": name,
            "type": transport,
            "url": url,
            "headers": key_value_entries(config.get("headers")),
        }));
    }
    let command = config.get("command").and_then(Value::as_str)?;
    let args: Vec<Value> = config
        .get("args")
        .and_then(Value::as_array)
        .map(|items| items.iter().filter(|item| item.is_string()).cloned().collect())
        .unwrap_or_default();
    Some(json!({
        "name": name,
        "command": command,
        "args": args,
        "env": key_value_entries(config.get("env")),
    }))
}

/// `{KEY: "value"}` → `[{name: KEY, value: "value"}]` (the protocol's entry list form).
fn key_value_entries(source: Option<&Value>) -> Vec<Value> {
    source
        .and_then(Value::as_object)
        .map(|map| {
            map.iter()
                .filter_map(|(name, value)| {
                    value.as_str().map(|value| json!({"name": name, "value": value}))
                })
                .collect()
        })
        .unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn mcp_trust_list_republishes_the_agent_status_snapshot() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let config_dir = home.path().join(".zcode/cli");
        std::fs::create_dir_all(&config_dir).unwrap();
        std::fs::write(
            config_dir.join("config.json"),
            r#"{"mcp":{"servers":{"files":{"command":"npx","args":["-y","@mcp/files"]}}}}"#,
        )
        .unwrap();
        let (host, factory) =
            test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let _ = host
            .session_create(json!({"workspacePath": workspace.path(), "draftSessionId": "s1"}))
            .await
            .unwrap();
        let agent = factory.agents()[0].clone();
        agent.respond(
            "mcp/list",
            json!({"statuses": {"files": {
                "status": "untrusted",
                "transport": "stdio",
                "toolCount": 0,
                "updatedAt": "2026-01-01T00:00:00.000Z",
                "workspaceTrust": {
                    "declarationDigest": "a".repeat(64),
                    "sourcePaths": ["/ws/.zcode/config.json"],
                    "display": "files",
                    "trusted": false,
                    "configuredEnabled": true,
                    "transport": "stdio"
                }
            }}}),
        );

        let result = host.workspace_mcp_trust(json!({})).await.unwrap();
        let servers = result["servers"].as_array().unwrap();
        assert_eq!(servers.len(), 1);
        assert_eq!(servers[0]["name"], "files");
        assert_eq!(servers[0]["trusted"], false);
        assert_eq!(servers[0]["declarationDigest"], "a".repeat(64));

        let sent = agent
            .requests
            .lock()
            .unwrap()
            .iter()
            .find(|(method, _)| method == "mcp/list")
            .cloned()
            .expect("mcp/list should be sent");
        assert_eq!(sent.1["mode"], "status");
        assert_eq!(sent.1["mcpServers"][0]["command"], "npx");
        assert_eq!(sent.1["mcpServers"][0]["args"][0], "-y");
        assert!(sent.1["mcpServers"][0]["env"].is_array());
    }

    #[tokio::test]
    async fn mcp_trust_set_forwards_the_digest_pair() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) =
            test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let _ = host
            .session_create(json!({"workspacePath": workspace.path(), "draftSessionId": "s1"}))
            .await
            .unwrap();
        let agent = factory.agents()[0].clone();
        agent.respond("workspace/mcp/trust", json!({"accepted": true}));

        let result = host
            .workspace_mcp_trust(json!({
                "serverName": "files",
                "declarationDigest": "b".repeat(64),
                "trusted": true,
            }))
            .await
            .unwrap();
        assert_eq!(result["accepted"], true);

        let sent = agent
            .requests
            .lock()
            .unwrap()
            .iter()
            .find(|(method, _)| method == "workspace/mcp/trust")
            .cloned()
            .expect("workspace/mcp/trust should be sent");
        assert_eq!(sent.1["serverName"], "files");
        assert_eq!(sent.1["trusted"], true);
    }

    #[tokio::test]
    async fn mcp_trust_rejects_a_malformed_digest() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) =
            test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host
            .workspace_mcp_trust(json!({
                "serverName": "files",
                "declarationDigest": "xyz",
                "trusted": true,
            }))
            .await
            .unwrap_err();
        assert_eq!(error.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }

    #[tokio::test]
    async fn hook_review_approve_sends_the_agent_review_command() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) =
            test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let _ = host
            .session_create(json!({"workspacePath": workspace.path(), "draftSessionId": "s1"}))
            .await
            .unwrap();
        host.record_projection(
            "s1",
            &json!({
                "workspaceHookAdmission": {"pendingCount": 1, "bundleDigest": "c".repeat(64)},
                "pendingInteractions": [{
                    "interactionId": "hook_review_1",
                    "kind": "workspaceHookReview",
                    "payload": {
                        "kind": "workspaceHookReview",
                        "reviewFlowId": "flow_1",
                        "generation": 2,
                        "interactionId": "hook_review_1",
                        "sessionId": "s1",
                        "taskId": "task_1",
                        "runId": "run_1",
                        "workspaceIdentity": "ws-1",
                        "bundleDigest": "c".repeat(64),
                        "items": [{"reviewItemId": "workspace-hook-0-SessionStart-0-0"}]
                    }
                }]
            }),
        )
        .await;
        let agent = factory.agents()[0].clone();

        let listed = host
            .workspace_hooks_trust_grant(json!({"action": "list", "sessionId": "s1"}))
            .await
            .unwrap();
        assert_eq!(listed["admission"]["pendingCount"], 1);
        assert_eq!(listed["review"]["reviewFlowId"], "flow_1");

        let approved = host
            .workspace_hooks_trust_grant(json!({
                "action": "approve",
                "sessionId": "s1",
                "reviewItemIds": ["workspace-hook-0-SessionStart-0-0"],
            }))
            .await
            .unwrap();
        assert_eq!(approved["path"], "review-command");
        assert_eq!(approved["accepted"], true);

        let sent = agent.commands.lock().unwrap().clone();
        let command = sent
            .iter()
            .find(|command| command["type"] == "respondWorkspaceHookReview")
            .expect("respondWorkspaceHookReview command");
        assert_eq!(command["payload"]["reviewFlowId"], "flow_1");
        assert_eq!(command["payload"]["generation"], 2);
        assert_eq!(command["payload"]["decision"]["action"], "trust_selected");
        assert_eq!(
            command["payload"]["decision"]["reviewItemIds"][0],
            "workspace-hook-0-SessionStart-0-0"
        );
    }

    #[tokio::test]
    async fn hook_digest_grant_forwards_the_pair() {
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
            "workspace/hooks/trustGrant",
            json!({"accepted": false, "reasonCode": "workspace_hooks_bundle_changed"}),
        );

        let result = host
            .workspace_hooks_trust_grant(json!({
                "action": "grant",
                "bundleDigest": "d".repeat(64),
                "hookDeclarationDigest": "e".repeat(64),
            }))
            .await
            .unwrap();
        assert_eq!(result["path"], "digest-grant");
        assert_eq!(result["accepted"], false);
        assert_eq!(result["reasonCode"], "workspace_hooks_bundle_changed");
    }
}
