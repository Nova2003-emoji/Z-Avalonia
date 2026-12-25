//! Project / task / task-group methods backed by the official tasks-index projection.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::{error_codes, methods, RpcError};

use crate::host::Host;
use crate::methods::{bool_param, emit_task_index, storage_error, string_param};

impl Host {
    pub(crate) async fn project_list(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let include_deleted = bool_param(&params, "includeDeleted").unwrap_or(false);
        let (mut projects, _) =
            zcode_core::hostsvc::read_project_index(&self.home, include_deleted);
        if !zcode_core::hostsvc::any_project_for_root(&self.home, &self.workspace, true) {
            zcode_core::hostsvc::ensure_workspace_project(&mut projects, &self.workspace);
        }
        // M7.0b: overlay the local icon sidecar onto the projection (official schema untouched).
        let icons = zcode_core::project_icons::read_icons(&self.home);
        if !icons.is_empty() {
            for project in &mut projects {
                if let Some(id) = project.get("id").and_then(Value::as_str) {
                    if let Some(icon) = icons.get(id) {
                        project["icon"] = json!(icon);
                    }
                }
            }
        }
        Ok(json!({"projects": projects, "revision": 0}))
    }

    /// `project.setIcon`: atomically persist one emoji/built-in icon (`icon: null` clears it).
    pub(crate) async fn project_set_icon(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let project_id = string_param(&params, "projectId")
            .or_else(|| string_param(&params, "id"))
            .ok_or_else(|| RpcError::invalid_params("projectId is required"))?;
        let icon = string_param(&params, "icon");
        zcode_core::project_icons::set_icon(&self.home, &project_id, icon.as_deref())
            .map_err(icon_error)
    }

    /// `project.getIcons`: the whole local icon sidecar, project-id ordered.
    pub(crate) async fn project_get_icons(
        self: &Arc<Self>,
        _params: Value,
    ) -> Result<Value, RpcError> {
        Ok(zcode_core::project_icons::list_icons(&self.home))
    }

    pub(crate) async fn project_tree_rpc(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let include_deleted = bool_param(&params, "includeDeleted").unwrap_or(false);
        let (projects, tasks) = self
            .project_tree(include_deleted)
            .await
            .map_err(storage_error)?;
        let mut result = json!({"projects": projects, "tasks": tasks, "revision": 0});
        if bool_param(&params, "includeDeletedTasks").unwrap_or(false) {
            result["deletedTasks"] = json!(zcode_core::hostsvc::read_deleted_tasks(&self.home));
        }
        Ok(result)
    }

    pub(crate) async fn project_save(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let project = zcode_core::hostdb::save_project(&self.home, &params)
            .map_err(RpcError::invalid_params)?;
        emit_task_index(self, "projects");
        Ok(project)
    }

    pub(crate) async fn project_delete(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let id = string_param(&params, "projectId")
            .or_else(|| string_param(&params, "id"))
            .ok_or_else(|| RpcError::invalid_params("projectId is required"))?;
        zcode_core::hostdb::delete_project(&self.home, &id).map_err(storage_error)?;
        emit_task_index(self, "projects");
        Ok(json!({"deleted": id}))
    }

    pub(crate) async fn project_reorder(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let ordered =
            zcode_core::hostdb::reorder_projects(&self.home, &params).map_err(storage_error)?;
        emit_task_index(self, "projects");
        Ok(json!({"projects": ordered, "revision": 0}))
    }

    pub(crate) async fn project_measure(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let ids = params
            .get("ids")
            .or_else(|| params.get("projectIds"))
            .and_then(Value::as_array)
            .map(|items| {
                items
                    .iter()
                    .filter_map(Value::as_str)
                    .map(String::from)
                    .collect::<Vec<_>>()
            })
            .unwrap_or_default();
        if ids.is_empty() {
            return Err(RpcError::invalid_params("ids is required"));
        }
        let agent = self.ensure_agent(&self.workspace).await?;
        let handle = agent.raw_handle().ok_or_else(|| {
            RpcError::domain(
                error_codes::AGENT_UNAVAILABLE,
                "project.measure needs a real agent process",
                "agent.unavailable",
                true,
                Some(500),
            )
        })?;
        zcode_core::projectdata::measure(&Arc::new(handle), &self.home, &ids)
            .await
            .map_err(RpcError::internal)
    }

    /// Soft-deleted projects (the "removed" section of the sidebar).
    pub(crate) async fn project_list_deleted(
        self: &Arc<Self>,
        _params: Value,
    ) -> Result<Value, RpcError> {
        let (projects, _) = zcode_core::hostsvc::read_project_index(&self.home, true);
        let deleted: Vec<Value> = projects
            .into_iter()
            .filter(|project| project.get("deleted").and_then(Value::as_bool) == Some(true))
            .collect();
        Ok(json!({"projects": deleted, "revision": 0}))
    }

    pub(crate) async fn project_restore(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let id = string_param(&params, "projectId")
            .or_else(|| string_param(&params, "id"))
            .ok_or_else(|| RpcError::invalid_params("projectId is required"))?;
        let project =
            zcode_core::hostdb::restore_project(&self.home, &id).map_err(storage_error)?;
        emit_task_index(self, "projects");
        Ok(json!({"project": project, "revision": 0}))
    }

    /// Permanently remove only the *ZCode data* for a soft-deleted project: agent session
    /// files, directory memory and git checkpoints. The user's project folder is never
    /// touched. A live session blocks the purge and the soft-deleted row is kept so the
    /// caller can retry later.
    pub(crate) async fn project_purge_data(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let id = string_param(&params, "projectId")
            .or_else(|| string_param(&params, "id"))
            .ok_or_else(|| RpcError::invalid_params("projectId is required"))?;
        let projects =
            zcode_core::hostdb::read_projects(&self.home, true).map_err(storage_error)?;
        let project = projects
            .iter()
            .find(|project| project.get("id").and_then(Value::as_str) == Some(id.as_str()))
            .ok_or_else(|| RpcError::invalid_params(format!("project.not-found: {id}")))?;
        if project.get("deleted").and_then(Value::as_bool) != Some(true) {
            return Err(RpcError::invalid_params(
                "project.data-requires-removed: remove the project first",
            ));
        }

        let running = self.project_running_sessions(&id).await;
        if running > 0 {
            return Ok(json!({
                "freedBytes": 0,
                "deletedSessions": 0,
                "runningSessions": running,
                "referencedSessions": 0,
                "failed": 0,
                "skipped": true,
                "message": "project data kept: a session is still running",
            }));
        }

        let agent = self.ensure_agent(&self.workspace).await?;
        let handle = agent.raw_handle().ok_or_else(|| {
            RpcError::domain(
                error_codes::AGENT_UNAVAILABLE,
                "project.purgeData needs a real agent process",
                "agent.unavailable",
                true,
                Some(500),
            )
        })?;
        let result = zcode_core::projectdata::delete(&Arc::new(handle), &self.home, &id)
            .await
            .map_err(storage_error)?;
        let mut result = result;
        if result.get("skipped").is_none() {
            result["skipped"] = json!(false);
        }
        if result.get("failed").and_then(Value::as_u64).unwrap_or(0) == 0
            && result
                .get("runningSessions")
                .and_then(Value::as_u64)
                .unwrap_or(0)
                == 0
        {
            emit_task_index(self, "projects");
        }
        Ok(result)
    }

    async fn project_running_sessions(&self, project_id: &str) -> u64 {
        let Some(agent) = self.supervisor.current().await else {
            return 0;
        };
        let Ok(sessions) = crate::host::session_list(&agent).await else {
            return 0;
        };
        let roots = zcode_core::hostdb::project_root_paths(&self.home, project_id);
        sessions
            .iter()
            .filter(|session| session_belongs_to(session, project_id, &roots))
            .filter(|session| session_is_running(session))
            .count() as u64
    }

    pub(crate) async fn task_list(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let include_archived = bool_param(&params, "includeArchived").unwrap_or(false);
        let include_deleted = bool_param(&params, "includeDeleted").unwrap_or(false);
        let limit = params
            .get("limit")
            .and_then(Value::as_u64)
            .unwrap_or(100)
            .clamp(1, 500) as usize;
        let offset: usize = string_param(&params, "cursor")
            .or_else(|| string_param(&params, "offset"))
            .and_then(|value| value.parse().ok())
            .unwrap_or(0);
        let project_id = string_param(&params, "projectId");

        let (_, mut tasks) = self
            .project_tree(include_deleted)
            .await
            .map_err(storage_error)?;
        if let Some(project_id) = project_id {
            tasks.retain(|task| {
                task.get("projectId").and_then(Value::as_str) == Some(project_id.as_str())
            });
        }
        if !include_archived {
            tasks.retain(|task| task.get("archived").and_then(Value::as_bool) != Some(true));
        }
        tasks.sort_by(|left, right| {
            let left = left.get("updatedAt").and_then(Value::as_i64).unwrap_or(0);
            let right = right.get("updatedAt").and_then(Value::as_i64).unwrap_or(0);
            right.cmp(&left)
        });
        let total = tasks.len();
        let page: Vec<Value> = tasks.into_iter().skip(offset).take(limit).collect();
        let next = offset + page.len();
        Ok(json!({
            "items": page,
            "total": total,
            "nextCursor": (next < total).then(|| next.to_string()),
            "revision": 0,
        }))
    }

    pub(crate) async fn task_get(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let task_id = string_param(&params, "taskId")
            .ok_or_else(|| RpcError::invalid_params("taskId is required"))?;
        let (_, tasks) = self.project_tree(true).await.map_err(storage_error)?;
        tasks
            .into_iter()
            .find(|task| task.get("taskId").and_then(Value::as_str) == Some(task_id.as_str()))
            .ok_or_else(|| RpcError::invalid_params(format!("task.not-found: {task_id}")))
    }

    pub(crate) async fn task_meta_rpc(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let task = self.task_get(params).await?;
        Ok(json!({
            "taskId": task.get("taskId").cloned().unwrap_or(Value::Null),
            "title": task.get("title").cloned().unwrap_or(Value::Null),
            "projectId": task.get("projectId").cloned().unwrap_or(Value::Null),
            "phase": task.get("phase").cloned().unwrap_or(Value::Null),
            "lastOutcome": task.get("lastOutcome").cloned().unwrap_or(Value::Null),
            "updatedAt": task.get("updatedAt").cloned().unwrap_or(Value::Null),
            "pinned": task.get("pinned").cloned().unwrap_or(Value::Bool(false)),
            "archived": task.get("archived").cloned().unwrap_or(Value::Bool(false)),
        }))
    }

    pub(crate) async fn task_group_list(
        self: &Arc<Self>,
        _params: Value,
    ) -> Result<Value, RpcError> {
        zcode_core::taskgroups::dispatch(&self.home, "read", &Value::Null).map_err(storage_error)
    }

    pub(crate) async fn task_group_save(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let saved = zcode_core::taskgroups::dispatch(&self.home, "save", &params)
            .map_err(RpcError::invalid_params)?;
        emit_task_index(self, "task-groups");
        Ok(saved)
    }

    /// One arm for the group operations whose params are forwarded verbatim
    /// (`move` / `reorder` / `delete` / `admit`). Errors carry `task-group.*` codes.
    pub(crate) async fn task_group_mutation(
        self: &Arc<Self>,
        params: Value,
        operation: &str,
    ) -> Result<Value, RpcError> {
        let result = zcode_core::taskgroups::dispatch(&self.home, operation, &params)
            .map_err(task_group_error)?;
        emit_task_index(self, "task-groups");
        Ok(result)
    }

    pub(crate) async fn task_group_ungroup(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let id = string_param(&params, "groupId")
            .or_else(|| string_param(&params, "id"))
            .ok_or_else(|| RpcError::invalid_params("groupId is required"))?;
        let result = zcode_core::taskgroups::dispatch(&self.home, "ungroup", &json!(id))
            .map_err(task_group_error)?;
        emit_task_index(self, "task-groups");
        Ok(result)
    }

    pub(crate) async fn task_move(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let moved =
            zcode_core::hostdb::move_task(&self.home, &params).map_err(RpcError::invalid_params)?;
        emit_task_index(self, "tasks");
        Ok(moved)
    }

    pub(crate) async fn task_archive(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let archived = params
            .get("archived")
            .and_then(Value::as_bool)
            .unwrap_or(true);
        let mutation = if archived {
            "archiveTask"
        } else {
            "unarchiveTask"
        };
        let task = zcode_core::hostdb::mutate_task(&self.home, mutation, &params)
            .map_err(RpcError::invalid_params)?;
        emit_task_index(self, "tasks");
        Ok(task)
    }

    pub(crate) async fn task_delete(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let task = zcode_core::hostdb::mutate_task(&self.home, "deleteTask", &params)
            .map_err(RpcError::invalid_params)?;
        emit_task_index(self, "tasks");
        Ok(task)
    }
}

/// Methods re-exported for the dispatch table's arity check (kept close to their implementations
/// so a new method cannot be added without a handler).
pub(crate) const _METHODS: &[&str] = &[
    methods::PROJECT_LIST,
    methods::PROJECT_TREE,
    methods::PROJECT_CREATE,
    methods::PROJECT_UPDATE,
    methods::PROJECT_DELETE,
    methods::PROJECT_REORDER,
    methods::PROJECT_MEASURE,
    methods::PROJECT_LIST_DELETED,
    methods::PROJECT_RESTORE,
    methods::PROJECT_PURGE_DATA,
    methods::TASK_LIST,
    methods::TASK_GET,
    methods::TASK_META,
    methods::TASK_GROUP_LIST,
    methods::TASK_GROUP_SAVE,
    methods::TASK_GROUP_MOVE,
    methods::TASK_GROUP_UNGROUP,
    methods::TASK_GROUP_REORDER,
    methods::TASK_GROUP_DELETE,
    methods::TASK_GROUP_ADMIT,
    methods::TASK_MOVE,
    methods::TASK_ARCHIVE,
    methods::TASK_DELETE,
];

fn task_group_error(error: impl Into<String>) -> RpcError {
    RpcError::domain(
        error_codes::TASK_GROUP_ERROR,
        error,
        "task.group.error",
        false,
        None,
    )
}

/// Does this agent session belong to the project? `projectId` wins; otherwise the session
/// workspace must sit under one of the project's roots.
fn session_belongs_to(session: &Value, project_id: &str, roots: &[String]) -> bool {
    if let Some(id) = session.get("projectId").and_then(Value::as_str) {
        if id == project_id {
            return true;
        }
        if !id.is_empty() {
            return false;
        }
    }
    let path = session
        .get("workspacePath")
        .or_else(|| session.get("workspace"))
        .or_else(|| session.get("cwd"))
        .and_then(Value::as_str)
        .map(|path| path.replace('\\', "/"));
    let Some(path) = path else {
        return false;
    };
    roots.iter().any(|root| {
        let root = root.replace('\\', "/");
        let root = root.trim_end_matches('/');
        path == root || path.starts_with(&format!("{root}/"))
    })
}

/// Only treat a session as running when the agent says so; the mere existence of an idle
/// session must not block `project.purgeData` forever.
fn session_is_running(session: &Value) -> bool {
    for key in ["status", "phase", "state"] {
        if let Some(status) = session.get(key).and_then(Value::as_str) {
            if matches!(
                status.trim().to_ascii_lowercase().as_str(),
                "running" | "streaming" | "working" | "busy" | "active" | "in_progress"
            ) {
                return true;
            }
        }
    }
    ["isRunning", "running"]
        .iter()
        .any(|key| session.get(key).and_then(Value::as_bool) == Some(true))
}

fn icon_error(message: String) -> RpcError {
    if message.starts_with("project.icon") {
        RpcError::invalid_params(message)
    } else {
        storage_error(message)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn project_list_synthesizes_the_launch_workspace() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let value = host.project_list(json!({})).await.unwrap();
        let projects = value["projects"].as_array().unwrap();
        assert!(projects
            .iter()
            .any(|project| project["roots"][0]["rootPath"]
                == json!(workspace.path().to_string_lossy())));
    }

    #[tokio::test]
    async fn project_icons_round_trip_and_project_list_projects_them() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let listed = host.project_list(json!({})).await.unwrap();
        let id = listed["projects"][0]["id"].as_str().unwrap().to_string();
        let set = host
            .project_set_icon(json!({"projectId": id, "icon": "🚀"}))
            .await
            .unwrap();
        assert_eq!(set["icon"], "🚀");
        assert!(zcode_core::project_icons::icons_path(home.path()).is_file());

        let after = host.project_list(json!({})).await.unwrap();
        let project = after["projects"]
            .as_array()
            .unwrap()
            .iter()
            .find(|project| project["id"] == json!(id))
            .unwrap();
        assert_eq!(project["icon"], "🚀");

        let icons = host.project_get_icons(json!({})).await.unwrap();
        assert_eq!(icons["icons"].as_array().unwrap().len(), 1);

        let invalid = host
            .project_set_icon(json!({"projectId": id, "icon": "a/b"}))
            .await
            .unwrap_err();
        assert_eq!(invalid.code, error_codes::INVALID_PARAMS);

        host.project_set_icon(json!({"projectId": id, "icon": null}))
            .await
            .unwrap();
        let cleared = host.project_list(json!({})).await.unwrap();
        let project = cleared["projects"]
            .as_array()
            .unwrap()
            .iter()
            .find(|project| project["id"] == json!(id))
            .unwrap();
        assert!(project.get("icon").is_none());
    }

    #[tokio::test]
    async fn project_tree_returns_persisted_and_live_tasks() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();
        agent
            .requests
            .lock()
            .unwrap()
            .push(("session/list".into(), json!({"workspace": {}})));
        // The mock returns `{"ok": true}` for session/list, so the projection falls back to the
        // persisted index; that must still include the workspace project.
        let value = host.project_tree_rpc(json!({})).await.unwrap();
        assert!(!value["projects"].as_array().unwrap().is_empty());
        assert!(value["tasks"].is_array());
    }

    #[tokio::test]
    async fn cold_start_task_list_returns_persisted_session_without_agent() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let workspace_str = workspace.path().to_string_lossy().to_string();
        zcode_core::hostdb::upsert_task(
            home.path(),
            &json!({
                "taskId": "sess-cold-1",
                "workspacePath": workspace_str,
                "title": "Cold Task",
                "mode": "build",
            }),
        )
        .unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        assert!(factory.agents().is_empty(), "agent must remain cold");
        let value = host.task_list(json!({"limit": 10})).await.unwrap();
        assert_eq!(value["total"], 1);
        assert_eq!(value["items"][0]["taskId"], "sess-cold-1");
        assert_eq!(value["items"][0]["title"], "Cold Task");
        assert!(factory.agents().is_empty(), "task.list must not spawn agent");
    }

    #[tokio::test]
    async fn task_list_paginates_and_filters_archived() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        for (id, archived) in [("t1", false), ("t2", true), ("t3", false)] {
            zcode_core::hostdb::mutate_task(
                home.path(),
                if archived {
                    "archiveTask"
                } else {
                    "renameTask"
                },
                &json!({"taskId": id, "title": id, "workspacePath": workspace.path()}),
            )
            .unwrap();
        }
        let value = host.task_list(json!({"limit": 1})).await.unwrap();
        assert_eq!(value["items"].as_array().unwrap().len(), 1);
        assert_eq!(value["total"], 2);
        assert!(value["nextCursor"].is_string());
    }

    #[tokio::test]
    async fn task_get_reports_missing_task() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host.task_get(json!({"taskId": "nope"})).await.unwrap_err();
        assert!(error.message.contains("task.not-found"));
    }

    #[test]
    fn method_table_matches_rpc_contract() {
        for method in _METHODS {
            assert!(zcode_rpc::methods::ALL.contains(method), "{method}");
        }
    }

    #[tokio::test]
    async fn task_group_move_reorder_ungroup_delete_round_trip() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _factory, mut rx) = crate::test_support::test_host_with_bus(
            home.path().to_path_buf(),
            workspace.path().to_path_buf(),
        );
        let ws = workspace.path().to_string_lossy().to_string();
        let group = host
            .task_group_save(json!({"title": "Batch"}))
            .await
            .unwrap();
        let group_id = group["id"].as_str().unwrap().to_string();

        host.task_group_mutation(
            json!({"tasks": [
                {"hostId": "local", "workspacePath": ws, "taskId": "t1"},
                {"hostId": "local", "workspacePath": ws, "taskId": "t2"}
            ]}),
            "admit",
        )
        .await
        .unwrap();
        for task_id in ["t1", "t2"] {
            host.task_group_mutation(
                json!({
                    "node": {"type": "task", "task": {"hostId": "local", "workspacePath": ws, "taskId": task_id}},
                    "sourceGroupId": Value::Null,
                    "groupId": group_id,
                }),
                "move",
            )
            .await
            .unwrap();
        }

        let read = host.task_group_list(json!({})).await.unwrap();
        let mut keys: Vec<String> = read["members"]
            .as_array()
            .unwrap()
            .iter()
            .filter(|member| member["groupId"] == json!(group_id))
            .map(|member| {
                serde_json::to_string(&json!([
                    member["workspaceKey"].as_str().unwrap(),
                    member["taskId"].as_str().unwrap()
                ]))
                .unwrap()
            })
            .collect();
        assert_eq!(keys.len(), 2);
        keys.reverse();
        host.task_group_mutation(json!({"groupId": group_id, "keys": keys}), "reorder")
            .await
            .unwrap();
        let read = host.task_group_list(json!({})).await.unwrap();
        let mut ordered_members: Vec<(i64, String)> = read["members"]
            .as_array()
            .unwrap()
            .iter()
            .filter(|member| member["groupId"] == json!(group_id))
            .map(|member| {
                (
                    member["sortOrder"].as_i64().unwrap(),
                    member["taskId"].as_str().unwrap().to_string(),
                )
            })
            .collect();
        ordered_members.sort_by_key(|(order, _)| *order);
        let expected_ids: Vec<String> = keys
            .iter()
            .map(|key| {
                serde_json::from_str::<Vec<String>>(key)
                    .unwrap()
                    .get(1)
                    .cloned()
                    .unwrap()
            })
            .collect();
        assert_eq!(
            ordered_members
                .into_iter()
                .map(|(_, id)| id)
                .collect::<Vec<_>>(),
            expected_ids
        );

        host.task_group_ungroup(json!({"groupId": group_id}))
            .await
            .unwrap();
        let read = host.task_group_list(json!({})).await.unwrap();
        assert!(read["groups"].as_array().unwrap().is_empty());
        // The tasks are released to the root list, never deleted.
        assert_eq!(read["order"].as_array().unwrap().len(), 2);

        // A second group proves delete works and also releases its members.
        let group = host
            .task_group_save(json!({"title": "Temp"}))
            .await
            .unwrap();
        let group_id = group["id"].as_str().unwrap().to_string();
        host.task_group_mutation(json!({"groupId": group_id}), "delete")
            .await
            .unwrap();
        let read = host.task_group_list(json!({})).await.unwrap();
        assert!(read["groups"].as_array().unwrap().is_empty());

        let mut saw_index = false;
        while let Ok(frame) = rx.try_recv() {
            if frame["method"] == zcode_rpc::events::TASK_INDEX {
                saw_index = true;
            }
        }
        assert!(saw_index, "task-group mutations must emit evt.task.index");
    }

    #[tokio::test]
    async fn task_groups_survive_a_host_restart() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let group_id = {
            let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
            let group = host
                .task_group_save(json!({"title": "Persisted"}))
                .await
                .unwrap();
            group["id"].as_str().unwrap().to_string()
        };

        // A fresh Host over the same HOME is the restart path: the structure comes back from
        // the tasks-index database, not from in-memory state.
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let structure = host.task_group_list(json!({})).await.unwrap();
        let group = structure["groups"]
            .as_array()
            .unwrap()
            .iter()
            .find(|group| group["id"] == json!(group_id))
            .expect("group survived restart");
        assert_eq!(group["title"], "Persisted");
    }

    #[tokio::test]
    async fn list_deleted_restore_and_purge_guards() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let project_root = home.path().join("my-project");
        std::fs::create_dir_all(&project_root).unwrap();
        std::fs::write(project_root.join("README.md"), "user data").unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let project = zcode_core::hostdb::save_project(
            home.path(),
            &json!({"name": "My Project", "roots": [project_root.to_string_lossy()]}),
        )
        .unwrap();
        let project_id = project["id"].as_str().unwrap().to_string();

        host.project_delete(json!({"projectId": project_id}))
            .await
            .unwrap();
        let deleted = host.project_list_deleted(json!({})).await.unwrap();
        assert!(deleted["projects"]
            .as_array()
            .unwrap()
            .iter()
            .any(|entry| entry["id"] == json!(project_id)));

        // purgeData refuses a project that is still live.
        let live_root = home.path().join("live");
        std::fs::create_dir_all(&live_root).unwrap();
        let live = zcode_core::hostdb::save_project(
            home.path(),
            &json!({"name": "Live", "roots": [live_root.to_string_lossy()]}),
        )
        .unwrap();
        let error = host
            .project_purge_data(json!({"projectId": live["id"]}))
            .await
            .unwrap_err();
        assert!(error.message.contains("project.data-requires-removed"));

        // A running session protects the data and keeps the soft-deleted state.
        host.ensure_agent(workspace.path()).await.unwrap();
        let agent = factory.agents()[0].clone();
        agent.respond(
            "session/list",
            json!({"sessions": [{
                "sessionId": "s1",
                "projectId": project_id,
                "status": "running",
                "workspacePath": project_root.to_string_lossy(),
            }]}),
        );
        let skipped = host
            .project_purge_data(json!({"projectId": project_id}))
            .await
            .unwrap();
        assert_eq!(skipped["skipped"], true);
        assert_eq!(skipped["runningSessions"], 1);
        assert!(project_root.join("README.md").is_file());
        let deleted = host.project_list_deleted(json!({})).await.unwrap();
        assert!(deleted["projects"]
            .as_array()
            .unwrap()
            .iter()
            .any(|entry| entry["id"] == json!(project_id)));

        // Restore brings the project back and clears the removed list entry.
        let restored = host
            .project_restore(json!({"projectId": project_id}))
            .await
            .unwrap();
        assert_eq!(restored["project"]["deleted"], false);
        let deleted = host.project_list_deleted(json!({})).await.unwrap();
        assert!(!deleted["projects"]
            .as_array()
            .unwrap()
            .iter()
            .any(|entry| entry["id"] == json!(project_id)));
    }
}
