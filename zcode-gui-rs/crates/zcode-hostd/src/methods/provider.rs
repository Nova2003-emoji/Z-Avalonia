//! `provider.*` — personal provider and model management over the official
//! `~/.zcode/v2/provider_config.json`.
//!
//! Model rules are always written to both `providerModelRules` and
//! `manualProviderModelRules` (the agent's strict personal-config schema rejects a file where a
//! provider-owned model is missing from either list). Master API keys are sealed in `credsec`
//! (`credentials.json`). Official `zcode.cjs` reads `access.apiKey` from `provider_config.json`
//! verbatim (it does not invoke `interaction/requestCredentialCipher` for custom providers), so
//! `provider_config.json` stores the agent-compatible key with owner-only `0600` permissions via
//! `atomic_write_private`. `provider.list` never exposes keys.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::{
    error_codes, ProviderDeleteResult, ProviderListResult, ProviderModel, ProviderSaveResult,
    ProviderSetEnabledResult, ProviderSummary, ProviderTestResult, RpcError,
};

use crate::host::Host;
use crate::methods::{bool_param, storage_error, string_param};

impl Host {
    async fn refresh_warm_provider_registry(self: &Arc<Self>, reason: &str) {
        if let Some(agent) = self.supervisor.current().await {
            let _ = tokio::time::timeout(
                std::time::Duration::from_secs(5),
                agent.request("provider/refreshRegistry", json!({ "reason": reason })),
            )
            .await;
        }
    }

    pub(crate) async fn provider_list(self: &Arc<Self>, _params: Value) -> Result<Value, RpcError> {
        let config = self
            .host_state
            .provider_config_read()
            .map_err(storage_error)?;
        let entries = provider_entries(&config);
        let default_provider_id = config
            .pointer("/config/defaultModelSelection/providerId")
            .and_then(Value::as_str)
            .map(String::from);
        encode(ProviderListResult {
            providers: entries,
            revision: self.host_state.provider_revision() as u64,
            default_provider_id,
        })
    }

    pub(crate) async fn provider_save(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let provider_name = string_param(&params, "providerName")
            .or_else(|| string_param(&params, "providerId"))
            .ok_or_else(|| RpcError::invalid_params("providerName is required"))?;
        let provider_id = string_param(&params, "providerId")
            .unwrap_or_else(|| format!("provider-{}", uuid::Uuid::new_v4().simple()));
        let enabled = bool_param(&params, "enabled").unwrap_or(true);
        let base_url = string_param(&params, "baseUrl").unwrap_or_default();
        let api_type = zcode_core::hostsvc::HostState::normalize_provider_api_type(
            string_param(&params, "apiType").as_deref().unwrap_or(""),
        )
        .to_string();
        let clear_api_key = bool_param(&params, "clearApiKey").unwrap_or(false);
        let api_key = string_param(&params, "apiKey");
        let models: Vec<Value> = params
            .get("models")
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default();
        for model in &models {
            if model
                .get("modelId")
                .and_then(Value::as_str)
                .map(|id| id.trim().is_empty())
                .unwrap_or(true)
            {
                return Err(RpcError::invalid_params("models[].modelId is required"));
            }
        }

        let credentials = zcode_core::credsec::CredentialStore::resolve(&self.home);
        credentials
            .ensure_dir()
            .map_err(|error| storage_error(format!("provider.credentials-dir: {error}")))?;
        let credential_key = format!("provider:{provider_id}:apiKey");
        let trimmed_key = api_key
            .as_deref()
            .map(str::trim)
            .filter(|key| !key.is_empty());
        if let Some(key) = trimmed_key {
            // Keep the encrypted master copy in `credsec` (`credentials.json`) for host-side
            // lookups (`provider.listModels`) and safe deletion, while writing the plaintext key
            // into `0600` `provider_config.json` because official `zcode.cjs` sends
            // `Authorization: Bearer ${access.apiKey}` verbatim without decrypting `enc:v2:...`.
            credentials
                .update_many(&[(credential_key.clone(), Some(key.into()))])
                .map_err(|error| storage_error(format!("provider.encrypt: {error}")))?;
        }
        if clear_api_key {
            let _ = credentials.update_many(&[(credential_key, None)]);
        }

        let id = self
            .host_state
            .upsert_personal_provider_full(
                Some(&provider_id),
                &provider_name,
                enabled,
                &base_url,
                &api_type,
                trimmed_key,
                clear_api_key,
                &models,
            )
            .map_err(storage_error)?;
        let revision = self.host_state.bump_provider_revision() as u64;
        let config = self
            .host_state
            .provider_config_read()
            .map_err(storage_error)?;
        let provider = provider_entries(&config)
            .into_iter()
            .find(|provider| provider.provider_id == id)
            .ok_or_else(|| RpcError::internal("provider.save: provider not found after write"))?;
        self.refresh_warm_provider_registry("provider-save").await;
        encode(ProviderSaveResult { provider, revision })
    }

    pub(crate) async fn provider_delete(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let provider_id = string_param(&params, "providerId")
            .ok_or_else(|| RpcError::invalid_params("providerId is required"))?;
        self.host_state
            .delete_personal_provider_full(&provider_id)
            .map_err(storage_error)?;
        let credentials = zcode_core::credsec::CredentialStore::resolve(&self.home);
        let _ = credentials.update_many(&[(format!("provider:{provider_id}:apiKey"), None)]);
        let revision = self.host_state.bump_provider_revision() as u64;
        self.refresh_warm_provider_registry("provider-delete").await;
        encode(ProviderDeleteResult {
            deleted: provider_id,
            revision,
        })
    }

    pub(crate) async fn provider_set_enabled(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let provider_id = string_param(&params, "providerId")
            .ok_or_else(|| RpcError::invalid_params("providerId is required"))?;
        let enabled = bool_param(&params, "enabled")
            .ok_or_else(|| RpcError::invalid_params("enabled is required"))?;
        self.host_state
            .provider_config_mutate(|value| {
                let rules = value
                    .pointer_mut("/config/providerConfigRules/providerRules")
                    .and_then(Value::as_array_mut)
                    .ok_or_else(|| "provider.invalid-config".to_string())?;
                let rule = rules
                    .iter_mut()
                    .find(|rule| {
                        rule.get("providerId").and_then(Value::as_str) == Some(provider_id.as_str())
                    })
                    .ok_or_else(|| "provider.not-found".to_string())?;
                rule["enabled"] = json!(enabled);
                Ok(())
            })
            .map_err(provider_error)?;
        let revision = self.host_state.bump_provider_revision() as u64;
        let config = self
            .host_state
            .provider_config_read()
            .map_err(storage_error)?;
        let provider = provider_entries(&config)
            .into_iter()
            .find(|provider| provider.provider_id == provider_id)
            .ok_or_else(|| provider_error("provider.not-found".to_string()))?;
        self.refresh_warm_provider_registry("provider-set-enabled").await;
        encode(ProviderSetEnabledResult { provider, revision })
    }

    /// Forward the connectivity probe to the agent (it owns credentials/adapters), matching the
    /// official desktop instead of probing the base URL from Rust.
    pub(crate) async fn provider_test_connectivity(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let provider_id = string_param(&params, "providerId")
            .ok_or_else(|| RpcError::invalid_params("providerId is required"))?;
        let config = self
            .host_state
            .provider_config_read()
            .map_err(storage_error)?;
        let provider = provider_entries(&config)
            .into_iter()
            .find(|provider| provider.provider_id == provider_id)
            .ok_or_else(|| provider_error("provider.not-found".to_string()))?;
        let model_id = string_param(&params, "modelId")
            .or_else(|| provider.models.first().map(|model| model.model_id.clone()))
            .ok_or_else(|| provider_error("provider.no-models".to_string()))?;

        // Auto-heal legacy `"openai-compatible"` written by earlier GUI builds so zcode.cjs accepts it.
        if !matches!(
            provider.api_type.as_str(),
            "openai-chat-completions" | "anthropic-messages" | "openai-responses"
        ) {
            let normalized =
                zcode_core::hostsvc::HostState::normalize_provider_api_type(&provider.api_type);
            let _ = self.host_state.provider_config_mutate(|value| {
                if let Some(rules) = value
                    .pointer_mut("/config/providerConfigRules/providerRules")
                    .and_then(Value::as_array_mut)
                {
                    if let Some(rule) = rules.iter_mut().find(|r| {
                        r.get("providerId").and_then(Value::as_str) == Some(provider_id.as_str())
                    }) {
                        if let Some(api) = rule.pointer_mut("/config/api").and_then(Value::as_object_mut)
                        {
                            api.insert("type".into(), json!(normalized));
                        }
                    }
                }
                Ok(())
            });
        }

        let workspace = self.workspace_from_params(&params)?;
        let agent = match self.ensure_agent(&workspace).await {
            Ok(agent) => agent,
            Err(error) => {
                return encode(ProviderTestResult {
                    success: false,
                    message: Some(error.message),
                })
            }
        };
        let _ = tokio::time::timeout(
            std::time::Duration::from_secs(15),
            agent.request(
                "provider/refreshRegistry",
                json!({"reason": "test-model-connectivity"}),
            ),
        )
        .await;
        let workspace_text = workspace.to_string_lossy().to_string();
        let request = json!({
            "workspace": {
                "workspacePath": workspace_text,
                "workspaceKey": workspace_text,
            },
            "selection": {"providerId": provider_id, "modelId": model_id},
        });
        let result = tokio::time::timeout(
            std::time::Duration::from_secs(120),
            agent.request("provider/testModelConnectivity", request),
        )
        .await;
        let value = match result {
            Err(_) => {
                return encode(ProviderTestResult {
                    success: false,
                    message: Some("provider.test-timeout".into()),
                })
            }
            Ok(Err(error)) => {
                return encode(ProviderTestResult {
                    success: false,
                    message: Some(error),
                })
            }
            Ok(Ok(value)) => value,
        };
        let success = value
            .get("success")
            .and_then(Value::as_bool)
            .unwrap_or_else(|| value.get("ok").and_then(Value::as_bool).unwrap_or(true));
        let message = value
            .pointer("/error/message")
            .or_else(|| value.get("message"))
            .and_then(Value::as_str)
            .map(String::from);
        encode(ProviderTestResult { success, message })
    }
    /// `provider.listModels`: probe the provider's `/v1/models`. The key is decrypted in memory,
    /// used for exactly one HTTPS request and never logged or persisted.
    pub(crate) async fn provider_list_models(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let provider_id = string_param(&params, "providerId");
        let mut base_url = string_param(&params, "baseUrl").unwrap_or_default();
        let mut api_type = string_param(&params, "apiType").unwrap_or_default();
        let mut api_key = string_param(&params, "apiKey").unwrap_or_default();

        if let Some(id) = provider_id.as_deref() {
            let config = self
                .host_state
                .provider_config_read()
                .map_err(storage_error)?;
            let provider = provider_entries(&config)
                .into_iter()
                .find(|provider| provider.provider_id == id)
                .ok_or_else(|| provider_error("provider.not-found".to_string()))?;
            if base_url.trim().is_empty() {
                base_url = provider.base_url;
            }
            if api_type.trim().is_empty() {
                api_type = provider.api_type;
            }
            if api_key.trim().is_empty() {
                // Decrypt only when the caller did not supply a temporary key.
                let credentials = zcode_core::credsec::CredentialStore::resolve(&self.home);
                if let Ok(Some(key)) = credentials.get(&format!("provider:{id}:apiKey")) {
                    api_key = key;
                }
            }
        } else if base_url.trim().is_empty() {
            return Err(RpcError::invalid_params(
                "providerId or baseUrl is required",
            ));
        }
        if api_type.trim().is_empty() {
            api_type = "openai-chat-completions".to_string();
        }

        let models = zcode_core::provider_models::list_models(&base_url, &api_key, &api_type)
            .await
            .map_err(provider_error)?;
        Ok(json!({
            "providerId": provider_id,
            "baseUrl": base_url,
            "models": models,
        }))
    }
}

fn provider_entries(config: &Value) -> Vec<ProviderSummary> {
    let rules = config
        .pointer("/config/providerConfigRules/providerRules")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let order = config
        .pointer("/config/providerOrder")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let mut ordered: Vec<Value> = Vec::new();
    for id in order.iter().filter_map(Value::as_str) {
        if let Some(rule) = rules
            .iter()
            .find(|rule| rule.get("providerId").and_then(Value::as_str) == Some(id))
        {
            ordered.push(rule.clone());
        }
    }
    for rule in rules {
        let id = rule.get("providerId").and_then(Value::as_str).unwrap_or("");
        if !ordered
            .iter()
            .any(|existing| existing.get("providerId").and_then(Value::as_str) == Some(id))
        {
            ordered.push(rule);
        }
    }
    ordered
        .iter()
        .filter_map(|rule| summary(config, rule))
        .collect()
}

fn summary(config: &Value, rule: &Value) -> Option<ProviderSummary> {
    let provider_id = rule.get("providerId").and_then(Value::as_str)?.to_string();
    let provider_config = rule.get("config").filter(|value| value.is_object());
    let base_url = provider_config
        .and_then(|value| value.pointer("/api/baseUrl"))
        .and_then(Value::as_str)
        .unwrap_or_default()
        .to_string();
    let api_type = provider_config
        .and_then(|value| value.pointer("/api/type"))
        .and_then(Value::as_str)
        .unwrap_or("openai-chat-completions")
        .to_string();
    let has_api_key = provider_config
        .and_then(|value| value.pointer("/access/apiKey"))
        .and_then(Value::as_str)
        .map(|value| !value.is_empty())
        .unwrap_or(false);

    let model_ids: Vec<String> = provider_config
        .and_then(|value| {
            value
                .get("modelOrder")
                .or_else(|| value.get("personalModelIds"))
        })
        .and_then(Value::as_array)
        .map(|ids| {
            ids.iter()
                .filter_map(Value::as_str)
                .map(String::from)
                .collect()
        })
        .unwrap_or_default();
    let models = model_ids
        .iter()
        .map(|model_id| {
            let model_config = config
                .pointer("/config/modelConfigRules/providerModelRules")
                .and_then(Value::as_array)
                .and_then(|rules| {
                    rules.iter().find(|rule| {
                        rule.get("providerId").and_then(Value::as_str) == Some(&provider_id)
                            && rule.get("modelId").and_then(Value::as_str) == Some(model_id)
                    })
                })
                .and_then(|rule| rule.get("config"))
                .filter(|value| value.is_object());
            ProviderModel {
                model_id: model_id.clone(),
                display_name: model_config
                    .and_then(|value| value.get("displayName"))
                    .and_then(Value::as_str)
                    .unwrap_or(model_id)
                    .to_string(),
                enabled: model_config
                    .and_then(|value| value.get("enabled"))
                    .and_then(Value::as_bool)
                    .unwrap_or(true),
                context_window: model_config
                    .and_then(|value| value.pointer("/properties/contextWindow"))
                    .and_then(Value::as_u64)
                    .unwrap_or(0),
            }
        })
        .collect();

    Some(ProviderSummary {
        provider_id,
        provider_name: rule
            .get("providerName")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string(),
        enabled: rule.get("enabled").and_then(Value::as_bool).unwrap_or(true),
        base_url,
        api_type,
        has_api_key,
        models,
    })
}

fn encode<T: serde::Serialize>(value: T) -> Result<Value, RpcError> {
    serde_json::to_value(value)
        .map_err(|error| RpcError::internal(format!("provider encode: {error}")))
}

pub(crate) fn provider_error(message: String) -> RpcError {
    let domain = message
        .split(':')
        .next()
        .filter(|code| code.starts_with("provider."))
        .unwrap_or("provider.failed")
        .to_string();
    RpcError::domain(error_codes::PROVIDER_ERROR, message, &domain, false, None)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;
    use serde_json::json;

    fn config_path(home: &std::path::Path) -> std::path::PathBuf {
        home.join(".zcode/v2/provider_config.json")
    }

    #[tokio::test]
    async fn provider_save_list_enable_delete_and_complete_model_rules() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let saved = host
            .provider_save(json!({
                "providerName": "M5 Provider",
                "baseUrl": "https://example.test/v1",
                "apiKey": "test-plaintext-key-placeholder",
                "models": [{"modelId": "m5-model", "contextWindow": 64000}]
            }))
            .await
            .unwrap();
        let saved: ProviderSaveResult = serde_json::from_value(saved).unwrap();
        assert_eq!(saved.provider.provider_name, "M5 Provider");
        assert!(saved.provider.has_api_key);
        assert_eq!(saved.provider.models[0].model_id, "m5-model");
        assert_eq!(saved.provider.models[0].context_window, 64000);

        let text = std::fs::read_to_string(config_path(home.path())).unwrap();
        assert!(
            !text.contains("enc:v2:") && !text.contains("enc:v1:"),
            "provider_config.json must not hold enc: ciphertext (zcode.cjs sends access.apiKey verbatim): {text}"
        );
        let creds_path = home.path().join(".zcode/v2/credentials.json");
        let creds_text = std::fs::read_to_string(creds_path).unwrap();
        assert!(
            !creds_text.contains("test-plaintext-key-placeholder") && creds_text.contains("enc:v2:"),
            "credentials.json must keep the encrypted master copy: {creds_text}"
        );
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let mode = std::fs::metadata(config_path(home.path()))
                .unwrap()
                .permissions()
                .mode()
                & 0o777;
            assert_eq!(mode, 0o600, "provider_config.json must be owner-only (0600)");
        }
        let parsed: Value = serde_json::from_str(&text).unwrap();
        let provider_model_rules = parsed
            .pointer("/config/modelConfigRules/providerModelRules")
            .and_then(Value::as_array)
            .unwrap();
        let manual_rules = parsed
            .pointer("/config/modelConfigRules/manualProviderModelRules")
            .and_then(Value::as_array)
            .unwrap();
        assert_eq!(provider_model_rules.len(), 1);
        assert_eq!(provider_model_rules[0]["modelId"], "m5-model");
        // Both required keys exist; the official schema forbids the same model in both lists.
        assert!(manual_rules.is_empty(), "{manual_rules:?}");

        let listed = host.provider_list(json!({})).await.unwrap();
        assert!(
            !listed.to_string().contains("test-plaintext-key-placeholder"),
            "provider.list must never leak plaintext keys"
        );
        let listed: ProviderListResult = serde_json::from_value(listed).unwrap();
        let provider = listed
            .providers
            .iter()
            .find(|provider| provider.provider_id == saved.provider.provider_id)
            .expect("saved provider listed");
        assert_eq!(provider.models.len(), 1);

        let disabled = host
            .provider_set_enabled(json!({
                "providerId": saved.provider.provider_id,
                "enabled": false
            }))
            .await
            .unwrap();
        let disabled: ProviderSetEnabledResult = serde_json::from_value(disabled).unwrap();
        assert!(!disabled.provider.enabled);

        let deleted = host
            .provider_delete(json!({"providerId": saved.provider.provider_id}))
            .await
            .unwrap();
        let deleted: ProviderDeleteResult = serde_json::from_value(deleted).unwrap();
        assert_eq!(deleted.deleted, saved.provider.provider_id);
        let after = host.provider_list(json!({})).await.unwrap();
        let after: ProviderListResult = serde_json::from_value(after).unwrap();
        assert!(!after
            .providers
            .iter()
            .any(|provider| provider.provider_id == deleted.deleted));
    }

    #[tokio::test]
    async fn provider_test_connectivity_forwards_to_the_agent() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let saved = host
            .provider_save(json!({
                "providerName": "Probe",
                "baseUrl": "https://example.test/v1",
                "models": [{"modelId": "probe-model"}]
            }))
            .await
            .unwrap();
        let provider_id = saved["provider"]["providerId"]
            .as_str()
            .unwrap()
            .to_string();

        let agent = host.ensure_agent(&host.workspace).await.unwrap();
        assert!(!factory.agents().is_empty());
        agent
            .request("provider/testModelConnectivity", json!({}))
            .await
            .unwrap();
        // The mock agent answers `{"ok": true}` unless a response is registered.
        let result = host
            .provider_test_connectivity(json!({"providerId": provider_id}))
            .await
            .unwrap();
        let result: ProviderTestResult = serde_json::from_value(result).unwrap();
        assert!(result.success, "{result:?}");

        let missing = host
            .provider_test_connectivity(json!({"providerId": "nope"}))
            .await
            .unwrap_err();
        assert_eq!(missing.code, error_codes::PROVIDER_ERROR);
    }

    #[tokio::test]
    async fn provider_list_models_uses_the_saved_endpoint_and_sealed_key() {
        use tokio::io::{AsyncReadExt, AsyncWriteExt};
        use tokio::net::TcpListener;

        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let (mut socket, _) = listener.accept().await.unwrap();
            let mut buffer = [0u8; 2048];
            let read = socket.read(&mut buffer).await.unwrap();
            let request = String::from_utf8_lossy(&buffer[..read]).to_ascii_lowercase();
            assert!(request.starts_with("get /v1/models "), "{request}");
            assert!(request.contains("authorization: bearer "), "{request}");
            let body = r#"{"data":[{"id":"provider-model-a"},{"id":"provider-model-b"}]}"#;
            let response = format!(
                "HTTP/1.1 200 OK\r\ncontent-type: application/json\r\ncontent-length: {}\r\nconnection: close\r\n\r\n{}",
                body.len(),
                body
            );
            socket.write_all(response.as_bytes()).await.unwrap();
        });

        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let saved = host
            .provider_save(json!({
                "providerName": "Probe",
                "baseUrl": format!("http://{address}"),
                "apiKey": "probe-secret",
                "models": [{"modelId": "x"}]
            }))
            .await
            .unwrap();
        let provider_id = saved["provider"]["providerId"].as_str().unwrap().to_string();

        let models = host
            .provider_list_models(json!({"providerId": provider_id}))
            .await
            .unwrap();
        assert_eq!(models["models"][0], "provider-model-a");
        assert_eq!(models["models"][1], "provider-model-b");
        server.await.unwrap();
    }

    #[tokio::test]
    async fn provider_save_update_keeps_the_existing_key_when_omitted() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let saved = host
            .provider_save(json!({
                "providerName": "Keep",
                "baseUrl": "https://a.test",
                "apiKey": "secret-one"
            }))
            .await
            .unwrap();
        let provider_id = saved["provider"]["providerId"]
            .as_str()
            .unwrap()
            .to_string();

        let updated = host
            .provider_save(json!({
                "providerId": provider_id,
                "providerName": "Keep renamed",
                "baseUrl": "https://b.test",
                "enabled": true
            }))
            .await
            .unwrap();
        assert_eq!(updated["provider"]["providerName"], "Keep renamed");
        assert_eq!(updated["provider"]["hasApiKey"], true);
        let text = std::fs::read_to_string(config_path(home.path())).unwrap();
        assert!(!text.contains("enc:v2:") && !text.contains("enc:v1:"));
        assert!(text.contains("secret-one"));
        let creds_path = home.path().join(".zcode/v2/credentials.json");
        let creds_text = std::fs::read_to_string(creds_path).unwrap();
        assert!(!creds_text.contains("secret-one") && creds_text.contains("enc:v2:"));

        let cleared = host
            .provider_save(json!({
                "providerId": provider_id,
                "providerName": "Keep",
                "clearApiKey": true
            }))
            .await
            .unwrap();
        assert_eq!(cleared["provider"]["hasApiKey"], false);
    }
}
