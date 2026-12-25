//! `skills.*` — user/workspace skill management over the audited `zcode_core::skills`
//! discovery service. Plugin skills stay read-only; save/delete are constrained to the managed
//! roots by the core module.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::{error_codes, RpcError, SkillEntry, SkillReadResult, SkillsListResult};

use crate::host::Host;
use crate::methods::string_param;

impl Host {
    pub(crate) async fn skills_list(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        self.skills_result(&params)
    }

    pub(crate) async fn skills_read(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let read = self.skills_dispatch(&params, "read")?;
        encode(SkillReadResult {
            id: text(&read, "id"),
            name: text(&read, "name"),
            description: text(&read, "description"),
            path: text(&read, "path"),
            scope: text(&read, "scope"),
            read_only: read
                .get("readOnly")
                .and_then(Value::as_bool)
                .unwrap_or(false),
            content: text(&read, "content"),
        })
    }

    pub(crate) async fn skills_save(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        self.skills_dispatch(&params, "save")?;
        self.skills_result(&params)
    }

    pub(crate) async fn skills_delete(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        self.skills_dispatch(&params, "deleteSkill")?;
        self.skills_result(&params)
    }

    pub(crate) async fn skills_set_enabled(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        self.skills_dispatch(&params, "setEnabled")?;
        self.skills_result(&params)
    }

    fn skills_workspace(&self, params: &Value) -> String {
        string_param(params, "workspacePath")
            .unwrap_or_else(|| self.workspace.to_string_lossy().to_string())
    }

    fn skills_dispatch(&self, params: &Value, method: &str) -> Result<Value, RpcError> {
        let workspace = self.skills_workspace(params);
        zcode_core::skills::dispatch(&self.home, &workspace, method, params).map_err(skills_error)
    }

    fn skills_result(&self, params: &Value) -> Result<Value, RpcError> {
        let listed = self.skills_dispatch(params, "list")?;
        let skills = listed
            .get("skills")
            .and_then(Value::as_array)
            .into_iter()
            .flatten()
            .map(|skill| SkillEntry {
                id: text(skill, "id"),
                name: text(skill, "name"),
                description: text(skill, "description"),
                path: text(skill, "path"),
                scope: text(skill, "scope"),
                enabled: skill
                    .get("enabled")
                    .and_then(Value::as_bool)
                    .unwrap_or(true),
                read_only: skill.get("scope").and_then(Value::as_str) == Some("plugin"),
                source_path: skill
                    .get("sourcePath")
                    .and_then(Value::as_str)
                    .map(String::from),
                body: text(skill, "body"),
            })
            .collect();
        encode(SkillsListResult {
            skills,
            capability: listed
                .get("capability")
                .cloned()
                .unwrap_or_else(|| json!({"userScopeAvailable": true})),
            diagnostics: listed
                .get("diagnostics")
                .and_then(Value::as_array)
                .cloned()
                .unwrap_or_default(),
        })
    }
}

fn text(value: &Value, key: &str) -> String {
    value
        .get(key)
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string()
}

fn skills_error(error: impl Into<String>) -> RpcError {
    RpcError::domain(
        error_codes::SKILLS_ERROR,
        error,
        "skills.error",
        false,
        None,
    )
}

fn encode<T: serde::Serialize>(value: T) -> Result<Value, RpcError> {
    serde_json::to_value(value)
        .map_err(|error| RpcError::internal(format!("skills encode: {error}")))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn save_read_toggle_delete_over_rpc() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let workspace_path = workspace.path().to_string_lossy().to_string();

        let saved = host
            .skills_save(json!({
                "workspacePath": workspace_path,
                "name": "summarize",
                "description": "总结文档",
                "body": "Read the doc and summarize it.",
                "scope": "workspace",
            }))
            .await
            .unwrap();
        let saved: SkillsListResult = serde_json::from_value(saved).unwrap();
        let skill = saved
            .skills
            .iter()
            .find(|skill| skill.name == "summarize")
            .unwrap();
        assert_eq!(skill.scope, "workspace");
        assert!(!skill.read_only);

        let read = host
            .skills_read(json!({"skillId": skill.id, "workspacePath": workspace_path}))
            .await
            .unwrap();
        let read: SkillReadResult = serde_json::from_value(read).unwrap();
        assert!(read.content.contains("总结文档"));
        assert!(!read.read_only);

        let toggled = host
            .skills_set_enabled(json!({
                "skillId": skill.id,
                "enabled": false,
                "workspacePath": workspace_path,
            }))
            .await
            .unwrap();
        let toggled: SkillsListResult = serde_json::from_value(toggled).unwrap();
        assert!(
            !toggled
                .skills
                .iter()
                .find(|entry| entry.name == "summarize")
                .unwrap()
                .enabled
        );

        host.skills_delete(json!({
            "skillId": skill.id,
            "workspacePath": workspace_path,
        }))
        .await
        .unwrap();
        assert!(!workspace
            .path()
            .join(".zcode/skills/summarize/SKILL.md")
            .exists());
    }

    #[tokio::test]
    async fn plugin_skill_is_read_only_and_delete_is_refused() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        // A plugin skill: plugin.json declares `skills`, and the plugin is enabled.
        let plugin = home.path().join(".zcode/cli/plugins/acme/1.0.0");
        std::fs::create_dir_all(plugin.join(".zcode-plugin")).unwrap();
        std::fs::create_dir_all(plugin.join("skills/plugin-skill")).unwrap();
        std::fs::write(
            plugin.join(".zcode-plugin/plugin.json"),
            r#"{"name":"acme","skills":["skills"]}"#,
        )
        .unwrap();
        std::fs::write(
            plugin.join("skills/plugin-skill/SKILL.md"),
            "---\nname: plugin-skill\ndescription: read only\n---\nbody\n",
        )
        .unwrap();
        std::fs::create_dir_all(
            home.path()
                .join(".zcode/cli/plugins/cache/zcode-plugins-official"),
        )
        .unwrap();
        std::fs::write(
            home.path()
                .join(".zcode/cli/plugins/installed_plugins.json"),
            format!(
                r#"{{"plugins":[{{"id":"acme@market","installPath":{},"name":"acme"}}]}}"#,
                serde_json::to_string(&plugin.to_string_lossy()).unwrap()
            ),
        )
        .unwrap();
        std::fs::write(
            home.path().join(".zcode/cli/config.json"),
            r#"{"plugins":{"enabledPlugins":{"acme@market":true}}}"#,
        )
        .unwrap();

        let listed = host
            .skills_list(json!({"workspacePath": workspace.path().to_string_lossy()}))
            .await
            .unwrap();
        let listed: SkillsListResult = serde_json::from_value(listed).unwrap();
        let skill = listed
            .skills
            .iter()
            .find(|skill| skill.name == "plugin-skill")
            .unwrap();
        assert!(skill.read_only);
        assert_eq!(skill.scope, "plugin");

        let error = host
            .skills_delete(json!({
                "skillId": skill.id,
                "workspacePath": workspace.path().to_string_lossy(),
            }))
            .await
            .unwrap_err();
        assert_eq!(error.code, error_codes::SKILLS_ERROR);
    }
}
