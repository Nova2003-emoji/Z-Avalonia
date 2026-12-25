//! `provider.listModels`: probe a provider's standard `/v1/models` endpoint.
//!
//! The request is a one-shot, 10-second-timeout HTTPS call made by the Rust host. The API key is
//! passed in memory only, is never logged and is never written back to any file. The parser accepts
//! the OpenAI `{ "data": [{ "id": … }] }` envelope, a bare array, and the common
//! `{ "models": [{ "name": … }] }` shape used by several compatible gateways.

use std::time::Duration;

use serde_json::Value as J;

/// Default probe timeout. The UI awaits this call behind a spinner, never on the UI thread.
pub const LIST_MODELS_TIMEOUT: Duration = Duration::from_secs(10);

/// Normalize any provider base URL to the standard models endpoint.
///
/// * `https://api.openai.com/v1` → `https://api.openai.com/v1/models`
/// * `https://api.openai.com/v1/chat/completions` → `https://api.openai.com/v1/models`
/// * `https://gateway.test/openai` → `https://gateway.test/openai/v1/models`
pub fn models_url(base_url: &str) -> String {
    let mut base = base_url.trim().trim_end_matches('/').to_string();
    for suffix in ["/chat/completions", "/completions", "/responses"] {
        if let Some(stripped) = base.strip_suffix(suffix) {
            base = stripped.trim_end_matches('/').to_string();
            break;
        }
    }
    if base.ends_with("/models") {
        return base;
    }
    if base.ends_with("/v1") || base.contains("/v1/") {
        format!("{base}/models")
    } else {
        format!("{base}/v1/models")
    }
}

fn is_anthropic(api_type: &str) -> bool {
    api_type.to_ascii_lowercase().contains("anthropic")
}

/// Extract the model ids from any supported envelope. Sorted, de-duplicated, empty entries dropped.
pub fn parse_models(value: &J) -> Vec<String> {
    let entries: &[J] = match value {
        J::Array(items) => items,
        J::Object(object) => ["data", "models", "result", "items"]
            .iter()
            .find_map(|key| object.get(*key).and_then(J::as_array))
            .map(Vec::as_slice)
            .unwrap_or(&[]),
        _ => &[],
    };
    let mut out: Vec<String> = entries
        .iter()
        .filter_map(|entry| match entry {
            J::String(id) => Some(id.trim().to_string()),
            J::Object(object) => ["id", "name", "model", "modelId"]
                .iter()
                .find_map(|key| object.get(*key).and_then(J::as_str))
                .map(|id| id.trim().to_string()),
            _ => None,
        })
        .filter(|id| !id.is_empty())
        .collect();
    out.sort();
    out.dedup();
    out
}

/// Probe `/v1/models` with the given key. Errors are short and never echo the key.
pub async fn list_models(
    base_url: &str,
    api_key: &str,
    api_type: &str,
) -> Result<Vec<String>, String> {
    if base_url.trim().is_empty() {
        return Err("provider.baseUrl is empty".into());
    }
    let url = models_url(base_url);
    if !url.starts_with("http://") && !url.starts_with("https://") {
        return Err("provider.baseUrl must be http(s)".into());
    }

    let client = reqwest::Client::builder()
        .timeout(LIST_MODELS_TIMEOUT)
        .build()
        .map_err(|error| format!("provider-models.client: {error}"))?;
    let mut request = client.get(&url).header("accept", "application/json");
    if !api_key.trim().is_empty() {
        if is_anthropic(api_type) {
            request = request
                .header("x-api-key", api_key)
                .header("anthropic-version", "2023-06-01");
        }
        // Compatible gateways accept both; sending Bearer is harmless for Anthropic too.
        request = request.header("authorization", format!("Bearer {api_key}"));
    }

    let response = request
        .send()
        .await
        .map_err(|error| format!("provider-models.request: {error}"))?;
    let status = response.status();
    let body = response
        .text()
        .await
        .map_err(|error| format!("provider-models.body: {error}"))?;
    if !status.is_success() {
        let snippet = body.chars().take(160).collect::<String>();
        return Err(format!(
            "provider-models.status: HTTP {} {snippet}",
            status.as_u16()
        ));
    }
    let parsed: J = serde_json::from_str(&body)
        .map_err(|error| format!("provider-models.parse: {error}"))?;
    let models = parse_models(&parsed);
    if models.is_empty() {
        return Err("provider-models.empty: no model ids in the response".into());
    }
    Ok(models)
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    use tokio::net::TcpListener;

    #[test]
    fn models_url_normalizes_common_bases() {
        assert_eq!(
            models_url("https://api.openai.com/v1"),
            "https://api.openai.com/v1/models"
        );
        assert_eq!(
            models_url("https://api.openai.com/v1/chat/completions"),
            "https://api.openai.com/v1/models"
        );
        assert_eq!(
            models_url("https://gateway.test/openai/"),
            "https://gateway.test/openai/v1/models"
        );
        assert_eq!(
            models_url("https://api.anthropic.com/v1/models"),
            "https://api.anthropic.com/v1/models"
        );
    }

    #[test]
    fn parser_accepts_openai_array_and_names() {
        let openai: J =
            serde_json::from_str(r#"{"data":[{"id":"gpt-4o"},{"id":"o3"},{"id":"gpt-4o"}]}"#)
                .unwrap();
        assert_eq!(parse_models(&openai), vec!["gpt-4o", "o3"]);

        let bare: J = serde_json::from_str(r#"["b-model","a-model"]"#).unwrap();
        assert_eq!(parse_models(&bare), vec!["a-model", "b-model"]);

        let named: J =
            serde_json::from_str(r#"{"models":[{"name":"glm-5"},{"modelId":"deepseek-v4"}]}"#)
                .unwrap();
        assert_eq!(parse_models(&named), vec!["deepseek-v4", "glm-5"]);
    }

    #[tokio::test]
    async fn list_models_hits_v1_models_with_bearer_key() {
        let key = "test-key";
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let (mut socket, _) = listener.accept().await.unwrap();
            let mut buffer = [0u8; 2048];
            let read = socket.read(&mut buffer).await.unwrap();
            let request = String::from_utf8_lossy(&buffer[..read]).to_string();
            let lower = request.to_ascii_lowercase();
            assert!(lower.starts_with("get /v1/models "), "{request}");
            assert!(
                lower.contains(&format!("authorization: bearer {key}")),
                "{request}"
            );
            let body = r#"{"data":[{"id":"mock-a"},{"id":"mock-b"}]}"#;
            let response = format!(
                "HTTP/1.1 200 OK\r\ncontent-type: application/json\r\ncontent-length: {}\r\nconnection: close\r\n\r\n{}",
                body.len(),
                body
            );
            socket.write_all(response.as_bytes()).await.unwrap();
            socket.shutdown().await.unwrap();
        });

        let models = list_models(
            &format!("http://{address}"),
            "test-key",
            "openai-chat-completions",
        )
        .await
        .unwrap();
        assert_eq!(models, vec!["mock-a", "mock-b"]);
        server.await.unwrap();
    }

    #[tokio::test]
    async fn list_models_reports_http_errors_without_the_key() {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let (mut socket, _) = listener.accept().await.unwrap();
            let mut buffer = [0u8; 1024];
            let _ = socket.read(&mut buffer).await.unwrap();
            let body = "unauthorized";
            let response = format!(
                "HTTP/1.1 401 Unauthorized\r\ncontent-length: {}\r\nconnection: close\r\n\r\n{}",
                body.len(),
                body
            );
            socket.write_all(response.as_bytes()).await.unwrap();
        });

        let error = list_models(&format!("http://{address}/v1"), "sekret", "openai")
            .await
            .unwrap_err();
        assert!(error.contains("401"), "{error}");
        assert!(!error.contains("sekret"), "must not echo the key: {error}");
        server.await.unwrap();
    }
}
