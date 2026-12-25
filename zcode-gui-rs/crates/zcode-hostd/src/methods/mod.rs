//! Method routing for Domain RPC v1.

mod attachment;
mod auth;
mod automation;
mod composer;
mod diagnostics;
mod fs;
mod git;
mod goal;
mod mcp;
mod memory;
mod model;
mod notification;
mod offpeak;
mod plugins;
mod project;
mod provider;
mod pty;
mod remote;
mod session;
mod setting;
mod skills;
mod subagents;
mod system;
mod trust;
mod usage;
mod workflows;
mod workspace;
mod worktree;

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_core::event::EventSink;
use zcode_rpc::{error_codes, events, methods, MetricsResult, ProcessMetrics, RpcError};

use crate::host::Host;
use crate::metrics;

impl Host {
    /// Dispatch one canonical method. The second return value requests a clean process exit
    /// after the response has been written.
    pub async fn dispatch(
        self: &Arc<Self>,
        method: &str,
        params: Value,
    ) -> (Result<Value, RpcError>, bool) {
        let method = methods::canonical(method);
        let (result, shutdown) = match method {
            methods::HOST_HELLO => (self.hello().await, false),
            methods::HOST_PING => (Ok(self.ping()), false),
            methods::HOST_SHUTDOWN => (self.shutdown_rpc().await, true),
            methods::HOST_METRICS => (self.host_metrics().await, false),
            methods::PROJECT_LIST => (self.project_list(params).await, false),
            methods::PROJECT_TREE => (self.project_tree_rpc(params).await, false),
            methods::PROJECT_CREATE | methods::PROJECT_UPDATE => {
                (self.project_save(params).await, false)
            }
            methods::PROJECT_DELETE => (self.project_delete(params).await, false),
            methods::PROJECT_REORDER => (self.project_reorder(params).await, false),
            methods::PROJECT_MEASURE => (self.project_measure(params).await, false),
            methods::PROJECT_LIST_DELETED => (self.project_list_deleted(params).await, false),
            methods::PROJECT_RESTORE => (self.project_restore(params).await, false),
            methods::PROJECT_PURGE_DATA => (self.project_purge_data(params).await, false),
            methods::PROJECT_SET_ICON => (self.project_set_icon(params).await, false),
            methods::PROJECT_GET_ICONS => (self.project_get_icons(params).await, false),
            methods::TASK_LIST => (self.task_list(params).await, false),
            methods::TASK_GET => (self.task_get(params).await, false),
            methods::TASK_META => (self.task_meta_rpc(params).await, false),
            methods::TASK_GROUP_LIST => (self.task_group_list(params).await, false),
            methods::TASK_GROUP_SAVE => (self.task_group_save(params).await, false),
            methods::TASK_GROUP_MOVE => (self.task_group_mutation(params, "move").await, false),
            methods::TASK_GROUP_UNGROUP => (self.task_group_ungroup(params).await, false),
            methods::TASK_GROUP_REORDER => {
                (self.task_group_mutation(params, "reorder").await, false)
            }
            methods::TASK_GROUP_DELETE => (self.task_group_mutation(params, "delete").await, false),
            methods::TASK_GROUP_ADMIT => (self.task_group_mutation(params, "admit").await, false),
            methods::TASK_MOVE => (self.task_move(params).await, false),
            methods::TASK_ARCHIVE => (self.task_archive(params).await, false),
            methods::TASK_DELETE => (self.task_delete(params).await, false),
            methods::SESSION_CREATE => (self.session_create(params).await, false),
            methods::SESSION_LIST => (self.session_list_rpc(params).await, false),
            methods::SESSION_SUBSCRIBE => (self.session_subscribe(params).await, false),
            methods::SESSION_UNSUBSCRIBE => (self.session_unsubscribe(params).await, false),
            methods::SESSION_ROWS_RANGE => (self.session_rows_range(params).await, false),
            methods::SESSION_SEND => (self.session_send(params).await, false),
            methods::SESSION_INTERRUPT => (self.session_interrupt(params).await, false),
            methods::SESSION_CLOSE => (self.session_close(params).await, false),
            methods::SESSION_SET => (self.session_set(params).await, false),
            methods::SESSION_TURN_METRICS => (self.session_turn_metrics(params).await, false),
            methods::INTERACTION_RESOLVE => (self.interaction_resolve(params).await, false),
            methods::INTERACTION_CANCEL => (self.interaction_cancel(params).await, false),
            methods::AUTH_STATUS => (self.auth_status().await, false),
            methods::AUTH_START => (self.auth_start(params).await, false),
            methods::AUTH_POLL => (self.auth_poll(params).await, false),
            methods::AUTH_CANCEL => (self.auth_cancel().await, false),
            methods::AUTH_LOGOUT => (self.auth_logout(params).await, false),
            methods::AUTH_CALLBACK => (self.auth_callback(params).await, false),
            methods::MODEL_LIST => (self.model_list(params).await, false),
            methods::MODEL_VIEW => (self.model_view(params).await, false),
            methods::MODEL_SELECT => (self.model_select(params).await, false),
            methods::GIT_STATUS => (self.git_status(params).await, false),
            methods::GIT_CHANGES => (self.git_changes(params).await, false),
            methods::GIT_DIFF => (self.git_diff(params).await, false),
            methods::GIT_STAGE => (self.git_stage(params).await, false),
            methods::GIT_UNSTAGE => (self.git_unstage(params).await, false),
            methods::GIT_DISCARD => (self.git_discard(params).await, false),
            methods::GIT_COMMIT => (self.git_commit(params).await, false),
            methods::GIT_BRANCHES => (self.git_branches(params).await, false),
            methods::GIT_COMMIT_MESSAGE => (self.git_commit_message(params).await, false),
            methods::WORKTREE_LIST => (self.worktree_list(params).await, false),
            methods::WORKTREE_CREATE => (self.worktree_create(params).await, false),
            methods::WORKTREE_REMOVE => (self.worktree_remove(params).await, false),
            methods::PTY_OPEN => (self.pty_open(params).await, false),
            methods::PTY_WRITE => (self.pty_write(params).await, false),
            methods::PTY_RESIZE => (self.pty_resize(params).await, false),
            methods::PTY_CLOSE => (self.pty_close(params).await, false),
            methods::FS_LIST => (self.fs_list(params).await, false),
            methods::FS_READ => (self.fs_read(params).await, false),
            methods::FS_WRITE => (self.fs_write(params).await, false),
            methods::FS_SEARCH => (self.fs_search(params).await, false),
            methods::FS_WATCH => (self.fs_watch(params).await, false),
            methods::FS_UNWATCH => (self.fs_unwatch(params).await, false),
            methods::SETTING_GET => (self.setting_get(params).await, false),
            methods::SETTING_UPDATE => (self.setting_update(params).await, false),
            methods::SETTING_GET_USER_INSTRUCTIONS => {
                (self.setting_get_user_instructions(params).await, false)
            }
            methods::SETTING_SAVE_USER_INSTRUCTIONS => {
                (self.setting_save_user_instructions(params).await, false)
            }
            methods::PROVIDER_LIST => (self.provider_list(params).await, false),
            methods::PROVIDER_SAVE => (self.provider_save(params).await, false),
            methods::PROVIDER_DELETE => (self.provider_delete(params).await, false),
            methods::PROVIDER_SET_ENABLED => (self.provider_set_enabled(params).await, false),
            methods::PROVIDER_TEST_CONNECTIVITY => {
                (self.provider_test_connectivity(params).await, false)
            }
            methods::PROVIDER_LIST_MODELS => (self.provider_list_models(params).await, false),
            methods::MCP_LIST => (self.mcp_list(params).await, false),
            methods::MCP_SAVE => (self.mcp_save(params).await, false),
            methods::MCP_DELETE => (self.mcp_delete(params).await, false),
            methods::MCP_SET_ENABLED => (self.mcp_set_enabled(params).await, false),
            methods::SKILLS_LIST => (self.skills_list(params).await, false),
            methods::SKILLS_READ => (self.skills_read(params).await, false),
            methods::SKILLS_SAVE => (self.skills_save(params).await, false),
            methods::SKILLS_DELETE => (self.skills_delete(params).await, false),
            methods::SKILLS_SET_ENABLED => (self.skills_set_enabled(params).await, false),
            methods::SUBAGENTS_LIST => (self.subagents_list(params).await, false),
            methods::SUBAGENTS_SAVE => (self.subagents_save(params).await, false),
            methods::SUBAGENTS_DELETE => (self.subagents_delete(params).await, false),
            methods::SUBAGENTS_SET_ENABLED => (self.subagents_set_enabled(params).await, false),
            methods::SUBAGENTS_SET_BUILT_IN_MODEL_OVERRIDE => (
                self.subagents_set_built_in_model_override(params).await,
                false,
            ),
            methods::ATTACHMENT_UPLOAD => (self.attachment_upload(params).await, false),
            methods::ATTACHMENT_READ => (self.attachment_read(params).await, false),
            methods::ATTACHMENT_STAT => (self.attachment_stat(params).await, false),
            methods::SESSION_FILE_CHANGES => (self.session_file_changes(params).await, false),
            methods::SESSION_REWIND_PREVIEW => (self.session_rewind_preview(params).await, false),
            methods::SESSION_REWIND => (self.session_rewind(params).await, false),
            methods::SESSION_FORK => (self.session_fork(params).await, false),
            methods::SESSION_RESYNC => (self.session_resync(params).await, false),
            methods::USAGE_STATS => (self.usage_stats(params).await, false),
            methods::USAGE_DETAIL => (self.usage_detail(params).await, false),
            methods::USAGE_EXPORT => (self.usage_export(params).await, false),
            methods::AUTOMATION_LIST => (self.automation_list(params).await, false),
            methods::AUTOMATION_CREATE => (self.automation_create(params).await, false),
            methods::AUTOMATION_UPDATE => (self.automation_update(params).await, false),
            methods::AUTOMATION_DELETE => (self.automation_delete(params).await, false),
            methods::AUTOMATION_PAUSE => (self.automation_pause(params).await, false),
            methods::AUTOMATION_RESUME => (self.automation_resume(params).await, false),
            methods::AUTOMATION_RESTART => (self.automation_restart(params).await, false),
            methods::AUTOMATION_RUN_NOW => (self.automation_run_now(params).await, false),
            methods::AUTOMATION_RUNS => (self.automation_runs(params).await, false),
            methods::AUTOMATION_DELETE_RUN => (self.automation_delete_run(params).await, false),
            methods::OFFPEAK_LIST => (self.offpeak_list(params).await, false),
            methods::OFFPEAK_UPDATE => (self.offpeak_update(params).await, false),
            methods::OFFPEAK_PAUSE => (self.offpeak_pause(params).await, false),
            methods::OFFPEAK_RESUME => (self.offpeak_resume(params).await, false),
            methods::OFFPEAK_DELETE => (self.offpeak_delete(params).await, false),
            methods::OFFPEAK_SUPPORT => (self.offpeak_support(params).await, false),
            methods::NOTIFICATION_FOCUS => (self.notification_focus(params).await, false),
            methods::COMMANDS_QUERY => (self.commands_query(params).await, false),
            methods::MENTIONS_QUERY => (self.mentions_query(params).await, false),
            methods::SESSION_CONTEXT_COMPOSITION => {
                (self.session_context_composition(params).await, false)
            }
            methods::SESSION_COMPACT => (self.session_compact(params).await, false),
            methods::SESSION_PLANS => (self.session_plans(params).await, false),
            methods::SESSION_BACKGROUND_BASH_OUTPUT => {
                (self.session_background_bash_output(params).await, false)
            }
            methods::SESSION_CANCEL_BACKGROUND_TASK => {
                (self.session_cancel_background_task(params).await, false)
            }
            methods::PLUGINS_LIST => (self.plugins_list(params).await, false),
            methods::PLUGINS_OVERVIEW => (self.plugins_overview(params).await, false),
            methods::PLUGINS_DESCRIBE => (self.plugins_describe(params).await, false),
            methods::PLUGINS_INSTALL => (self.plugins_install(params).await, false),
            methods::PLUGINS_UNINSTALL => (self.plugins_uninstall(params).await, false),
            methods::PLUGINS_UPDATE => (self.plugins_update(params).await, false),
            methods::PLUGINS_SET_ENABLED => (self.plugins_set_enabled(params).await, false),
            methods::PLUGINS_CONFIGURE => (self.plugins_configure(params).await, false),
            methods::PLUGINS_RESET_CONFIG => (self.plugins_reset_config(params).await, false),
            methods::PLUGINS_VALIDATE => (self.plugins_validate(params).await, false),
            methods::PLUGINS_RESTORE_BUILTIN => (self.plugins_restore_builtin(params).await, false),
            methods::PLUGINS_CANCEL_OPERATION => {
                (self.plugins_cancel_operation(params).await, false)
            }
            methods::PLUGINS_REFERENCE_CATALOG => {
                (self.plugins_reference_catalog(params).await, false)
            }
            methods::PLUGINS_MARKETPLACE_ADD => (self.plugins_marketplace_add(params).await, false),
            methods::PLUGINS_MARKETPLACE_REMOVE => {
                (self.plugins_marketplace_remove(params).await, false)
            }
            methods::PLUGINS_MARKETPLACE_UPDATE => {
                (self.plugins_marketplace_update(params).await, false)
            }
            methods::PLUGINS_WORKSPACE_TRUST => (self.plugins_workspace_trust(params).await, false),
            methods::WORKSPACE_HOOKS_TRUST_GRANT => {
                (self.workspace_hooks_trust_grant(params).await, false)
            }
            methods::WORKSPACE_MCP_TRUST => (self.workspace_mcp_trust(params).await, false),
            methods::REMOTE_LIST_HOSTS => (self.remote_list_hosts(params).await, false),
            methods::REMOTE_SAVE_HOST => (self.remote_save_host(params).await, false),
            methods::REMOTE_REMOVE_HOST => (self.remote_remove_host(params).await, false),
            methods::REMOTE_CONNECT => (self.remote_connect(params).await, false),
            methods::REMOTE_DISCONNECT => (self.remote_disconnect(params).await, false),
            methods::REMOTE_STATUS => (self.remote_status(params).await, false),
            methods::REMOTE_READ_DIRECTORY => (self.remote_read_directory(params).await, false),
            methods::REMOTE_ADD_PROJECT => (self.remote_add_project(params).await, false),
            methods::REMOTE_REMOVE_PROJECT => (self.remote_remove_project(params).await, false),
            methods::REMOTE_SET_AUTO_RECONNECT => {
                (self.remote_set_auto_reconnect(params).await, false)
            }
            methods::WORKFLOWS_LIST => (self.workflows_list(params).await, false),
            methods::WORKFLOWS_GET => (self.workflows_get(params).await, false),
            methods::WORKFLOWS_SAVE => (self.workflows_save(params).await, false),
            methods::WORKFLOWS_DELETE => (self.workflows_delete(params).await, false),
            methods::WORKFLOWS_MOVE => (self.workflows_move(params).await, false),
            methods::WORKFLOWS_UPDATE_META => (self.workflows_update_meta(params).await, false),
            methods::WORKFLOWS_RUNS => (self.workflows_runs(params).await, false),
            methods::WORKFLOWS_FOR_RUN => (self.workflows_for_run(params).await, false),
            methods::SESSION_WORKFLOW_RUNS => (self.session_workflow_runs(params).await, false),
            methods::SESSION_WORKFLOW_RUN_EVENTS => {
                (self.session_workflow_run_events(params).await, false)
            }
            methods::SESSION_WORKFLOW_RUN_ARTIFACTS => {
                (self.session_workflow_run_artifacts(params).await, false)
            }
            methods::SESSION_WORKFLOW_RUN_ARTIFACT_READ => {
                (self.session_workflow_run_artifact_read(params).await, false)
            }
            methods::SESSION_WORKFLOW_RUN_NODE_RESULT => {
                (self.session_workflow_run_node_result(params).await, false)
            }
            methods::WORKSPACE_UPDATE_DYNAMIC_WORKFLOW_POLICY => (
                self.workspace_update_dynamic_workflow_policy(params).await,
                false,
            ),
            methods::WORKSPACE_UPDATE_PREFERENCES => {
                (self.workspace_update_preferences(params).await, false)
            }
            methods::MEMORY_LIST => (self.memory_list(params).await, false),
            methods::MEMORY_READ => (self.memory_read(params).await, false),
            methods::MEMORY_SAVE => (self.memory_save(params).await, false),
            methods::MEMORY_DELETE => (self.memory_delete(params).await, false),
            methods::MEMORY_CLEAR => (self.memory_clear(params).await, false),
            methods::SESSION_GOAL => (self.session_goal(params).await, false),
            methods::SESSION_INPUT_PREDICTION => {
                (self.session_input_prediction(params).await, false)
            }
            methods::SYSTEM_EDITORS => (self.system_editors(params).await, false),
            methods::SYSTEM_OPEN_IN_EDITOR => (self.system_open_in_editor(params).await, false),
            methods::SYSTEM_OPEN_IN_FILE_MANAGER => {
                (self.system_open_in_file_manager(params).await, false)
            }
            methods::DIAGNOSTICS_CRASHES => (self.diagnostics_crashes(params).await, false),
            methods::DIAGNOSTICS_EXPORT_LOGS => (self.diagnostics_export_logs(params).await, false),
            other => (Err(RpcError::method_not_found(other)), false),
        };
        (result, shutdown)
    }

    async fn hello(self: &Arc<Self>) -> Result<Value, RpcError> {
        let status = self.supervisor.status().await;
        let mut value = json!({
            "protocol": zcode_rpc::PROTOCOL_VERSION,
            "hostd": env!("CARGO_PKG_VERSION"),
            "pid": std::process::id(),
            "agent": status,
            "limits": zcode_rpc::Limits::default(),
            "capabilities": [
                "domain.rpc.v1",
                "session.frames.v3",
                "session.snapshot.resume",
                "agent.multi_workspace",
                "agent.idle_reap",
                "host.metrics",
                "pty.events",
                "pty.open",
                "git.status",
                "git.worktree",
                "fs.events",
                "fs.read",
                "fs.write",
                "fs.search",
                "fs.watch",
                "setting.get",
                "setting.update",
                "setting.userInstructions",
                "provider.manage",
                "mcp.manage",
                "skills.manage",
                "subagents.manage",
                "task.group.organize",
                "project.data",
                "automation.manage",
                "offpeak.local",
                "notification.task",
                "remote.ssh",
                "remote.tunnel",
                "commands.query",
                "mentions.query",
                "session.contextComposition",
                "session.compact",
                "session.plans",
                "session.backgroundBash",
                "plugins.manage",
                "plugins.marketplace",
                "workspace.hookTrust",
                "workspace.mcpTrust",
                "workflows.manage",
                "workflows.runs",
                "memory.manage",
                "session.goal",
                "session.inputPrediction",
                "workspace.preferences",
                "system.editors",
                "diagnostics.local",
                "agent.status.heartbeat",
                "session.turnMetrics",
                "usage.detail",
                "usage.export",
                "provider.listModels",
                "project.icons"
            ],
            "agentMode": self.supervisor.mode().as_str(),
            "epoch": self.epoch(),
        });
        if let Some(object) = value.as_object_mut() {
            object.insert(
                "idleTtlSecs".into(),
                json!(self.supervisor.idle_ttl().as_secs()),
            );
        }
        Ok(value)
    }

    fn ping(&self) -> Value {
        let now = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|duration| duration.as_millis() as u64)
            .unwrap_or(0);
        json!({"pong": true, "now": now, "epoch": self.epoch()})
    }

    async fn shutdown_rpc(self: &Arc<Self>) -> Result<Value, RpcError> {
        self.shutdown
            .store(true, std::sync::atomic::Ordering::SeqCst);
        self.bus.emit(
            events::HOST_SHUTDOWN,
            json!({"reason": "requested", "deadlineMs": 3000}),
        );
        Ok(json!({"ok": true}))
    }

    async fn host_metrics(self: &Arc<Self>) -> Result<Value, RpcError> {
        let stat = metrics::read_self();
        let hostd = ProcessMetrics {
            pid: std::process::id(),
            rss_mb: stat.rss_mb,
            private_mb: stat.private_mb,
            threads: stat.threads,
            uptime_ms: self.started.elapsed().as_millis() as u64,
        };
        let result = MetricsResult {
            hostd,
            agent: self.supervisor.status().await,
        };
        serde_json::to_value(result)
            .map_err(|error| RpcError::internal(format!("metrics encode: {error}")))
    }
}

pub(crate) fn string_param(params: &Value, key: &str) -> Option<String> {
    params
        .get(key)
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(String::from)
}

pub(crate) fn bool_param(params: &Value, key: &str) -> Option<bool> {
    params.get(key).and_then(Value::as_bool)
}

pub(crate) fn storage_error(error: String) -> RpcError {
    RpcError::domain(
        error_codes::STORAGE_ERROR,
        error,
        "storage.error",
        false,
        None,
    )
}

pub(crate) fn emit_task_index(host: &Host, changed: &str) {
    host.bus.emit(
        events::TASK_INDEX,
        json!({"revision": 0, "changedTaskIds": [changed]}),
    );
}

/// A change that may move tasks between the default system groups without naming one task
/// (automation edits, off-peak lifecycle). The sidebar reconciles its resident pages.
pub(crate) fn emit_task_index_all(host: &Host) {
    host.bus.emit(
        events::TASK_INDEX,
        json!({"revision": 0, "changedTaskIds": []}),
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    /// Every canonical method must reach a handler. `auth.start` is skipped because it opens a
    /// real browser OAuth flow; its routing is asserted by its own invalid-params test.
    #[tokio::test]
    async fn every_canonical_method_is_routed() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        for method in methods::ALL {
            if *method == methods::AUTH_START {
                continue;
            }
            let (result, _) = host.dispatch(method, json!({})).await;
            if let Err(error) = result {
                assert_ne!(
                    error.code,
                    error_codes::METHOD_NOT_FOUND,
                    "{method} has no dispatch arm"
                );
            }
        }
    }
}
