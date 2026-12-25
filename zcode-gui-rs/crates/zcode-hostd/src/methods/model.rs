//! Model catalog / selection methods. The catalog is the agent's `settings.model`; the host
//! projects provider rules and per-model overrides on top of it.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::RpcError;

use crate::host::{command_cas, Host};
use crate::methods::string_param;
use crate::supervisor::AgentApi;

impl Host {
    pub(crate) async fn model_list(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let agent = self.ensure_agent(&self.workspace).await?;
        let model = agent.model_settings();
        let mut view = self.host_state.model_view(&model, None);
        // A session that switched models must show its own selection, not the profile default.
        if let Some(session_id) = string_param(&params, "sessionId") {
            let selection = self
                .state
                .lock()
                .await
                .session_models
                .get(&session_id)
                .cloned();
            if let (Some(selection), Value::Object(object)) = (selection, &mut view) {
                object.insert("effectiveSelection".into(), selection);
            }
        }
        let provider_settings = self.host_state.provider_settings_view(&model);
        Ok(json!({
            "view": view,
            "providerSettings": provider_settings,
            "revision": self.host_state.provider_revision(),
            // Flat catalog for the composer picker: one entry per selectable model, already
            // tagged with the provider so the client never has to walk the settings shape.
            "models": flat_models(&view),
            "defaultModelId": default_model_id(&view),
        }))
    }

    pub(crate) async fn model_view(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let agent = self.ensure_agent(&self.workspace).await?;
        let model = agent.model_settings();
        let requested = params.get("selection").or_else(|| params.get("requested"));
        Ok(self.host_state.model_view(&model, requested))
    }

    pub(crate) async fn model_select(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId").ok_or_else(|| {
            RpcError::invalid_params("sessionId is required: model selection is session-scoped")
        })?;
        let provider = string_param(&params, "providerId")
            .or_else(|| string_param(&params, "provider"))
            .ok_or_else(|| RpcError::invalid_params("providerId is required"))?;
        let model = string_param(&params, "modelId")
            .or_else(|| string_param(&params, "model"))
            .ok_or_else(|| RpcError::invalid_params("modelId is required"))?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let base_revision = params
            .get("baseRevision")
            .and_then(Value::as_i64)
            .unwrap_or(0);
        self.switch_session_model(
            &agent,
            &workspace,
            &session_id,
            &provider,
            &model,
            &params,
            base_revision,
        )
        .await
    }

    /// `switchModelConfig` is a CAS command and its `thought` must be one of the model's
    /// `optionSpecs.reasoningLevel.values` (the official picker uses the highest level when the
    /// user picks a model). Shared by `model.select` and `session.set`.
    #[allow(clippy::too_many_arguments)]
    pub(crate) async fn switch_session_model(
        self: &Arc<Self>,
        agent: &Arc<dyn AgentApi>,
        workspace: &std::path::Path,
        session_id: &str,
        provider: &str,
        model: &str,
        params: &Value,
        base_revision: i64,
    ) -> Result<Value, RpcError> {
        let thought = string_param(params, "thoughtLevel")
            .or_else(|| string_param(params, "thought"))
            .filter(|level| !level.is_empty() && level != "default")
            .unwrap_or_else(|| self.resolve_reasoning_level(agent, provider, model));
        let envelope = Host::command_envelope(
            agent.client_id(),
            workspace,
            Some(session_id),
            "switchModelConfig",
            json!({"provider": provider, "model": model, "thought": thought}),
        );
        let ack = command_cas(agent, envelope, base_revision).await?;
        let selection = json!({
            "providerId": provider,
            "modelId": model,
            "options": {"reasoningLevel": thought},
        });
        self.state
            .lock()
            .await
            .session_models
            .insert(session_id.to_string(), selection.clone());
        Ok(json!({
            "sessionId": session_id,
            "providerId": provider,
            "modelId": model,
            "thoughtLevel": thought,
            "selection": selection,
            "ack": ack,
        }))
    }

    pub(crate) fn resolve_reasoning_level(
        self: &Arc<Self>,
        agent: &Arc<dyn AgentApi>,
        provider: &str,
        model: &str,
    ) -> String {
        let view = self.host_state.model_view(&agent.model_settings(), None);
        reasoning_level_from_view(&view, provider, model).unwrap_or_else(|| "max".to_string())
    }

    /// Resolve a `(provider_id, model_id)` pair to a human-readable label for turn telemetry
    /// (e.g. `Acme · auto/deepseek-v4.1-flash`), never leaking opaque `provider-<hex>` hashes.
    pub(crate) fn resolve_display_model(
        self: &Arc<Self>,
        agent: &Arc<dyn AgentApi>,
        provider_id: &str,
        model_id: &str,
    ) -> String {
        let view = self.host_state.model_view(&agent.model_settings(), None);
        let provider_name = view
            .get("providers")
            .and_then(Value::as_array)
            .and_then(|providers| {
                providers.iter().find(|item| {
                    item.get("providerId").and_then(Value::as_str) == Some(provider_id)
                })
            })
            .and_then(|item| item.get("providerName").and_then(Value::as_str))
            .filter(|name| !name.is_empty());
        format_display_model(provider_id, provider_name, model_id)
    }
}

pub(crate) fn is_opaque_provider_id(id: &str) -> bool {
    let Some(rest) = id.strip_prefix("provider-") else {
        return false;
    };
    let hex_len = rest.bytes().filter(|b| b.is_ascii_hexdigit()).count();
    hex_len >= 16 && rest.bytes().all(|b| b.is_ascii_hexdigit() || b == b'-')
}

pub(crate) fn format_display_model(
    provider_id: &str,
    provider_name: Option<&str>,
    model_id: &str,
) -> String {
    let name = provider_name
        .map(str::trim)
        .filter(|s| !s.is_empty() && !is_opaque_provider_id(s))
        .or_else(|| {
            let pid = provider_id.trim();
            (!pid.is_empty() && !is_opaque_provider_id(pid)).then_some(pid)
        });
    match name {
        Some(label) => format!("{label} · {model_id}"),
        None => model_id.to_string(),
    }
}

/// Highest declared reasoning level for `provider/model` (= renderer `completeNewModelSelection`).
fn reasoning_level_from_view(view: &Value, provider: &str, model: &str) -> Option<String> {
    let entry = view
        .get("providers")?
        .as_array()?
        .iter()
        .find(|item| item.get("providerId").and_then(Value::as_str) == Some(provider))?
        .get("models")?
        .as_array()?
        .iter()
        .find(|item| item.get("modelId").and_then(Value::as_str) == Some(model))?;
    [
        "/config/optionSpecs/reasoningLevel/values",
        "/effectiveConfig/optionSpecs/reasoningLevel/values",
        "/personalConfig/optionSpecs/reasoningLevel/values",
    ]
    .iter()
    .find_map(|pointer| {
        entry
            .pointer(pointer)
            .and_then(Value::as_array)
            .and_then(|values| values.last())
            .and_then(Value::as_str)
            .map(String::from)
    })
}

/// `view.providers[].models[]` → `[{providerId, modelId, displayName, description, selected,
/// available}]`. `selected` follows the view's effective/preferred selection.
fn flat_models(view: &Value) -> Vec<Value> {
    let selected = view
        .get("effectiveSelection")
        .or_else(|| view.get("preferredSelection"));
    let selected_provider = selected
        .and_then(|sel| sel.get("providerId"))
        .and_then(Value::as_str)
        .unwrap_or("");
    let selected_model = selected
        .and_then(|sel| sel.get("modelId"))
        .and_then(Value::as_str)
        .unwrap_or("");
    let mut models = Vec::new();
    let Some(providers) = view.get("providers").and_then(Value::as_array) else {
        return models;
    };
    for provider in providers {
        let provider_id = provider
            .get("providerId")
            .and_then(Value::as_str)
            .unwrap_or("");
        let provider_name = provider
            .get("providerName")
            .and_then(Value::as_str)
            .unwrap_or(provider_id);
        let enabled = provider
            .get("enabled")
            .and_then(Value::as_bool)
            .unwrap_or(true);
        let Some(items) = provider.get("models").and_then(Value::as_array) else {
            continue;
        };
        for item in items {
            let Some(model_id) = item.get("modelId").and_then(Value::as_str) else {
                continue;
            };
            let display_name = item
                .get("displayName")
                .and_then(Value::as_str)
                .filter(|name| !name.is_empty())
                .map(String::from)
                .unwrap_or_else(|| format!("{provider_name} · {model_id}"));
            models.push(json!({
                "providerId": provider_id,
                "providerName": provider_name,
                "modelId": model_id,
                "displayName": display_name,
                "description": item.get("description").cloned().unwrap_or(Value::Null),
                "selected": enabled
                    && provider_id == selected_provider
                    && model_id == selected_model,
                "available": enabled
                    && item
                        .get("selectable")
                        .and_then(Value::as_bool)
                        .unwrap_or(true),
            }));
        }
    }
    models
}

fn default_model_id(view: &Value) -> Value {
    view.get("effectiveSelection")
        .or_else(|| view.get("preferredSelection"))
        .and_then(|sel| {
            let provider = sel.get("providerId").and_then(Value::as_str)?;
            let model = sel.get("modelId").and_then(Value::as_str)?;
            Some(json!(format!("{provider}/{model}")))
        })
        .unwrap_or(Value::Null)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn model_view_returns_a_selection_projection_even_without_agent_settings() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let view = host.model_view(json!({})).await.unwrap();
        assert!(view.get("providers").is_some());
    }

    #[tokio::test]
    async fn model_select_requires_a_session() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host
            .model_select(json!({"providerId": "p", "modelId": "m"}))
            .await
            .unwrap_err();
        assert_eq!(error.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }

    #[test]
    fn flat_catalog_marks_the_preferred_selection() {
        let view = json!({
            "providers": [
                {
                    "providerId": "p1",
                    "providerName": "Provider One",
                    "enabled": true,
                    "models": [
                        {"modelId": "m1", "displayName": "Model One"},
                        {"modelId": "m2"}
                    ]
                },
                {
                    "providerId": "p2",
                    "providerName": "Provider Two",
                    "enabled": false,
                    "models": [{"modelId": "m3"}]
                }
            ],
            "preferredSelection": {"providerId": "p1", "modelId": "m2"}
        });

        let models = flat_models(&view);
        assert_eq!(models.len(), 3);
        assert_eq!(models[0]["providerId"], "p1");
        assert_eq!(models[0]["providerName"], "Provider One");
        assert_eq!(models[0]["displayName"], "Model One");
        assert_eq!(models[1]["selected"], true);
        assert_eq!(models[2]["available"], false);
        assert_eq!(default_model_id(&view), json!("p1/m2"));
    }

    #[test]
    fn reasoning_level_uses_highest_declared_value() {
        let view = json!({
            "providers": [{
                "providerId": "acme",
                "models": [{
                    "modelId": "auto/deepseek-v4.1-flash",
                    "config": {
                        "optionSpecs": {
                            "reasoningLevel": { "values": ["low", "high", "max"] }
                        }
                    }
                }]
            }]
        });
        assert_eq!(
            reasoning_level_from_view(&view, "acme", "auto/deepseek-v4.1-flash").as_deref(),
            Some("max")
        );
        assert_eq!(reasoning_level_from_view(&view, "acme", "missing"), None);
    }

    #[test]
    fn humanize_agent_message_formats_zod_issue_array() {
        let raw = r#"[{"code":"custom","path":["baseRevision"],"message":"CAS commands require baseRevision and baseLogEpoch"}]"#;
        let pretty = crate::host::humanize_agent_message("proto.invalidPayload", raw);
        assert_eq!(
            pretty,
            "协议参数无效：baseRevision: CAS commands require baseRevision and baseLogEpoch"
        );
    }

    #[tokio::test]
    async fn model_select_sends_base_revision_and_updates_session_selection() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let res = host
            .model_select(json!({
                "sessionId": "sess_1",
                "providerId": "acme",
                "modelId": "auto/deepseek-v4.1-flash"
            }))
            .await
            .unwrap();
        assert_eq!(res["providerId"], "acme");
        assert_eq!(res["modelId"], "auto/deepseek-v4.1-flash");
        assert_eq!(res["thoughtLevel"], "max");

        let agent = factory.agents()[0].clone();
        let cmds = agent.commands.lock().unwrap().clone();
        let last = cmds.last().unwrap();
        assert_eq!(last["type"], "switchModelConfig");
        assert_eq!(last["baseRevision"], 0);
        assert_eq!(last["payload"]["thought"], "max");

        let stored = host.state.lock().await.session_models.get("sess_1").cloned().unwrap();
        assert_eq!(stored["providerId"], "acme");
        assert_eq!(stored["modelId"], "auto/deepseek-v4.1-flash");
    }

    #[test]
    fn format_display_model_hides_opaque_provider_ids() {
        assert_eq!(
            format_display_model(
                "provider-2d112dd3b1144d2d800fb69d4aca0d0e",
                Some("Acme"),
                "auto/deepseek-v4.1-flash"
            ),
            "Acme · auto/deepseek-v4.1-flash"
        );
        assert_eq!(
            format_display_model(
                "provider-2d112dd3b1144d2d800fb69d4aca0d0e",
                None,
                "auto/deepseek-v4.1-flash"
            ),
            "auto/deepseek-v4.1-flash"
        );
        assert_eq!(
            format_display_model(
                "provider-2d112dd3b1144d2d800fb69d4aca0d0e",
                Some("provider-2d112dd3b1144d2d800fb69d4aca0d0e"),
                "auto/deepseek-v4.1-flash"
            ),
            "auto/deepseek-v4.1-flash"
        );
        assert_eq!(
            format_display_model("acme", None, "auto/deepseek-v4.1-flash"),
            "acme · auto/deepseek-v4.1-flash"
        );
    }
}
