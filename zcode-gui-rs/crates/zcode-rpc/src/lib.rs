//! Domain RPC v1 — wire contract shared by `zcode-hostd` and the future Avalonia client.
//!
//! The transport is newline-delimited UTF-8 JSON (NDJSON) carrying JSON-RPC 2.0 messages.
//! stdout is reserved for protocol frames; all diagnostics go to stderr.

use serde::{Deserialize, Serialize};
use serde_json::{json, Map, Value};

/// Protocol identifier negotiated by `host.hello`.
pub const PROTOCOL_VERSION: &str = "zcode.domain/1";

/// Hard cap for one NDJSON frame. Keeps a malformed/hostile client from allocating without
/// bound; binary payloads are chunked well below this.
pub const MAX_FRAME_BYTES: usize = 1024 * 1024;

/// Stable JSON-RPC error codes. Domain errors live in `-32000..=-32099`.
pub mod error_codes {
    pub const PARSE_ERROR: i64 = -32700;
    pub const INVALID_REQUEST: i64 = -32600;
    pub const METHOD_NOT_FOUND: i64 = -32601;
    pub const INVALID_PARAMS: i64 = -32602;
    pub const INTERNAL_ERROR: i64 = -32603;

    /// Agent is starting, restarting, or otherwise temporarily unavailable.
    pub const AGENT_UNAVAILABLE: i64 = -32010;
    /// The agent rejected the command (v4 ACK status != accepted).
    pub const AGENT_REJECTED: i64 = -32011;
    /// Local storage (tasks-index/settings) failed.
    pub const STORAGE_ERROR: i64 = -32020;
    /// Authentication flow failed or is unavailable.
    pub const AUTH_ERROR: i64 = -32030;
    /// Git command failed (not a repository, dirty checkout, timeout, …).
    pub const GIT_ERROR: i64 = -32040;
    /// Worktree management refused or failed (in use, dirty, not managed, …).
    pub const WORKTREE_ERROR: i64 = -32050;
    /// PTY could not be opened/written/resized, or the id is unknown.
    pub const PTY_ERROR: i64 = -32060;
    /// Workspace filesystem operation failed (outside the workspace, symlink, too large, …).
    pub const FS_ERROR: i64 = -32070;
    /// Provider configuration is invalid or the provider was not found.
    pub const PROVIDER_ERROR: i64 = -32080;
    /// MCP configuration is invalid or the server/scope was not found.
    pub const MCP_ERROR: i64 = -32090;
    /// Skill management refused (read-only plugin skill, path outside the managed roots, …).
    pub const SKILLS_ERROR: i64 = -32100;
    /// Subagent management refused (reserved name, path outside the agent roots, …).
    pub const SUBAGENT_ERROR: i64 = -32110;
    /// Task-group organization refused (stale node, unknown group, …).
    pub const TASK_GROUP_ERROR: i64 = -32120;
    /// Attachment upload/read failed (missing file, too large, bad base64, agent abort, …).
    pub const ATTACHMENT_ERROR: i64 = -32130;
    /// Automation storage refused the request (limit reached, invalid cron, unknown id, …).
    pub const AUTOMATION_ERROR: i64 = -32140;
    /// Off-peak task edit refused (unknown id, terminal state, missing model selection, …).
    pub const OFFPEAK_ERROR: i64 = -32150;
    /// Remote SSH workspace refused (bad target, unknown host, connect/tunnel failure, …).
    pub const REMOTE_ERROR: i64 = -32160;
    /// Local memory file refused (bad scope/name, path traversal, symlink escape, too large).
    pub const MEMORY_ERROR: i64 = -32170;
    /// Workflow request refused or malformed.
    pub const WORKFLOW_ERROR: i64 = -32180;
    /// System integration refused (bad path, unknown editor, launch failure).
    pub const SYSTEM_ERROR: i64 = -32190;
    /// Diagnostics export/read refused.
    pub const DIAGNOSTICS_ERROR: i64 = -32200;
}

/// JSON-RPC request id. Strings are the canonical form in Domain RPC v1; numbers are accepted
/// for compatibility with the agent's stdio protocol; `null` only appears in parse-error
/// responses (JSON-RPC has no id to echo in that case).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(untagged)]
pub enum Id {
    Number(i64),
    String(String),
    Null,
}

impl Id {
    /// Stable map key for pending interactions.
    pub fn as_key(&self) -> String {
        match self {
            Id::Number(value) => value.to_string(),
            Id::String(value) => value.clone(),
            Id::Null => "null".to_string(),
        }
    }
}

impl From<&str> for Id {
    fn from(value: &str) -> Self {
        Id::String(value.to_string())
    }
}

/// A validated incoming request or notification.
#[derive(Debug, Clone)]
pub enum Incoming {
    Request(Request),
    Notification(Notification),
}

#[derive(Debug, Clone)]
pub struct Request {
    pub id: Id,
    pub method: String,
    pub params: Value,
}

impl Request {
    pub fn new(id: impl Into<Id>, method: impl Into<String>, params: Value) -> Self {
        Self {
            id: id.into(),
            method: method.into(),
            params,
        }
    }
}

#[derive(Debug, Clone)]
pub struct Notification {
    pub method: String,
    pub params: Value,
}

/// JSON-RPC error object.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct RpcError {
    pub code: i64,
    pub message: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub data: Option<Value>,
}

impl RpcError {
    pub fn new(code: i64, message: impl Into<String>) -> Self {
        Self {
            code,
            message: message.into(),
            data: None,
        }
    }

    pub fn with_data(mut self, data: Value) -> Self {
        self.data = Some(data);
        self
    }

    pub fn parse(message: impl Into<String>) -> Self {
        Self::new(error_codes::PARSE_ERROR, message)
    }

    pub fn invalid_request(message: impl Into<String>) -> Self {
        Self::new(error_codes::INVALID_REQUEST, message)
    }

    pub fn invalid_params(message: impl Into<String>) -> Self {
        Self::new(error_codes::INVALID_PARAMS, message)
    }

    pub fn method_not_found(method: &str) -> Self {
        Self::new(
            error_codes::METHOD_NOT_FOUND,
            format!("unknown method: {method}"),
        )
    }

    pub fn internal(message: impl Into<String>) -> Self {
        Self::new(error_codes::INTERNAL_ERROR, message)
    }

    /// Domain error with a machine-readable code and retry hint.
    pub fn domain(
        code: i64,
        message: impl Into<String>,
        domain_code: &str,
        retryable: bool,
        retry_after_ms: Option<u64>,
    ) -> Self {
        let mut data = Map::new();
        data.insert("code".into(), json!(domain_code));
        data.insert("retryable".into(), json!(retryable));
        if let Some(delay) = retry_after_ms {
            data.insert("retryAfterMs".into(), json!(delay));
        }
        Self::new(code, message).with_data(Value::Object(data))
    }
}

impl std::fmt::Display for RpcError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "[{}] {}", self.code, self.message)
    }
}

impl std::error::Error for RpcError {}

/// JSON-RPC response with exactly one of `result` / `error`.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Response {
    pub jsonrpc: String,
    pub id: Id,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub result: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<RpcError>,
}

impl Response {
    pub fn success(id: Id, result: Value) -> Self {
        Self {
            jsonrpc: "2.0".into(),
            id,
            result: Some(result),
            error: None,
        }
    }

    pub fn failure(id: Id, error: RpcError) -> Self {
        Self {
            jsonrpc: "2.0".into(),
            id,
            result: None,
            error: Some(error),
        }
    }
}

/// Parse one NDJSON frame.
///
/// Validation is intentionally strict: our client is generated from this same crate, so a bad
/// frame is a bug, not something to guess around.
pub fn parse_frame(line: &str) -> Result<Incoming, RpcError> {
    let line = line.trim_end_matches(['\r', '\n']);
    if line.trim().is_empty() {
        return Err(RpcError::invalid_request("empty frame"));
    }
    if line.len() > MAX_FRAME_BYTES {
        return Err(RpcError::invalid_request(format!(
            "frame exceeds {MAX_FRAME_BYTES} bytes"
        )));
    }
    let value: Value = serde_json::from_str(line)
        .map_err(|err| RpcError::parse(format!("invalid JSON: {err}")))?;
    let object = value
        .as_object()
        .ok_or_else(|| RpcError::invalid_request("frame must be a JSON object"))?;

    if object.get("jsonrpc").and_then(Value::as_str) != Some("2.0") {
        return Err(RpcError::invalid_request("jsonrpc must be \"2.0\""));
    }

    let method = object
        .get("method")
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|method| !method.is_empty())
        .ok_or_else(|| RpcError::invalid_request("method is required"))?
        .to_string();

    let params = object.get("params").cloned().unwrap_or(Value::Null);
    if !params.is_null() && !params.is_object() {
        return Err(RpcError::invalid_params("params must be an object"));
    }

    match object.get("id") {
        None => Ok(Incoming::Notification(Notification { method, params })),
        Some(Value::Null) => Ok(Incoming::Request(Request {
            id: Id::Null,
            method,
            params,
        })),
        Some(Value::String(value)) => Ok(Incoming::Request(Request {
            id: Id::String(value.clone()),
            method,
            params,
        })),
        Some(Value::Number(value)) => {
            let number = value
                .as_i64()
                .ok_or_else(|| RpcError::invalid_request("id must be an integer or string"))?;
            Ok(Incoming::Request(Request {
                id: Id::Number(number),
                method,
                params,
            }))
        }
        Some(_) => Err(RpcError::invalid_request(
            "id must be a string, integer or null",
        )),
    }
}

/// Encode a JSON-RPC frame as one NDJSON line (without the trailing newline).
pub fn encode_frame<T: Serialize>(value: &T) -> Result<Vec<u8>, RpcError> {
    let mut bytes = serde_json::to_vec(value)
        .map_err(|err| RpcError::internal(format!("encode frame: {err}")))?;
    if bytes.len() > MAX_FRAME_BYTES {
        return Err(RpcError::internal("outgoing frame exceeds frame limit"));
    }
    bytes.push(b'\n');
    Ok(bytes)
}

/// One-way event notification (`evt.*`). `params` is forwarded verbatim; callers include
/// `topic`/`subscriptionId`/`payload` as needed.
pub fn event(method: &str, params: Value) -> Value {
    json!({"jsonrpc": "2.0", "method": method, "params": params})
}

/// Canonical method names. Aliases kept only where the design doc and the agreed milestone
/// wording disagreed (see `ALIASES`).
pub mod methods {
    pub const HOST_HELLO: &str = "host.hello";
    pub const HOST_PING: &str = "host.ping";
    pub const HOST_SHUTDOWN: &str = "host.shutdown";
    pub const HOST_METRICS: &str = "host.metrics";

    pub const PROJECT_LIST: &str = "project.list";
    pub const PROJECT_TREE: &str = "project.tree";
    pub const PROJECT_CREATE: &str = "project.create";
    pub const PROJECT_UPDATE: &str = "project.update";
    pub const PROJECT_DELETE: &str = "project.delete";
    pub const PROJECT_REORDER: &str = "project.reorder";
    pub const PROJECT_MEASURE: &str = "project.measure";
    pub const PROJECT_LIST_DELETED: &str = "project.listDeleted";
    pub const PROJECT_RESTORE: &str = "project.restore";
    pub const PROJECT_PURGE_DATA: &str = "project.purgeData";

    pub const TASK_LIST: &str = "task.list";
    pub const TASK_GET: &str = "task.get";
    pub const TASK_META: &str = "task.meta";
    pub const TASK_GROUP_LIST: &str = "task.group.list";
    pub const TASK_GROUP_SAVE: &str = "task.group.save";
    pub const TASK_GROUP_MOVE: &str = "task.group.move";
    pub const TASK_GROUP_UNGROUP: &str = "task.group.ungroup";
    pub const TASK_GROUP_REORDER: &str = "task.group.reorder";
    pub const TASK_GROUP_DELETE: &str = "task.group.delete";
    pub const TASK_GROUP_ADMIT: &str = "task.group.admit";
    pub const TASK_MOVE: &str = "task.move";
    pub const TASK_ARCHIVE: &str = "task.archive";
    pub const TASK_DELETE: &str = "task.delete";

    pub const SESSION_CREATE: &str = "session.create";
    pub const SESSION_LIST: &str = "session.list";
    pub const SESSION_SUBSCRIBE: &str = "session.subscribe";
    pub const SESSION_UNSUBSCRIBE: &str = "session.unsubscribe";
    pub const SESSION_ROWS_RANGE: &str = "session.rowsRange";
    pub const SESSION_SEND: &str = "session.send";
    pub const SESSION_INTERRUPT: &str = "session.interrupt";
    pub const SESSION_CLOSE: &str = "session.close";
    pub const SESSION_SET: &str = "session.set";
    pub const INTERACTION_RESOLVE: &str = "interaction.resolve";
    pub const INTERACTION_CANCEL: &str = "interaction.cancel";

    pub const AUTH_STATUS: &str = "auth.status";
    pub const AUTH_START: &str = "auth.start";
    pub const AUTH_POLL: &str = "auth.poll";
    pub const AUTH_CANCEL: &str = "auth.cancel";
    pub const AUTH_LOGOUT: &str = "auth.logout";
    pub const AUTH_CALLBACK: &str = "auth.callback";

    pub const MODEL_LIST: &str = "model.list";
    pub const MODEL_VIEW: &str = "model.view";
    pub const MODEL_SELECT: &str = "model.select";

    pub const GIT_STATUS: &str = "git.status";
    pub const GIT_CHANGES: &str = "git.changes";
    pub const GIT_DIFF: &str = "git.diff";
    pub const GIT_STAGE: &str = "git.stage";
    pub const GIT_UNSTAGE: &str = "git.unstage";
    pub const GIT_DISCARD: &str = "git.discard";
    pub const GIT_COMMIT: &str = "git.commit";
    pub const GIT_BRANCHES: &str = "git.branches";
    pub const GIT_COMMIT_MESSAGE: &str = "git.generateCommitMessage";

    pub const WORKTREE_LIST: &str = "worktree.list";
    pub const WORKTREE_CREATE: &str = "worktree.create";
    pub const WORKTREE_REMOVE: &str = "worktree.remove";

    pub const PTY_OPEN: &str = "pty.open";
    pub const PTY_WRITE: &str = "pty.write";
    pub const PTY_RESIZE: &str = "pty.resize";
    pub const PTY_CLOSE: &str = "pty.close";

    pub const FS_LIST: &str = "fs.list";
    pub const FS_READ: &str = "fs.read";
    pub const FS_WRITE: &str = "fs.write";
    pub const FS_SEARCH: &str = "fs.search";
    pub const FS_WATCH: &str = "fs.watch";
    pub const FS_UNWATCH: &str = "fs.unwatch";

    pub const SETTING_GET: &str = "setting.get";
    pub const SETTING_UPDATE: &str = "setting.update";
    pub const SETTING_GET_USER_INSTRUCTIONS: &str = "setting.getUserInstructions";
    pub const SETTING_SAVE_USER_INSTRUCTIONS: &str = "setting.saveUserInstructions";

    pub const PROVIDER_LIST: &str = "provider.list";
    pub const PROVIDER_SAVE: &str = "provider.save";
    pub const PROVIDER_DELETE: &str = "provider.delete";
    pub const PROVIDER_SET_ENABLED: &str = "provider.setEnabled";
    pub const PROVIDER_TEST_CONNECTIVITY: &str = "provider.testConnectivity";

    // M5.2 management surfaces: MCP, skills, subagents. Each is a thin, audited wrapper over
    // the matching `zcode_core` module; none of them exposes a raw file write.
    pub const MCP_LIST: &str = "mcp.list";
    pub const MCP_SAVE: &str = "mcp.save";
    pub const MCP_DELETE: &str = "mcp.delete";
    pub const MCP_SET_ENABLED: &str = "mcp.setEnabled";

    pub const SKILLS_LIST: &str = "skills.list";
    pub const SKILLS_READ: &str = "skills.read";
    pub const SKILLS_SAVE: &str = "skills.save";
    pub const SKILLS_DELETE: &str = "skills.delete";
    pub const SKILLS_SET_ENABLED: &str = "skills.setEnabled";

    pub const SUBAGENTS_LIST: &str = "subagents.list";
    pub const SUBAGENTS_SAVE: &str = "subagents.save";
    pub const SUBAGENTS_DELETE: &str = "subagents.delete";
    pub const SUBAGENTS_SET_ENABLED: &str = "subagents.setEnabled";
    pub const SUBAGENTS_SET_BUILT_IN_MODEL_OVERRIDE: &str = "subagents.setBuiltInModelOverride";

    // M5.3 session capabilities: attachment transport, checkpoints/rewind/fork, usage stats and
    // gap healing. Each wraps the matching v4 agent method; file bytes never enter a renderer
    // frame un-chunked.
    pub const ATTACHMENT_UPLOAD: &str = "attachment.upload";
    pub const ATTACHMENT_READ: &str = "attachment.read";
    pub const ATTACHMENT_STAT: &str = "attachment.stat";

    pub const SESSION_FILE_CHANGES: &str = "session.fileChanges";
    pub const SESSION_REWIND_PREVIEW: &str = "session.rewindPreview";
    pub const SESSION_REWIND: &str = "session.rewind";
    pub const SESSION_FORK: &str = "session.fork";
    pub const SESSION_RESYNC: &str = "session.resync";

    pub const USAGE_STATS: &str = "usage.stats";
    pub const USAGE_DETAIL: &str = "usage.detail";
    pub const USAGE_EXPORT: &str = "usage.export";

    // M7.0b: live turn telemetry, provider model discovery and per-project icon sidecar.
    pub const SESSION_TURN_METRICS: &str = "session.turnMetrics";
    pub const PROVIDER_LIST_MODELS: &str = "provider.listModels";
    pub const PROJECT_SET_ICON: &str = "project.setIcon";
    pub const PROJECT_GET_ICONS: &str = "project.getIcons";

    // M6.1 automation + off-peak management. Storage and scheduling stay in
    // `zcode_core::automation` / `zcode_core::offpeak`; these methods are typed, audited
    // wrappers so the client never opens `tasks-index.sqlite` itself.
    pub const AUTOMATION_LIST: &str = "automation.list";
    pub const AUTOMATION_CREATE: &str = "automation.create";
    pub const AUTOMATION_UPDATE: &str = "automation.update";
    pub const AUTOMATION_DELETE: &str = "automation.delete";
    pub const AUTOMATION_PAUSE: &str = "automation.pause";
    pub const AUTOMATION_RESUME: &str = "automation.resume";
    pub const AUTOMATION_RESTART: &str = "automation.restart";
    pub const AUTOMATION_RUN_NOW: &str = "automation.runNow";
    pub const AUTOMATION_RUNS: &str = "automation.runs";
    pub const AUTOMATION_DELETE_RUN: &str = "automation.deleteRun";

    pub const OFFPEAK_LIST: &str = "offpeak.list";
    pub const OFFPEAK_UPDATE: &str = "offpeak.update";
    pub const OFFPEAK_PAUSE: &str = "offpeak.pause";
    pub const OFFPEAK_RESUME: &str = "offpeak.resume";
    pub const OFFPEAK_DELETE: &str = "offpeak.delete";
    pub const OFFPEAK_SUPPORT: &str = "offpeak.support";

    /// Desktop notification focus (`notification.focus`). The single stdio client reports the
    /// session it shows and whether its window is active; hostd uses it to decide whether a turn
    /// completion / permission prompt deserves `evt.notification.task`.
    pub const NOTIFICATION_FOCUS: &str = "notification.focus";

    // M6.3 composer/context parities with the official desktop.
    pub const COMMANDS_QUERY: &str = "commands.query";
    pub const MENTIONS_QUERY: &str = "mentions.query";

    pub const SESSION_CONTEXT_COMPOSITION: &str = "session.contextComposition";
    pub const SESSION_COMPACT: &str = "session.compact";
    pub const SESSION_PLANS: &str = "session.plans";
    pub const SESSION_BACKGROUND_BASH_OUTPUT: &str = "session.backgroundBashOutput";
    pub const SESSION_CANCEL_BACKGROUND_TASK: &str = "session.cancelBackgroundTask";

    // L1 plugin management. Each wrapper forwards one CLI `plugins/*` method; the UI surface
    // (`plugin UI pages`) is deliberately not emulated (see docs/avalonia-hostd-architecture.md).
    pub const PLUGINS_LIST: &str = "plugins.list";
    pub const PLUGINS_OVERVIEW: &str = "plugins.overview";
    pub const PLUGINS_DESCRIBE: &str = "plugins.describe";
    pub const PLUGINS_INSTALL: &str = "plugins.install";
    pub const PLUGINS_UNINSTALL: &str = "plugins.uninstall";
    pub const PLUGINS_UPDATE: &str = "plugins.update";
    pub const PLUGINS_SET_ENABLED: &str = "plugins.setEnabled";
    pub const PLUGINS_CONFIGURE: &str = "plugins.configure";
    pub const PLUGINS_RESET_CONFIG: &str = "plugins.resetConfig";
    pub const PLUGINS_VALIDATE: &str = "plugins.validate";
    pub const PLUGINS_RESTORE_BUILTIN: &str = "plugins.restoreBuiltin";
    pub const PLUGINS_CANCEL_OPERATION: &str = "plugins.cancelOperation";
    pub const PLUGINS_REFERENCE_CATALOG: &str = "plugins.referenceCatalog";
    pub const PLUGINS_MARKETPLACE_ADD: &str = "plugins.marketplace.add";
    pub const PLUGINS_MARKETPLACE_REMOVE: &str = "plugins.marketplace.remove";
    pub const PLUGINS_MARKETPLACE_UPDATE: &str = "plugins.marketplace.update";
    pub const PLUGINS_WORKSPACE_TRUST: &str = "plugins.workspaceTrust";

    // M6.3 workspace trust review (hooks bundle + MCP declarations).
    pub const WORKSPACE_HOOKS_TRUST_GRANT: &str = "workspace.hooksTrustGrant";
    pub const WORKSPACE_MCP_TRUST: &str = "workspace.mcpTrust";

    // M6.2 remote SSH workspaces.
    pub const REMOTE_LIST_HOSTS: &str = "remote.listHosts";
    pub const REMOTE_SAVE_HOST: &str = "remote.saveHost";
    pub const REMOTE_REMOVE_HOST: &str = "remote.removeHost";
    pub const REMOTE_CONNECT: &str = "remote.connect";
    pub const REMOTE_DISCONNECT: &str = "remote.disconnect";
    pub const REMOTE_STATUS: &str = "remote.status";
    pub const REMOTE_READ_DIRECTORY: &str = "remote.readDirectory";
    pub const REMOTE_ADD_PROJECT: &str = "remote.addProject";
    pub const REMOTE_REMOVE_PROJECT: &str = "remote.removeProject";
    pub const REMOTE_SET_AUTO_RECONNECT: &str = "remote.setAutoReconnect";

    // M6.4: dynamic workflows (saved workflow CRUD + per-run inspection) and DWF policy.
    pub const WORKFLOWS_LIST: &str = "workflows.list";
    pub const WORKFLOWS_GET: &str = "workflows.get";
    pub const WORKFLOWS_SAVE: &str = "workflows.save";
    pub const WORKFLOWS_DELETE: &str = "workflows.delete";
    pub const WORKFLOWS_MOVE: &str = "workflows.move";
    pub const WORKFLOWS_UPDATE_META: &str = "workflows.updateMeta";
    pub const WORKFLOWS_RUNS: &str = "workflows.runs";
    pub const WORKFLOWS_FOR_RUN: &str = "workflows.forRun";

    pub const SESSION_WORKFLOW_RUNS: &str = "session.workflowRuns";
    pub const SESSION_WORKFLOW_RUN_EVENTS: &str = "session.workflowRunEvents";
    pub const SESSION_WORKFLOW_RUN_ARTIFACTS: &str = "session.workflowRunArtifacts";
    pub const SESSION_WORKFLOW_RUN_ARTIFACT_READ: &str = "session.workflowRunArtifactRead";
    pub const SESSION_WORKFLOW_RUN_NODE_RESULT: &str = "session.workflowRunNodeResult";

    pub const WORKSPACE_UPDATE_DYNAMIC_WORKFLOW_POLICY: &str =
        "workspace.updateDynamicWorkflowPolicy";
    pub const WORKSPACE_UPDATE_PREFERENCES: &str = "workspace.updatePreferences";

    // M6.4: local memory files, session goal + input prediction.
    pub const MEMORY_LIST: &str = "memory.list";
    pub const MEMORY_READ: &str = "memory.read";
    pub const MEMORY_SAVE: &str = "memory.save";
    pub const MEMORY_DELETE: &str = "memory.delete";
    pub const MEMORY_CLEAR: &str = "memory.clear";

    pub const SESSION_GOAL: &str = "session.goal";
    pub const SESSION_INPUT_PREDICTION: &str = "session.inputPrediction";

    // M6.4: cross-platform editor/file-manager launching and diagnostics.
    pub const SYSTEM_EDITORS: &str = "system.editors";
    pub const SYSTEM_OPEN_IN_EDITOR: &str = "system.openInEditor";
    pub const SYSTEM_OPEN_IN_FILE_MANAGER: &str = "system.openInFileManager";

    pub const DIAGNOSTICS_CRASHES: &str = "diagnostics.crashes";
    pub const DIAGNOSTICS_EXPORT_LOGS: &str = "diagnostics.exportLogs";

    /// Keys are the pre-M1 draft names from the architecture document or names the first M3
    /// client shipped. They stay callable so an older build does not break; new code must use the
    /// constants above. `session.messages`/`session.stop`/`session.rename` were consolidated into
    /// `session.rowsRange`/`session.interrupt`/`session.set` (docs/avalonia-hostd-architecture.md §11).
    pub const ALIASES: &[(&str, &str)] = &[
        ("rpc.hello", HOST_HELLO),
        ("rpc.ping", HOST_PING),
        ("rpc.shutdown", HOST_SHUTDOWN),
        ("rpc.metrics", HOST_METRICS),
        ("task.groups", TASK_GROUP_LIST),
        ("taskGroup.list", TASK_GROUP_LIST),
        ("taskGroup.save", TASK_GROUP_SAVE),
        ("taskGroup.move", TASK_MOVE),
        ("skills.deleteSkill", SKILLS_DELETE),
        ("subagents.createAgent", SUBAGENTS_SAVE),
        ("subagents.updateAgent", SUBAGENTS_SAVE),
        ("subagents.deleteAgent", SUBAGENTS_DELETE),
        ("session.messages", SESSION_ROWS_RANGE),
        ("session.stop", SESSION_INTERRUPT),
        ("session.rename", SESSION_SET),
        ("pty.create", PTY_OPEN),
        ("pty.dispose", PTY_CLOSE),
    ];

    pub const ALL: &[&str] = &[
        HOST_HELLO,
        HOST_PING,
        HOST_SHUTDOWN,
        HOST_METRICS,
        PROJECT_LIST,
        PROJECT_TREE,
        PROJECT_CREATE,
        PROJECT_UPDATE,
        PROJECT_DELETE,
        PROJECT_REORDER,
        PROJECT_MEASURE,
        PROJECT_LIST_DELETED,
        PROJECT_RESTORE,
        PROJECT_PURGE_DATA,
        PROJECT_SET_ICON,
        PROJECT_GET_ICONS,
        TASK_LIST,
        TASK_GET,
        TASK_META,
        TASK_GROUP_LIST,
        TASK_GROUP_SAVE,
        TASK_GROUP_MOVE,
        TASK_GROUP_UNGROUP,
        TASK_GROUP_REORDER,
        TASK_GROUP_DELETE,
        TASK_GROUP_ADMIT,
        TASK_MOVE,
        TASK_ARCHIVE,
        TASK_DELETE,
        SESSION_CREATE,
        SESSION_LIST,
        SESSION_SUBSCRIBE,
        SESSION_UNSUBSCRIBE,
        SESSION_ROWS_RANGE,
        SESSION_SEND,
        SESSION_INTERRUPT,
        SESSION_CLOSE,
        SESSION_SET,
        INTERACTION_RESOLVE,
        INTERACTION_CANCEL,
        AUTH_STATUS,
        AUTH_START,
        AUTH_POLL,
        AUTH_CANCEL,
        AUTH_LOGOUT,
        AUTH_CALLBACK,
        MODEL_LIST,
        MODEL_VIEW,
        MODEL_SELECT,
        GIT_STATUS,
        GIT_CHANGES,
        GIT_DIFF,
        GIT_STAGE,
        GIT_UNSTAGE,
        GIT_DISCARD,
        GIT_COMMIT,
        GIT_BRANCHES,
        GIT_COMMIT_MESSAGE,
        WORKTREE_LIST,
        WORKTREE_CREATE,
        WORKTREE_REMOVE,
        PTY_OPEN,
        PTY_WRITE,
        PTY_RESIZE,
        PTY_CLOSE,
        FS_LIST,
        FS_READ,
        FS_WRITE,
        FS_SEARCH,
        FS_WATCH,
        FS_UNWATCH,
        SETTING_GET,
        SETTING_UPDATE,
        SETTING_GET_USER_INSTRUCTIONS,
        SETTING_SAVE_USER_INSTRUCTIONS,
        PROVIDER_LIST,
        PROVIDER_SAVE,
        PROVIDER_DELETE,
        PROVIDER_SET_ENABLED,
        PROVIDER_TEST_CONNECTIVITY,
        PROVIDER_LIST_MODELS,
        MCP_LIST,
        MCP_SAVE,
        MCP_DELETE,
        MCP_SET_ENABLED,
        SKILLS_LIST,
        SKILLS_READ,
        SKILLS_SAVE,
        SKILLS_DELETE,
        SKILLS_SET_ENABLED,
        SUBAGENTS_LIST,
        SUBAGENTS_SAVE,
        SUBAGENTS_DELETE,
        SUBAGENTS_SET_ENABLED,
        SUBAGENTS_SET_BUILT_IN_MODEL_OVERRIDE,
        ATTACHMENT_UPLOAD,
        ATTACHMENT_READ,
        ATTACHMENT_STAT,
        SESSION_FILE_CHANGES,
        SESSION_REWIND_PREVIEW,
        SESSION_REWIND,
        SESSION_FORK,
        SESSION_RESYNC,
        USAGE_STATS,
        USAGE_DETAIL,
        USAGE_EXPORT,
        SESSION_TURN_METRICS,
        AUTOMATION_LIST,
        AUTOMATION_CREATE,
        AUTOMATION_UPDATE,
        AUTOMATION_DELETE,
        AUTOMATION_PAUSE,
        AUTOMATION_RESUME,
        AUTOMATION_RESTART,
        AUTOMATION_RUN_NOW,
        AUTOMATION_RUNS,
        AUTOMATION_DELETE_RUN,
        OFFPEAK_LIST,
        OFFPEAK_UPDATE,
        OFFPEAK_PAUSE,
        OFFPEAK_RESUME,
        OFFPEAK_DELETE,
        OFFPEAK_SUPPORT,
        NOTIFICATION_FOCUS,
        COMMANDS_QUERY,
        MENTIONS_QUERY,
        SESSION_CONTEXT_COMPOSITION,
        SESSION_COMPACT,
        SESSION_PLANS,
        SESSION_BACKGROUND_BASH_OUTPUT,
        SESSION_CANCEL_BACKGROUND_TASK,
        PLUGINS_LIST,
        PLUGINS_OVERVIEW,
        PLUGINS_DESCRIBE,
        PLUGINS_INSTALL,
        PLUGINS_UNINSTALL,
        PLUGINS_UPDATE,
        PLUGINS_SET_ENABLED,
        PLUGINS_CONFIGURE,
        PLUGINS_RESET_CONFIG,
        PLUGINS_VALIDATE,
        PLUGINS_RESTORE_BUILTIN,
        PLUGINS_CANCEL_OPERATION,
        PLUGINS_REFERENCE_CATALOG,
        PLUGINS_MARKETPLACE_ADD,
        PLUGINS_MARKETPLACE_REMOVE,
        PLUGINS_MARKETPLACE_UPDATE,
        PLUGINS_WORKSPACE_TRUST,
        WORKSPACE_HOOKS_TRUST_GRANT,
        WORKSPACE_MCP_TRUST,
        REMOTE_LIST_HOSTS,
        REMOTE_SAVE_HOST,
        REMOTE_REMOVE_HOST,
        REMOTE_CONNECT,
        REMOTE_DISCONNECT,
        REMOTE_STATUS,
        REMOTE_READ_DIRECTORY,
        REMOTE_ADD_PROJECT,
        REMOTE_REMOVE_PROJECT,
        REMOTE_SET_AUTO_RECONNECT,
        WORKFLOWS_LIST,
        WORKFLOWS_GET,
        WORKFLOWS_SAVE,
        WORKFLOWS_DELETE,
        WORKFLOWS_MOVE,
        WORKFLOWS_UPDATE_META,
        WORKFLOWS_RUNS,
        WORKFLOWS_FOR_RUN,
        SESSION_WORKFLOW_RUNS,
        SESSION_WORKFLOW_RUN_EVENTS,
        SESSION_WORKFLOW_RUN_ARTIFACTS,
        SESSION_WORKFLOW_RUN_ARTIFACT_READ,
        SESSION_WORKFLOW_RUN_NODE_RESULT,
        WORKSPACE_UPDATE_DYNAMIC_WORKFLOW_POLICY,
        WORKSPACE_UPDATE_PREFERENCES,
        MEMORY_LIST,
        MEMORY_READ,
        MEMORY_SAVE,
        MEMORY_DELETE,
        MEMORY_CLEAR,
        SESSION_GOAL,
        SESSION_INPUT_PREDICTION,
        SYSTEM_EDITORS,
        SYSTEM_OPEN_IN_EDITOR,
        SYSTEM_OPEN_IN_FILE_MANAGER,
        DIAGNOSTICS_CRASHES,
        DIAGNOSTICS_EXPORT_LOGS,
    ];

    /// Resolve a draft alias to its canonical name.
    pub fn canonical(method: &str) -> &str {
        ALIASES
            .iter()
            .find(|(alias, _)| *alias == method)
            .map(|(_, canonical)| *canonical)
            .unwrap_or(method)
    }
}

/// Canonical event names.
pub mod events {
    pub const AGENT_STATUS: &str = "evt.agent.status";
    pub const SESSION_FRAME: &str = "evt.session.frame";
    pub const SESSION_INDEX: &str = "evt.session.index";
    pub const SESSION_TITLE: &str = "evt.session.title";
    pub const INTERACTION_REQUESTED: &str = "evt.interaction.requested";
    pub const INTERACTION_RESOLVED: &str = "evt.interaction.resolved";
    pub const PTY_DATA: &str = "evt.pty.data";
    pub const PTY_EXIT: &str = "evt.pty.exit";
    pub const FS_CHANGED: &str = "evt.fs.changed";
    pub const TASK_INDEX: &str = "evt.task.index";
    pub const HOST_SHUTDOWN: &str = "evt.host.shutdown";

    // M6.1 management + desktop notification events.
    pub const AUTOMATION_UPDATED: &str = "evt.automation.updated";
    pub const OFFPEAK_UPDATED: &str = "evt.offpeak.updated";
    pub const NOTIFICATION_TASK: &str = "evt.notification.task";

    /// `v4/conversation/contextCompositionChanged`: the agent measured a new context composition
    /// for this session (payload: `{sessionId, revision}`). Clients re-read
    /// `session.contextComposition`; the event carries no token counts on purpose.
    pub const SESSION_CONTEXT_COMPOSITION: &str = "evt.session.contextComposition";

    /// Live turn telemetry (M7.0b): `tok/s`, TTFT, thinking/tool time and an estimated cost.
    /// Emitted at most every ~500 ms while a turn runs and once more with the final snapshot.
    pub const SESSION_TURN_METRICS: &str = "evt.session.turnMetrics";

    // M6.2 remote SSH workspaces.
    pub const REMOTE_STATUS: &str = "evt.remote.status";
    pub const REMOTE_CLOSED: &str = "evt.remote.closed";

    pub const ALL: &[&str] = &[
        AGENT_STATUS,
        SESSION_FRAME,
        SESSION_INDEX,
        SESSION_TITLE,
        INTERACTION_REQUESTED,
        INTERACTION_RESOLVED,
        PTY_DATA,
        PTY_EXIT,
        FS_CHANGED,
        TASK_INDEX,
        HOST_SHUTDOWN,
        AUTOMATION_UPDATED,
        OFFPEAK_UPDATED,
        NOTIFICATION_TASK,
        SESSION_CONTEXT_COMPOSITION,
        SESSION_TURN_METRICS,
        REMOTE_STATUS,
        REMOTE_CLOSED,
    ];
}

/// Event payload shared by every `evt.*` frame.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct EventEnvelope {
    pub v: u32,
    pub epoch: String,
    pub seq: u64,
    #[serde(flatten)]
    pub payload: Map<String, Value>,
}

impl EventEnvelope {
    pub fn to_value(&self) -> Value {
        serde_json::to_value(self).unwrap_or(Value::Null)
    }
}

/// Limits advertised in `host.hello`.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Limits {
    pub max_frame_bytes: u64,
    pub pty_chunk_bytes: u64,
    pub event_buffer: u64,
}

impl Default for Limits {
    fn default() -> Self {
        Self {
            max_frame_bytes: MAX_FRAME_BYTES as u64,
            pty_chunk_bytes: 16 * 1024,
            event_buffer: 4096,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct AgentStatus {
    pub state: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pid: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub rss_mb: Option<u64>,
    pub workspaces: usize,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub last_error: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct HelloResult {
    pub protocol: String,
    pub hostd: String,
    pub pid: u32,
    pub agent: AgentStatus,
    pub limits: Limits,
    pub capabilities: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ProcessMetrics {
    pub pid: u32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub rss_mb: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub private_mb: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub threads: Option<u64>,
    pub uptime_ms: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct MetricsResult {
    pub hostd: ProcessMetrics,
    pub agent: AgentStatus,
}

/// Permission / AskUserQuestion / plan-approval request surfaced to the UI.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct InteractionRequested {
    /// v4 `interactionId` (the id used by `interaction.resolve`).
    pub interaction_id: String,
    /// JSON-RPC request id from the agent; kept for diagnostics.
    pub request_id: String,
    pub kind: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub session_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tool_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub risk_level: Option<String>,
    /// AskUserQuestion questions (`[{questionId, question, options[], multiSelect}]`), verbatim.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub questions: Option<Value>,
    pub payload: Value,
}

/// `session.rowsRange` request. `before_row_id = None` means "the tail page".
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct SessionRowsRangeParams {
    pub session_id: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub before_row_id: Option<i64>,
    pub limit: u32,
}

/// Half-open absolute row window served by `session.rowsRange`.
#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct RowsRange {
    pub start: i64,
    pub count: i64,
}

/// One renderable transcript row. `created_at` is epoch milliseconds, matching the v4 wire.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct TranscriptItem {
    pub part_id: String,
    pub role: String,
    pub kind: String,
    pub text: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub created_at: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tool_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub status: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct SessionRowsRangeResult {
    pub session_id: String,
    pub items: Vec<TranscriptItem>,
    pub rows_range: RowsRange,
    pub total_rows: i64,
    pub has_more_before: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub at_seq: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub at_log_epoch: Option<String>,
}

/// `session.send` result. `user_part_id` is the transcript id of the user row once the agent has
/// admitted it; `None` right after admission means the client keeps its optimistic row keyed by
/// `turn_id` until the next `session.rowsRange` (which is idempotent by `part_id`).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct SessionSendResult {
    pub session_id: String,
    pub turn_id: Option<String>,
    pub accepted: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub user_part_id: Option<String>,
}

/// `interaction.resolve` request: one canonical envelope for permission, plan and AskUser.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct InteractionResolveParams {
    pub interaction_id: String,
    pub answer: InteractionAnswer,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct InteractionAnswer {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub option_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub free_text: Option<String>,
    /// `accept` | `decline` | `cancel` (plan approval / elicitation).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub action: Option<String>,
    /// Multi-question AskUser answers keyed by `questionId`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub content: Option<Map<String, Value>>,
}

/// `evt.task.index` payload: tasks-index writes are revisioned and addressed by id.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct TaskIndexChanged {
    pub revision: u64,
    pub changed_task_ids: Vec<String>,
}

/// `evt.session.title` payload.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct SessionTitleChanged {
    pub session_id: String,
    pub title: String,
}

/// `evt.session.index` payload. `upserted` is normalized from the agent's sessions-index frame
/// (`upserted`/`updated`/`sessions`), so the client never has to parse the index wire format.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct SessionIndexChanged {
    pub revision: u64,
    pub upserted: Vec<SessionIndexEntry>,
    pub removed: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct SessionIndexEntry {
    pub session_id: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub project_id: Option<String>,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub title: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub updated_at: Option<i64>,
    #[serde(default)]
    pub pinned: bool,
    #[serde(default)]
    pub archived: bool,
}

/// Normalized `git.status` summary. Mirrors `zcode_core::git::summary` for the fields the UI needs.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct GitStatus {
    pub workspace_path: String,
    pub repo_root: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub branch_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tracking_branch_name: Option<String>,
    pub head_ref_type: String,
    pub ahead: i64,
    pub behind: i64,
    pub is_dirty: bool,
    pub is_git_available: bool,
    pub is_repository: bool,
}

/// One changed file (`staged` | `unstaged` | `untracked` | `conflicted`).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct GitChange {
    pub path: String,
    pub repo_relative_path: String,
    pub section: String,
    pub kind: String,
    pub x: String,
    pub y: String,
    pub added: i64,
    pub removed: i64,
    pub is_staged: bool,
    pub is_untracked: bool,
    pub is_conflicted: bool,
}

/// `git.status` / `git.changes` result: one round-trip for the whole Git panel.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct GitStatusResult {
    pub status: GitStatus,
    pub changes: Vec<GitChange>,
    pub revision: u64,
}

/// `git.diff` result. `availability` is `patch` | `binary` | `truncated` | `empty` | `unavailable`.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct GitDiffResult {
    pub path: String,
    pub availability: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub patch: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub summary: Option<String>,
    pub truncated: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct GitCommitResult {
    pub commit_hash: String,
    pub status: GitStatus,
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct GitBranch {
    pub name: String,
    pub is_current: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub upstream_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub commit_hash: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub commit_timestamp_ms: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct GitBranchesResult {
    pub head_ref_type: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub current_branch_name: Option<String>,
    pub branches: Vec<GitBranch>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct GitCommitMessageResult {
    pub message: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub provider_id: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub model: String,
}

/// One managed worktree (`<home>/.zcode/worktrees/<bucket>/<name>`).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct WorktreeEntry {
    pub path: String,
    pub bucket: String,
    pub source_root: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub head: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub branch_name: Option<String>,
    pub state: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub dirty: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub only_ignored: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct WorktreeListResult {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub source_root: Option<String>,
    pub worktrees: Vec<WorktreeEntry>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct WorktreeError {
    pub code: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub detail: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct WorktreeCreateResult {
    pub ok: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub worktree: Option<WorktreeEntry>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cwd: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<WorktreeError>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct WorktreeRemoveResult {
    pub ok: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<WorktreeError>,
}

/// `pty.open` result. `pty_id` is the host-scoped terminal id used by every other `pty.*` call.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct PtyOpenResult {
    pub pty_id: String,
    pub shell: String,
    pub cols: u16,
    pub rows: u16,
    pub cwd: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct PtyWriteParams {
    pub pty_id: String,
    pub data: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct PtyResizeParams {
    pub pty_id: String,
    pub cols: u16,
    pub rows: u16,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct PtyCloseParams {
    pub pty_id: String,
}

/// One workspace tree entry (`fs.list`).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct FsEntry {
    pub name: String,
    pub path: String,
    pub relative_path: String,
    /// `file` | `directory`.
    pub kind: String,
    pub size: u64,
    pub mtime_ms: i64,
    pub is_symlink: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct FsListResult {
    pub path: String,
    pub relative_path: String,
    pub entries: Vec<FsEntry>,
    pub truncated: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct FsReadResult {
    pub path: String,
    pub relative_path: String,
    pub content: String,
    pub offset: u64,
    pub bytes_read: u64,
    pub total_bytes: u64,
    pub truncated: bool,
    pub is_binary: bool,
    pub mtime_ms: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct FsWriteResult {
    pub path: String,
    pub relative_path: String,
    pub bytes_written: u64,
    pub mtime_ms: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct FsSearchItem {
    pub path: String,
    pub relative_path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub line: Option<u64>,
    pub preview: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct FsSearchResult {
    pub items: Vec<FsSearchItem>,
    pub truncated: bool,
    pub query: String,
    /// `file` | `content`.
    pub mode: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct FsWatchResult {
    pub watch_id: String,
    pub path: String,
    pub recursive: bool,
}

/// `setting.get` / `setting.update`: the full settings object is forwarded verbatim (it is an
/// open-ended map owned by the official agent) plus the host's provider revision.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct SettingResult {
    pub settings: Value,
    pub revision: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct UserInstructionsResult {
    pub content: String,
    pub path: String,
    pub exists: bool,
}

/// One model owned by a provider (`provider.list` / `provider.save`).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct ProviderModel {
    pub model_id: String,
    pub display_name: String,
    pub enabled: bool,
    pub context_window: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct ProviderSummary {
    pub provider_id: String,
    pub provider_name: String,
    pub enabled: bool,
    pub base_url: String,
    pub api_type: String,
    /// The config stores a `credsec` envelope, never the plaintext key.
    pub has_api_key: bool,
    pub models: Vec<ProviderModel>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct ProviderListResult {
    pub providers: Vec<ProviderSummary>,
    pub revision: u64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub default_provider_id: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct ProviderSaveResult {
    pub provider: ProviderSummary,
    pub revision: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct ProviderSetEnabledResult {
    pub provider: ProviderSummary,
    pub revision: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct ProviderDeleteResult {
    pub deleted: String,
    pub revision: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct ProviderTestResult {
    pub success: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
}

/// One MCP server as `mcp.list` emits it. `scope` is `user` | `project`; `source` is the
/// on-disk convention (`zcode` or `agents`). `config` is the raw server object so the UI can
/// round-trip fields it does not understand.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct McpServerEntry {
    pub name: String,
    pub enabled: bool,
    pub scope: String,
    pub source: String,
    pub config: Value,
    pub file_path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub project_path: Option<String>,
    /// Projects/plugins may declare read-only servers; the UI hides destructive actions then.
    pub read_only: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct McpListResult {
    pub servers: Vec<McpServerEntry>,
}

/// `mcp.save` / `mcp.delete` / `mcp.setEnabled` return the re-read list so the panel never
/// has to guess what landed on disk.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct McpMutationResult {
    pub servers: Vec<McpServerEntry>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub changed: Option<String>,
}

/// One discovered skill. `scope` is `user` | `workspace` | `plugin`; plugin skills are
/// read-only by construction.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct SkillEntry {
    pub id: String,
    pub name: String,
    pub description: String,
    pub path: String,
    pub scope: String,
    pub enabled: bool,
    pub read_only: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub source_path: Option<String>,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub body: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct SkillsListResult {
    pub skills: Vec<SkillEntry>,
    pub capability: Value,
    pub diagnostics: Vec<Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct SkillReadResult {
    pub id: String,
    pub name: String,
    pub description: String,
    pub path: String,
    pub scope: String,
    pub read_only: bool,
    pub content: String,
}

/// Subagent list is an open projection of the official agent frontmatter, so it stays a `Value`
/// map per agent (unknown fields survive the round trip); the C# DTO is typed.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct SubagentsListResult {
    pub agents: Vec<Value>,
    #[serde(default)]
    pub plugin_agents: Vec<Value>,
    pub capability: Value,
    #[serde(default)]
    pub diagnostics: Vec<Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct ProjectRestoreResult {
    pub project: Value,
    pub revision: u64,
}

/// `project.purgeData` result. `skipped` is true when a live session blocked the purge; the
/// project actually removed from disk (the user's folder) is never touched.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Default)]
#[serde(rename_all = "camelCase")]
pub struct ProjectPurgeResult {
    pub freed_bytes: u64,
    pub deleted_sessions: u64,
    pub running_sessions: u64,
    pub referenced_sessions: u64,
    pub failed: u64,
    #[serde(default)]
    pub skipped: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_request_and_notification() {
        let request =
            parse_frame(r#"{"jsonrpc":"2.0","id":"abc","method":"host.ping","params":{"x":1}}"#)
                .expect("request");
        match request {
            Incoming::Request(request) => {
                assert_eq!(request.id, Id::String("abc".into()));
                assert_eq!(request.method, "host.ping");
                assert_eq!(request.params["x"], json!(1));
            }
            _ => panic!("expected request"),
        }

        let note = parse_frame(r#"{"jsonrpc":"2.0","method":"evt.ping","params":{}}"#)
            .expect("notification");
        assert!(matches!(note, Incoming::Notification(_)));
    }

    #[test]
    fn rejects_malformed_frames() {
        assert_eq!(
            parse_frame("not json").unwrap_err().code,
            error_codes::PARSE_ERROR
        );
        assert_eq!(
            parse_frame(r#"{"id":1,"method":"x","params":{}}"#)
                .unwrap_err()
                .code,
            error_codes::INVALID_REQUEST
        );
        assert_eq!(
            parse_frame(r#"{"jsonrpc":"2.0","id":1,"params":{}}"#)
                .unwrap_err()
                .code,
            error_codes::INVALID_REQUEST
        );
        assert_eq!(
            parse_frame(r#"{"jsonrpc":"2.0","id":1,"method":"x","params":[]}"#)
                .unwrap_err()
                .code,
            error_codes::INVALID_PARAMS
        );
        assert_eq!(
            parse_frame(r#"{"jsonrpc":"2.0","id":true,"method":"x","params":{}}"#)
                .unwrap_err()
                .code,
            error_codes::INVALID_REQUEST
        );
    }

    #[test]
    fn response_round_trip_preserves_id_and_error() {
        let error = RpcError::domain(
            error_codes::AGENT_UNAVAILABLE,
            "agent starting",
            "agent.starting",
            true,
            Some(800),
        );
        let response = Response::failure(Id::String("req-1".into()), error.clone());
        let encoded = encode_frame(&response).expect("encode");
        let decoded: Response = serde_json::from_slice(&encoded[..encoded.len() - 1]).unwrap();
        assert_eq!(decoded.id, Id::String("req-1".into()));
        assert_eq!(decoded.error.unwrap(), error);
        assert!(decoded.result.is_none());
    }

    #[test]
    fn method_and_event_tables_are_unique() {
        let mut methods = methods::ALL.to_vec();
        methods.sort_unstable();
        methods.dedup();
        assert_eq!(methods.len(), methods::ALL.len(), "duplicate method name");

        let mut events = events::ALL.to_vec();
        events.sort_unstable();
        events.dedup();
        assert_eq!(events.len(), events::ALL.len(), "duplicate event name");

        for (alias, canonical) in methods::ALIASES {
            assert!(
                methods::ALL.contains(canonical),
                "unknown canonical {canonical}"
            );
            assert!(!methods::ALL.contains(alias), "alias must not be canonical");
            assert_eq!(methods::canonical(alias), *canonical);
        }
        assert_eq!(methods::canonical("host.ping"), "host.ping");
    }

    #[test]
    fn event_envelope_serializes_flat_payload() {
        let mut payload = Map::new();
        payload.insert("topic".into(), json!("conversation/sess_1"));
        payload.insert("payload".into(), json!({"kind": "snapshot"}));
        let envelope = EventEnvelope {
            v: 1,
            epoch: "h-1".into(),
            seq: 7,
            payload,
        };
        let value = envelope.to_value();
        assert_eq!(value["v"], 1);
        assert_eq!(value["seq"], 7);
        assert_eq!(value["topic"], "conversation/sess_1");
        assert_eq!(value["payload"]["kind"], "snapshot");
    }

    #[test]
    fn hello_and_metrics_shapes_are_stable() {
        let hello = HelloResult {
            protocol: PROTOCOL_VERSION.into(),
            hostd: "0.1.0".into(),
            pid: 42,
            agent: AgentStatus {
                state: "cold".into(),
                ..AgentStatus::default()
            },
            limits: Limits::default(),
            capabilities: vec!["session.frames.v3".into()],
        };
        let value = serde_json::to_value(hello).unwrap();
        assert_eq!(value["protocol"], PROTOCOL_VERSION);
        assert_eq!(value["limits"]["maxFrameBytes"], MAX_FRAME_BYTES as u64);
        assert_eq!(value["agent"]["state"], "cold");
        assert!(
            value["agent"].get("pid").is_none(),
            "None fields stay omitted"
        );
    }

    #[test]
    fn git_worktree_and_pty_shapes_are_camel_case() {
        let status = GitStatusResult {
            status: GitStatus {
                workspace_path: "/ws".into(),
                repo_root: "/ws".into(),
                branch_name: Some("main".into()),
                is_repository: true,
                is_git_available: true,
                ..GitStatus::default()
            },
            changes: vec![GitChange {
                path: "/ws/a.rs".into(),
                repo_relative_path: "a.rs".into(),
                section: "unstaged".into(),
                kind: "modified".into(),
                is_staged: false,
                ..GitChange::default()
            }],
            revision: 3,
        };
        let value = serde_json::to_value(&status).unwrap();
        assert_eq!(value["status"]["workspacePath"], "/ws");
        assert_eq!(value["status"]["branchName"], "main");
        assert_eq!(value["changes"][0]["repoRelativePath"], "a.rs");
        assert_eq!(value["revision"], 3);

        let created = WorktreeCreateResult {
            ok: true,
            worktree: Some(WorktreeEntry {
                path: "/w/t".into(),
                bucket: "b".into(),
                source_root: "/ws".into(),
                state: "ok".into(),
                ..WorktreeEntry::default()
            }),
            cwd: Some("/w/t".into()),
            error: None,
        };
        let value = serde_json::to_value(&created).unwrap();
        assert_eq!(value["worktree"]["sourceRoot"], "/ws");
        assert!(value.get("error").is_none());

        let pty = PtyOpenResult {
            pty_id: "0".into(),
            shell: "sh".into(),
            cols: 120,
            rows: 32,
            cwd: "/ws".into(),
        };
        let value = serde_json::to_value(pty).unwrap();
        assert_eq!(value["ptyId"], "0");
        assert_eq!(value["cols"], 120);

        let index = SessionIndexChanged {
            revision: 2,
            upserted: vec![SessionIndexEntry {
                session_id: "sess_1".into(),
                title: "新会话".into(),
                ..SessionIndexEntry::default()
            }],
            removed: vec!["sess_0".into()],
        };
        let value = serde_json::to_value(index).unwrap();
        assert_eq!(value["upserted"][0]["sessionId"], "sess_1");
        assert_eq!(value["removed"][0], "sess_0");
    }

    #[test]
    fn pty_dispose_alias_maps_to_close() {
        assert_eq!(methods::canonical("pty.create"), methods::PTY_OPEN);
        assert_eq!(methods::canonical("pty.dispose"), methods::PTY_CLOSE);
    }
}
