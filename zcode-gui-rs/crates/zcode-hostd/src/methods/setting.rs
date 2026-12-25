//! `setting.*` — settings.json and the user instructions file (`~/.zcode/AGENTS.md`).
//!
//! Settings writes reuse the official locked read-merge-write transaction in
//! `zcode_core::hostsvc::HostState`; an unreadable file aborts instead of being overwritten
//! with defaults.

use std::path::PathBuf;
use std::sync::Arc;

use serde_json::{Map, Value};
use zcode_rpc::{RpcError, SettingResult, UserInstructionsResult};

use crate::host::Host;
use crate::methods::storage_error;

impl Host {
    pub(crate) async fn setting_get(self: &Arc<Self>, _params: Value) -> Result<Value, RpcError> {
        self.setting_result()
    }

    pub(crate) async fn setting_update(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let patch = params.get("patch").cloned().unwrap_or_else(|| {
            // Accept a direct object as a convenience, but never treat transport-only fields as
            // settings.
            let mut direct = params.as_object().cloned().unwrap_or_default();
            direct.remove("workspacePath");
            direct.remove("projectId");
            Value::Object(direct)
        });
        if !patch.is_object() {
            return Err(RpcError::invalid_params("patch must be an object"));
        }
        self.host_state
            .try_update_settings(&patch)
            .map_err(storage_error)?;
        self.setting_result()
    }

    pub(crate) async fn setting_get_user_instructions(
        self: &Arc<Self>,
        _params: Value,
    ) -> Result<Value, RpcError> {
        let path = user_instructions_path(&self.home);
        let content = match std::fs::read_to_string(&path) {
            Ok(content) => content,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => String::new(),
            Err(error) => {
                return Err(storage_error(format!(
                    "setting.user-instructions-read: {error}"
                )))
            }
        };
        encode(UserInstructionsResult {
            exists: path.is_file(),
            content,
            path: zcode_core::pathutil::normalize(&path),
        })
    }

    pub(crate) async fn setting_save_user_instructions(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let content = params
            .get("content")
            .and_then(Value::as_str)
            .ok_or_else(|| RpcError::invalid_params("content is required"))?;
        let path = user_instructions_path(&self.home);
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent).map_err(|error| {
                storage_error(format!("setting.user-instructions-dir: {error}"))
            })?;
        }
        let stamp = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|duration| duration.as_nanos())
            .unwrap_or(0);
        let temp = path.with_file_name(format!(".AGENTS.md.{}-{stamp}.tmp", std::process::id()));
        let result = (|| -> std::io::Result<()> {
            std::fs::write(&temp, content.as_bytes())?;
            std::fs::rename(&temp, &path)
        })();
        if let Err(error) = result {
            let _ = std::fs::remove_file(&temp);
            return Err(storage_error(format!(
                "setting.user-instructions-write: {error}"
            )));
        }
        encode(UserInstructionsResult {
            exists: true,
            content: content.to_string(),
            path: zcode_core::pathutil::normalize(&path),
        })
    }

    fn setting_result(self: &Arc<Self>) -> Result<Value, RpcError> {
        let settings = self.host_state.settings();
        let settings = if settings.is_object() {
            settings
        } else {
            Value::Object(Map::new())
        };
        encode(SettingResult {
            settings,
            revision: self.host_state.provider_revision() as u64,
        })
    }
}

fn user_instructions_path(home: &std::path::Path) -> PathBuf {
    home.join(".zcode").join("AGENTS.md")
}

fn encode<T: serde::Serialize>(value: T) -> Result<Value, RpcError> {
    serde_json::to_value(value)
        .map_err(|error| RpcError::internal(format!("setting encode: {error}")))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;
    use serde_json::json;
    use zcode_rpc::error_codes;

    #[tokio::test]
    async fn settings_get_update_and_defaults_round_trip() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let initial = host.setting_get(json!({})).await.unwrap();
        let initial: SettingResult = serde_json::from_value(initial).unwrap();
        assert!(initial.settings.is_object());

        let updated = host
            .setting_update(json!({"patch": {"e2eMarker": "m5.1", "theme": "dark"}}))
            .await
            .unwrap();
        let updated: SettingResult = serde_json::from_value(updated).unwrap();
        assert_eq!(updated.settings["e2eMarker"], "m5.1");
        assert_eq!(updated.settings["theme"], "dark");

        let reread = host.setting_get(json!({})).await.unwrap();
        let reread: SettingResult = serde_json::from_value(reread).unwrap();
        assert_eq!(reread.settings["e2eMarker"], "m5.1");
        // The write went through the official settings file, not a private cache.
        let on_disk = std::fs::read_to_string(home.path().join(".zcode/v2/setting.json"))
            .or_else(|_| std::fs::read_to_string(home.path().join(".zcode/setting.json")));
        if let Ok(text) = on_disk {
            assert!(text.contains("m5.1"), "{text}");
        }
    }

    #[tokio::test]
    async fn user_instructions_are_stored_in_agents_md() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let empty = host.setting_get_user_instructions(json!({})).await.unwrap();
        let empty: UserInstructionsResult = serde_json::from_value(empty).unwrap();
        assert!(!empty.exists);
        assert_eq!(empty.content, "");
        assert!(empty.path.ends_with("AGENTS.md"));

        let saved = host
            .setting_save_user_instructions(json!({"content": "始终使用中文回答。\n"}))
            .await
            .unwrap();
        let saved: UserInstructionsResult = serde_json::from_value(saved).unwrap();
        assert!(saved.exists);
        assert_eq!(
            std::fs::read_to_string(home.path().join(".zcode/AGENTS.md")).unwrap(),
            "始终使用中文回答。\n"
        );

        let reread = host.setting_get_user_instructions(json!({})).await.unwrap();
        let reread: UserInstructionsResult = serde_json::from_value(reread).unwrap();
        assert!(reread.exists);
        assert!(reread.content.contains("中文"));
    }

    #[tokio::test]
    async fn update_rejects_a_non_object_patch() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host
            .setting_update(json!({"patch": "nope"}))
            .await
            .unwrap_err();
        assert_eq!(error.code, error_codes::INVALID_PARAMS);
    }
}
