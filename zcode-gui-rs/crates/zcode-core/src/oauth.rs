//! Official ZCode OAuth account login (desktop polling flow).
//!
//! Protocol and storage semantics are ported from the official Apache-2.0 ZCode sources
//! (`zai-org/ZCode`): `packages/services/src/oauth/oauthService.ts`,
//! `providers/{zai,bigmodel}ProviderAdapter.ts`, `repo/oauthCredentialRepo.ts`,
//! `packages/shared/src/oauth.ts`, and `apps/zcode-cli/docs/design/v2/auth-login.md`.
//!
//! Flow (renderer calls `oauth.startOAuthWithPolling(provider)`):
//!   1. POST `{api}/oauth/cli/init` with a random poll token (Bearer) and `{provider}`.
//!   2. The renderer opens the returned `authorize_url` in the system browser.
//!   3. The renderer polls `oauth.pollPendingOAuth()`; we GET `{api}/oauth/cli/poll/{flow_id}`.
//!   4. `ready` carries the ZCode JWT, provider access token and user profile; we persist
//!      them into the shared credential store (`oauth:*`, `zcodejwttoken`).
//!   5. Deep links (`zcode://oauth/callback`) may arrive first; `handleCallback` validates
//!      state, exchanges a legacy code, or records attribution only.
//!
//! Model requests are made by the official agent, which delegates credential decryption to
//! the host over `interaction/requestCredentialCipher` (see `agent.rs` and `credsec.rs`).

use crate::credsec::{CredError, CredentialStore};
use base64::Engine;
use serde_json::{json, Map, Value as J};
use std::sync::Mutex;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use url::Url;

const OAUTH_TIMEOUT_MS: u64 = 5 * 60 * 1000;
/// Per-request timeout for every OAuth HTTP call (the shared client timeout).
const HTTP_TIMEOUT_MS: u64 = 20_000;
/// How long a deep-link callback waits for another completer to release the claim before it
/// gives up. The worst-case owner is another deep-link callback, which may run a token POST and
/// then a business-login POST back to back (two 20s HTTP timeouts) plus a local store write, so
/// the cap is `2 × HTTP timeout` plus a margin. The wait is additionally bounded by the flow
/// deadline.
const CALLBACK_CLAIM_WAIT_MS: u64 = 2 * HTTP_TIMEOUT_MS + 15_000;
const DEFAULT_APP_VERSION: &str = "4.0.0";

/// Percent-encode a URL path segment but keep unreserved characters (official uses
/// `encodeURIComponent`, which leaves `-._~` intact).
const PATH_SEGMENT: &percent_encoding::AsciiSet = &percent_encoding::NON_ALPHANUMERIC
    .remove(b'-')
    .remove(b'.')
    .remove(b'_')
    .remove(b'~');

#[derive(Clone, Copy)]
struct ProviderCfg {
    id: &'static str,
    display_name: &'static str,
    order: u32,
    token_url: &'static str,
    business_login_url: &'static str,
}

const ZAI_TOKEN: &str = "https://zcode.z.ai/api/v1/oauth/token";
const ZAI_BUSINESS_LOGIN: &str = "https://api.z.ai/api/auth/z/login";

fn env_trim(key: &str) -> Option<String> {
    std::env::var(key)
        .ok()
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty())
}

fn api_base() -> String {
    env_trim("ZCODE_GUI_OAUTH_API_BASE")
        .or_else(|| env_trim("ZCODE_API_BASE"))
        .unwrap_or_else(|| "https://zcode.z.ai/api/v1".to_string())
        .trim_end_matches('/')
        .to_string()
}

fn app_version() -> String {
    env_trim("ZCODE_GUI_OAUTH_APP_VERSION").unwrap_or_else(|| DEFAULT_APP_VERSION.to_string())
}

fn provider_cfg(provider: &str) -> Option<ProviderCfg> {
    match provider {
        "bigmodel" => Some(ProviderCfg {
            id: "bigmodel",
            display_name: "BigModel",
            order: 0,
            token_url: ZAI_TOKEN,
            business_login_url: ZAI_BUSINESS_LOGIN,
        }),
        "zai" => Some(ProviderCfg {
            id: "zai",
            display_name: "Z.ai",
            order: 1,
            token_url: ZAI_TOKEN,
            business_login_url: ZAI_BUSINESS_LOGIN,
        }),
        "zai_cn" => Some(ProviderCfg {
            id: "zai_cn",
            display_name: "Z.ai (CN)",
            order: 2,
            token_url: ZAI_TOKEN,
            business_login_url: ZAI_BUSINESS_LOGIN,
        }),
        _ => None,
    }
}

fn provider_token_url(cfg: &ProviderCfg) -> String {
    match cfg.id {
        "bigmodel" => {
            env_trim("BIGMODEL_OAUTH_TOKEN_URL").unwrap_or_else(|| cfg.token_url.to_string())
        }
        "zai" | "zai_cn" => {
            env_trim("ZAI_OAUTH_TOKEN_URL").unwrap_or_else(|| cfg.token_url.to_string())
        }
        _ => cfg.token_url.to_string(),
    }
}

fn business_login_url(cfg: &ProviderCfg) -> String {
    env_trim("ZAI_BUSINESS_LOGIN_URL").unwrap_or_else(|| cfg.business_login_url.to_string())
}

fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_millis() as u64)
        .unwrap_or(0)
}

/// Result of a failed completion attempt.
///
/// `Retryable` failures (transport errors, timeouts, 5xx/408/429) leave the flow pending so a
/// later poll can try again; `Terminal` failures (the server explicitly rejected the token,
/// the payload is unusable, or the local store failed) end the flow and must be surfaced as an
/// error. Keeping this distinction in the type stops the polling loop from being torn down by
/// a transient network blip while still failing fast on a real rejection.
#[derive(Debug)]
enum CompletionError {
    Retryable(String),
    Terminal(String),
}

impl CompletionError {
    /// Only used by test helpers that collapse the classification back into a message; the
    /// production callers match on the variant so the distinction is never lost.
    #[cfg(test)]
    fn into_message(self) -> String {
        match self {
            CompletionError::Retryable(message) | CompletionError::Terminal(message) => message,
        }
    }
}

/// Why a claim attempt did not succeed. `Busy` is distinct from `Unavailable` on purpose: the
/// flow still exists and another completer owns it, so a deep-link callback may wait for it
/// instead of dropping its one-shot code.
enum ClaimAttempt {
    Claimed,
    Busy { deadline: Instant },
    Unavailable,
}

#[derive(Clone)]
struct PendingFlow {
    provider: String,
    state: String,
    poll_token: String,
    poll_url: String,
    interval: Duration,
    next_poll: Instant,
    /// Absolute deadline derived from the server's `expires_at`/`server_time` so a server
    /// that keeps answering `pending` cannot be polled past the advertised flow lifetime.
    deadline: Instant,
    generation: u64,
    redirect_uri: String,
    /// Set while exactly one completer owns this flow's network phase. A second overlapping
    /// completer (two polls, or a poll racing the deep-link callback) must not issue another
    /// business-login request, and a completer that fails must not tear down a flow that the
    /// other one could still finish. The owner clears this again on failure/cancellation so a
    /// later poll can retry; a successful completion consumes `pending` instead.
    completing: bool,
}

#[derive(Clone)]
struct CompletedFlow {
    state: String,
    provider: String,
    generation: u64,
    expires_at_ms: u64,
}

struct Inner {
    pending: Option<PendingFlow>,
    completed: Option<CompletedFlow>,
    generation: u64,
    expired_generation: Option<u64>,
    /// Deep-link callbacks currently running. Poll must not clear a flow while a callback is
    /// still parsing or waiting for the claim: it may already hold the one-time code.
    callbacks: usize,
}

pub struct OAuthState {
    store: CredentialStore,
    http: reqwest::Client,
    inner: Mutex<Inner>,
    /// Test-only hook: a sender notified whenever a deep-link callback observes a busy claim
    /// and enters its wait loop. Lets tests synchronise on that point instead of sleeping.
    #[cfg(test)]
    callback_busy: Mutex<Option<std::sync::mpsc::Sender<()>>>,
}

/// RAII guard for [`OAuthState::try_claim_completion`]. Dropping it releases the claim without
/// touching a flow that was already consumed or replaced, which also makes a cancelled or
/// failed completion retryable instead of leaving the login stuck.
struct CompletionClaim<'a> {
    state: &'a OAuthState,
    generation: u64,
}

impl Drop for CompletionClaim<'_> {
    fn drop(&mut self) {
        self.state.release_completion_claim(self.generation);
    }
}

/// Tracks an in-flight deep-link callback so polling does not clear its flow mid-flight.
struct CallbackGuard<'a> {
    state: &'a OAuthState,
}

impl Drop for CallbackGuard<'_> {
    fn drop(&mut self) {
        let mut inner = self
            .state
            .inner
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        inner.callbacks = inner.callbacks.saturating_sub(1);
    }
}

impl OAuthState {
    pub fn new(store: CredentialStore) -> Self {
        Self {
            store,
            http: reqwest::Client::builder()
                .timeout(Duration::from_millis(HTTP_TIMEOUT_MS))
                .build()
                .unwrap_or_else(|_| reqwest::Client::new()),
            inner: Mutex::new(Inner {
                pending: None,
                completed: None,
                generation: 0,
                expired_generation: None,
                callbacks: 0,
            }),
            #[cfg(test)]
            callback_busy: Mutex::new(None),
        }
    }

    pub fn get_providers(&self) -> J {
        let mut providers: Vec<J> = ["bigmodel", "zai", "zai_cn"]
            .iter()
            .filter_map(|id| provider_cfg(id))
            .map(|cfg| {
                json!({
                    "id": cfg.id,
                    "displayName": cfg.display_name,
                    "enabled": true,
                    "order": cfg.order,
                })
            })
            .collect();
        providers.sort_by_key(|value| value.get("order").and_then(J::as_u64).unwrap_or(0));
        J::Array(providers)
    }

    pub fn get_active_provider(&self) -> Result<J, String> {
        match self
            .store
            .get("oauth:active_provider")
            .map_err(|e| e.to_string())?
        {
            Some(provider) if !provider.trim().is_empty() => Ok(J::String(provider)),
            _ => Ok(J::Null),
        }
    }

    pub fn session_user(&self) -> Result<Option<J>, String> {
        self.restore_user().map_err(|e| e.to_string())
    }

    fn restore_user(&self) -> Result<Option<J>, CredError> {
        let raw = self
            .store
            .get_many(&["oauth:active_provider", "zcodejwttoken"])?;
        let provider = raw
            .get("oauth:active_provider")
            .and_then(J::as_str)
            .unwrap_or("");
        let jwt = raw.get("zcodejwttoken").and_then(J::as_str).unwrap_or("");
        if provider.is_empty() || jwt.is_empty() {
            return Ok(None);
        }
        let profile_key = format!("oauth:{provider}:user_info");
        let profile = self
            .store
            .get_many(&[profile_key.as_str()])?
            .get(profile_key.as_str())
            .and_then(J::as_str)
            .map(str::to_string);
        let Some(profile) = profile else {
            return Ok(None);
        };
        Ok(profile_from_stored(provider, &profile))
    }

    pub fn get_account_availability(&self) -> Result<J, String> {
        let raw = self
            .store
            .get_many(&[
                "oauth:active_provider",
                "oauth:session_revision",
                "oauth:linked_bigmodel",
            ])
            .map_err(|e| e.to_string())?;
        let provider = raw
            .get("oauth:active_provider")
            .and_then(J::as_str)
            .unwrap_or("");
        let revision = raw
            .get("oauth:session_revision")
            .and_then(J::as_str)
            .map(J::from)
            .unwrap_or(J::Null);
        if provider.is_empty() {
            return Ok(json!({
                "loginProvider": J::Null, "userId": J::Null,
                "sessionRevision": J::Null, "families": []
            }));
        }
        let profile = self.restore_user().map_err(|e| e.to_string())?;
        let linked = raw
            .get("oauth:linked_bigmodel")
            .and_then(J::as_str)
            .and_then(|text| serde_json::from_str::<J>(text).ok());
        let mut families: Vec<&str> = Vec::new();
        match provider {
            "zai" => {
                families.push("zai");
                if linked.is_some() {
                    families.push("bigmodel");
                }
            }
            "bigmodel" => families.push("bigmodel"),
            "zai_cn" if linked.is_some() => families.push("bigmodel"),
            _ => {}
        }
        Ok(json!({
            "loginProvider": profile.as_ref().map(|_| J::from(provider)).unwrap_or(J::Null),
            "userId": profile.as_ref().and_then(|p| p.get("id")).cloned().unwrap_or(J::Null),
            "sessionRevision": revision,
            "families": families,
        }))
    }

    pub fn get_website_session(&self) -> Result<J, String> {
        // The embedded Coding Plan webview only needs this for hosted account pages; the
        // renderer degrades when it is null. Do not expose tokens to embedded pages.
        Ok(J::Null)
    }

    pub fn restore_cached_session_state(&self) -> Result<J, String> {
        let raw = self
            .store
            .get_many(&["oauth:active_provider", "zcodejwttoken"])
            .map_err(|e| e.to_string())?;
        let provider = raw
            .get("oauth:active_provider")
            .and_then(J::as_str)
            .unwrap_or("");
        let jwt = raw.get("zcodejwttoken").and_then(J::as_str).unwrap_or("");
        if provider.is_empty() || jwt.is_empty() {
            return Ok(json!({"status": "signed-out"}));
        }
        if jwt_expired(jwt) {
            return Ok(json!({
                "status": "reauthentication-required",
                "reason": "jwt-expired"
            }));
        }
        match self.restore_user() {
            Ok(Some(user)) => Ok(json!({"status": "authenticated", "userInfo": user})),
            _ => Ok(json!({"status": "signed-out"})),
        }
    }

    pub fn restore_cached_session(&self) -> Result<J, String> {
        Ok(self.session_user()?.unwrap_or(J::Null))
    }

    pub async fn restore_session(&self) -> Result<J, String> {
        let Some(user) = self.session_user()? else {
            return Ok(J::Null);
        };
        let raw = self
            .store
            .get_many(&["oauth:active_provider", "zcodejwttoken"])
            .map_err(|e| e.to_string())?;
        let provider = raw
            .get("oauth:active_provider")
            .and_then(J::as_str)
            .unwrap_or("");
        let jwt = raw.get("zcodejwttoken").and_then(J::as_str).unwrap_or("");
        let Some(cfg) = provider_cfg(provider) else {
            return Ok(J::Null);
        };
        let url = format!("{}/oauth/profile", api_base());
        match self
            .http
            .get(&url)
            .bearer_auth(jwt)
            .header("X-ZCode-App-Version", app_version())
            .send()
            .await
        {
            Ok(response) if response.status().is_success() => {
                let _ = cfg;
                Ok(user)
            }
            _ => Ok(J::Null),
        }
    }

    /// `oauth.startOAuth` — the desktop flow always uses backend polling now.
    pub async fn start_oauth(&self, provider: &str) -> Result<J, String> {
        self.start_oauth_with_polling(provider).await
    }

    pub async fn start_oauth_with_polling(&self, provider: &str) -> Result<J, String> {
        let cfg =
            provider_cfg(provider).ok_or_else(|| format!("unknown OAuth provider: {provider}"))?;
        let generation = {
            let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
            inner.generation += 1;
            inner.pending = None;
            inner.completed = None;
            inner.expired_generation = None;
            inner.generation
        };
        let mut poll_token_bytes = [0u8; 32];
        rand::RngCore::fill_bytes(&mut rand::rng(), &mut poll_token_bytes);
        let poll_token = hex_lower(&poll_token_bytes);
        let init_url = format!("{}/oauth/cli/init", api_base());
        eprintln!("[zcode-oauth] init provider={provider}");
        let response = self
            .http
            .post(&init_url)
            .bearer_auth(&poll_token)
            .header("Content-Type", "application/json")
            .header("X-ZCode-App-Version", app_version())
            .json(&json!({"provider": provider}))
            .send()
            .await
            .map_err(|error| format!("OAuth 初始化请求失败：{error}"))?;
        let status = response.status();
        let text = response.text().await.unwrap_or_default();
        if !status.is_success() {
            return Err(format!(
                "OAuth 初始化失败：HTTP {} {}",
                status.as_u16(),
                truncate(&text, 200)
            ));
        }
        let envelope: J =
            serde_json::from_str(&text).map_err(|_| "OAuth 初始化响应无效".to_string())?;
        let code = envelope.get("code").and_then(J::as_i64).unwrap_or(-1);
        if code != 0 {
            return Err(envelope
                .get("msg")
                .and_then(J::as_str)
                .filter(|msg| !msg.trim().is_empty())
                .unwrap_or("OAuth 初始化响应无效")
                .to_string());
        }
        let data = envelope
            .get("data")
            .and_then(J::as_object)
            .ok_or_else(|| "OAuth 初始化响应无效".to_string())?;
        let flow_id = data
            .get("flow_id")
            .and_then(J::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .ok_or_else(|| "OAuth 初始化响应无效".to_string())?
            .to_string();
        let authorize_raw = data
            .get("authorize_url")
            .and_then(J::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .ok_or_else(|| "OAuth 初始化响应无效".to_string())?
            .to_string();
        let expires_at = data.get("expires_at").and_then(J::as_f64).unwrap_or(0.0);
        let poll_interval = data
            .get("poll_interval_sec")
            .and_then(J::as_f64)
            .unwrap_or(0.0);
        let server_time = data.get("server_time").and_then(J::as_f64);
        if expires_at <= 0.0 || poll_interval <= 0.0 {
            return Err("OAuth 初始化响应无效".to_string());
        }
        let expires_at_ms = (expires_at * 1000.0) as u64;
        let remaining_ms = match server_time {
            Some(server_time) => (expires_at - server_time) * 1000.0,
            None => expires_at_ms as f64 - now_ms() as f64,
        };
        let interval_ms = (poll_interval * 1000.0) as u64;
        if remaining_ms <= 0.0 || interval_ms < 1_000 || interval_ms as f64 >= remaining_ms {
            return Err("OAuth 初始化响应无效".to_string());
        }
        // Convert the server's remaining lifetime to a local instant. `checked_add` keeps an
        // absurd `expires_at` from panicking and falls back to the documented 5-minute window.
        let deadline = Instant::now()
            .checked_add(Duration::from_millis(remaining_ms.max(1.0) as u64))
            .unwrap_or_else(|| Instant::now() + Duration::from_millis(OAUTH_TIMEOUT_MS));
        let mut authorize_url =
            Url::parse(&authorize_raw).map_err(|_| "OAuth 初始化响应无效".to_string())?;
        if authorize_url.scheme() != "https" {
            return Err("OAuth 初始化响应无效".to_string());
        }
        let redirect_uri = desktop_redirect_uri();
        match provider {
            "bigmodel" => {
                set_query_param(&mut authorize_url, "redirect", &redirect_uri);
            }
            "zai" | "zai_cn" => {
                let mut redirect =
                    Url::parse(&redirect_uri).map_err(|_| "OAuth 初始化响应无效".to_string())?;
                if provider == "zai_cn" {
                    set_query_param(&mut redirect, "provider", "zai_cn");
                }
                set_query_param(&mut authorize_url, "redirect_uri", redirect.as_str());
            }
            _ => {}
        }
        let state = authorize_url
            .query_pairs()
            .find(|(key, _)| key == "state")
            .map(|(_, value)| value.trim().to_string())
            .filter(|value| !value.is_empty())
            .ok_or_else(|| "OAuth 初始化响应无效".to_string())?;
        {
            let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
            if inner.generation != generation {
                return Err("OAuth flow 已被新的登录请求替换".to_string());
            }
            inner.pending = Some(PendingFlow {
                provider: provider.to_string(),
                state: state.clone(),
                poll_token,
                poll_url: format!(
                    "{}/oauth/cli/poll/{}",
                    api_base(),
                    percent_encoding::utf8_percent_encode(&flow_id, PATH_SEGMENT)
                ),
                interval: Duration::from_millis(interval_ms),
                next_poll: Instant::now(),
                deadline,
                generation,
                redirect_uri: redirect_uri.clone(),
                completing: false,
            });
        }
        eprintln!(
            "[zcode-oauth] flow started provider={provider} state={}",
            truncate(&state, 8)
        );
        let _ = cfg;
        Ok(json!({
            "provider": provider,
            "authorizeUrl": authorize_url.to_string(),
            "state": state,
        }))
    }

    pub async fn poll_pending(&self) -> Result<J, String> {
        let pending = {
            let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
            let Some(mut pending) = inner.pending.clone() else {
                if inner.expired_generation == Some(inner.generation) {
                    return Err("OAuth flow 已过期".to_string());
                }
                return Ok(J::Null);
            };
            let now = Instant::now();
            if now >= pending.deadline {
                // The server keeps answering `pending` past the flow lifetime; stop here so
                // the renderer sees a terminal error instead of polling forever.
                if inner.pending.as_ref().map(|p| p.generation) == Some(pending.generation) {
                    inner.pending = None;
                }
                inner.expired_generation = Some(pending.generation);
                return Err("OAuth flow 已过期".to_string());
            }
            if now < pending.next_poll {
                return Ok(J::Null);
            }
            pending.next_poll = now + pending.interval;
            if let Some(current) = inner.pending.as_mut() {
                // A stale polling loop must not rewrite the schedule of a newer flow.
                if current.generation == pending.generation {
                    current.next_poll = pending.next_poll;
                }
            }
            pending
        };
        let response = self
            .http
            .get(&pending.poll_url)
            .bearer_auth(&pending.poll_token)
            .header("X-ZCode-App-Version", app_version())
            .send()
            .await;
        let response = match response {
            Ok(response) => response,
            Err(error) => {
                eprintln!("[zcode-oauth] poll retry: {error}");
                return Ok(J::Null);
            }
        };
        let status = response.status();
        let text = response.text().await.unwrap_or_default();
        if !self.generation_is_current(pending.generation) {
            // Discard the response instead of reporting an error: a newer login has taken
            // over this slot, so the old polling loop must go quiet.
            return Ok(J::Null);
        }
        if status.as_u16() >= 400
            && status.as_u16() < 500
            && status.as_u16() != 408
            && status.as_u16() != 429
        {
            if !self.clear_pending_unless_claimed(pending.generation) {
                // Another completer owns the flow and may still finish it. A non-owner must
                // not tear down a flow its claim owner can complete; the owner reports the
                // terminal result (or clears the flow on its own terminal failure).
                return Ok(J::Null);
            }
            let message = serde_json::from_str::<J>(&text)
                .ok()
                .and_then(|value| value.get("msg").and_then(J::as_str).map(str::to_string))
                .filter(|msg| !msg.trim().is_empty())
                .unwrap_or_else(|| format!("OAuth flow 查询失败：HTTP {}", status.as_u16()));
            return Err(message);
        }
        if !status.is_success() {
            // Network/5xx errors are retryable; the server-side flow stays alive.
            return Ok(J::Null);
        }
        let envelope: J = match serde_json::from_str(&text) {
            Ok(value) => value,
            Err(_) => return Ok(J::Null),
        };
        let code = envelope.get("code").and_then(J::as_i64).unwrap_or(-1);
        if code != 0 {
            if !self.clear_pending_unless_claimed(pending.generation) {
                return Ok(J::Null);
            }
            if code == 3004 {
                return Err("OAuth flow 已过期，请重新登录".to_string());
            }
            return Err(envelope
                .get("msg")
                .and_then(J::as_str)
                .filter(|msg| !msg.trim().is_empty())
                .unwrap_or("OAuth flow 查询失败")
                .to_string());
        }
        let data = envelope.get("data").cloned().unwrap_or(J::Null);
        let status_text = data.get("status").and_then(J::as_str).unwrap_or("");
        if status_text == "pending" {
            return Ok(J::Null);
        }
        if status_text == "failed" {
            if !self.clear_pending_unless_claimed(pending.generation) {
                return Ok(J::Null);
            }
            return Err("OAuth flow 授权失败".to_string());
        }
        if status_text != "ready" {
            if !self.clear_pending_unless_claimed(pending.generation) {
                return Ok(J::Null);
            }
            return Err("OAuth flow 查询响应无效".to_string());
        }
        let result = self
            .complete_session(&pending.provider, &data, pending.generation)
            .await;
        match result {
            Ok(Some(session)) => {
                self.finish_pending(&pending);
                Ok(session)
            }
            // The flow was replaced or canceled while the request was in flight.
            Ok(None) => Ok(J::Null),
            // A transient failure must not terminate the renderer's polling loop: report the
            // empty (still-pending) result so it polls again. The flow stays installed, and
            // the deadline check below/at the top of the next call still bounds the retries.
            Err(CompletionError::Retryable(error)) => {
                if self.expire_flow_if_due(pending.generation) {
                    return Err("OAuth flow 已过期".to_string());
                }
                eprintln!("[zcode-oauth] poll completion retry: {error}");
                Ok(J::Null)
            }
            // A terminal rejection ends the flow: `complete_session` already cleared it while
            // it still held the claim, so a waiting callback cannot exchange credentials for
            // it. Surface the error to stop the renderer's polling loop.
            Err(CompletionError::Terminal(error)) => Err(error),
        }
    }

    /// True only while `generation` is both the newest flow and still the installed pending one.
    fn generation_is_current(&self, generation: u64) -> bool {
        let inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        inner.generation == generation
            && inner.pending.as_ref().map(|pending| pending.generation) == Some(generation)
    }

    /// Why a claim attempt did not succeed. `Busy` is distinct from `Unavailable` on purpose:
    /// the flow still exists and another completer owns it, so a deep-link callback may wait
    /// for it instead of dropping its one-shot code.
    fn claim_completion(&self, generation: u64) -> ClaimAttempt {
        let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        if inner.generation != generation {
            return ClaimAttempt::Unavailable;
        }
        match inner.pending.as_mut() {
            Some(pending) if pending.generation == generation && !pending.completing => {
                pending.completing = true;
                ClaimAttempt::Claimed
            }
            Some(pending) if pending.generation == generation => ClaimAttempt::Busy {
                deadline: pending.deadline,
            },
            _ => ClaimAttempt::Unavailable,
        }
    }

    /// Become the single completer allowed to run the network phase for `generation`.
    ///
    /// Called before any request so two overlapping completers cannot both POST the business
    /// login. Returns `false` when another completer already owns the flow, or when the flow
    /// was replaced/consumed, in which case the caller must report `Ok(None)` without touching
    /// the network or the store.
    fn try_claim_completion(&self, generation: u64) -> bool {
        matches!(self.claim_completion(generation), ClaimAttempt::Claimed)
    }

    /// Take the claim for a deep-link callback, waiting (bounded by the flow deadline and
    /// [`CALLBACK_CLAIM_WAIT_MS`]) while another completer (a poll or a second deep link) owns
    /// the flow.
    ///
    /// A deep link is one-shot: the renderer does not retry `handleCallback`, so returning
    /// `Ok(None)` just because a poll was inside `complete_session_claimed` would discard an
    /// already-authorized login. If the owner succeeds the flow is consumed and this callback
    /// legitimately becomes a no-op; if the owner fails it releases the claim and this callback
    /// finishes with its own data. The claim is taken *before* the token exchange, so the
    /// one-time `code` is still consumed by exactly one callback. `Unavailable` is only treated
    /// as a no-op when the flow was consumed successfully; a flow cleared/expired without a
    /// session returns a retryable error so the caller does not discard its code silently.
    async fn acquire_callback_claim(
        &self,
        generation: u64,
    ) -> Result<Option<CompletionClaim<'_>>, String> {
        let wait_cap = Instant::now() + Duration::from_millis(CALLBACK_CLAIM_WAIT_MS);
        loop {
            match self.claim_completion(generation) {
                ClaimAttempt::Claimed => {
                    return Ok(Some(CompletionClaim {
                        state: self,
                        generation,
                    }))
                }
                ClaimAttempt::Unavailable => {
                    // `Unavailable` covers both "already consumed successfully" and "cleared
                    // or expired without a success". Only the former makes the callback
                    // redundant: in the latter case the callback may still hold a valid
                    // one-time code (e.g. a poll's terminal failure was a local store write
                    // error), so it must not be silently recorded as an ignored callback.
                    let inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
                    if inner.generation != generation {
                        // A newer login replaced the flow this callback was for.
                        return Ok(None);
                    }
                    if inner
                        .completed
                        .as_ref()
                        .map(|completed| completed.generation)
                        == Some(generation)
                    {
                        // The flow was consumed successfully by another completer.
                        return Ok(None);
                    }
                    return Err("OAuth flow 状态已变化，请重新登录".to_string());
                }
                ClaimAttempt::Busy { deadline } => {
                    let now = Instant::now();
                    if now >= deadline {
                        self.expire_flow_if_due(generation);
                        return Err("OAuth flow 已过期".to_string());
                    }
                    if now >= wait_cap {
                        // Do not silently drop the callback, but do not hang either. The flow
                        // is left untouched so polling can still finish it, and the renderer
                        // surfaces a retryable login failure instead of claiming success.
                        return Err("OAuth flow 正在完成中，请稍后重试".to_string());
                    }
                    #[cfg(test)]
                    self.signal_callback_busy();
                    tokio::time::sleep(Duration::from_millis(50)).await;
                }
            }
        }
    }

    /// Test-only: register a sender notified whenever a callback observes a busy claim and
    /// starts waiting. Lets tests synchronise on that point instead of sleeping.
    #[cfg(test)]
    fn watch_callback_busy(&self, sender: std::sync::mpsc::Sender<()>) {
        *self.callback_busy.lock().unwrap_or_else(|p| p.into_inner()) = Some(sender);
    }

    #[cfg(test)]
    fn signal_callback_busy(&self) {
        let guard = self.callback_busy.lock().unwrap_or_else(|p| p.into_inner());
        if let Some(sender) = guard.as_ref() {
            let _ = sender.send(());
        }
    }

    /// Expire the flow if `generation` is still installed and its deadline has passed.
    ///
    /// Returns `true` when this call expired it. Used by callbacks, which do not otherwise
    /// consult [`PendingFlow::deadline`] the way polling does.
    fn expire_flow_if_due(&self, generation: u64) -> bool {
        let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        if inner.generation != generation {
            return false;
        }
        let due = inner
            .pending
            .as_ref()
            .map(|pending| pending.generation == generation && Instant::now() >= pending.deadline)
            .unwrap_or(false);
        if !due {
            return false;
        }
        inner.pending = None;
        inner.expired_generation = Some(generation);
        true
    }

    /// Release a claim without consuming the flow. A flow that was already consumed (success)
    /// or replaced must not be touched: its owner's `pending`/`completed` state is final.
    fn release_completion_claim(&self, generation: u64) {
        let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        if inner.generation != generation {
            return;
        }
        match inner.pending.as_mut() {
            Some(pending) if pending.generation == generation => pending.completing = false,
            _ => {}
        }
    }

    /// Idempotent cleanup after completion. `complete_session`'s final gate already consumes
    /// the flow (clears `pending` and writes `completed`) in the same critical section as
    /// `update_many`, so on the normal path this is a no-op. It still clears a flow that is
    /// somehow pending — and a stale completion must not clear the newer flow's pending entry
    /// nor replace its duplicate-callback record.
    fn finish_pending(&self, pending: &PendingFlow) {
        let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        if inner.generation != pending.generation
            || inner.pending.as_ref().map(|current| current.generation) != Some(pending.generation)
        {
            return;
        }
        inner.pending = None;
        inner.completed = Some(CompletedFlow {
            state: pending.state.clone(),
            provider: pending.provider.clone(),
            generation: pending.generation,
            expires_at_ms: now_ms() + OAUTH_TIMEOUT_MS,
        });
    }

    fn clear_pending(&self, generation: u64) {
        let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        // A generation that already completed successfully is final: marking it expired would
        // make later polls report a terminal error even though the login was persisted. This
        // also keeps a racing terminal poll from discarding another completer's success.
        if inner.pending.is_none()
            && inner
                .completed
                .as_ref()
                .map(|completed| completed.generation)
                == Some(generation)
        {
            return;
        }
        if inner.pending.as_ref().map(|p| p.generation) == Some(generation) {
            inner.pending = None;
        }
        inner.expired_generation = Some(generation);
    }

    /// Clear a flow in response to a terminal server answer, unless another completer owns it.
    ///
    /// A poll that is not the claim owner must not tear a flow down while a callback is in its
    /// network phase: the callback may have already exchanged the one-time code and would then
    /// discard the resulting session at `generation_is_current`. The check and the clear happen
    /// under one lock so a claim cannot be taken in between. Returns `true` when the caller
    /// cleared the flow and should report the terminal error; `false` when the flow was
    /// consumed/replaced or is owned by another completer, and the caller must return
    /// `Ok(J::Null)` instead.
    fn clear_pending_unless_claimed(&self, generation: u64) -> bool {
        let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        if inner.generation != generation {
            return false;
        }
        // A deep-link callback is mid-flight (it may still be parsing the code or waiting for
        // the claim). Let it report the outcome instead of tearing the flow down underneath it.
        if inner.callbacks > 0 {
            return false;
        }
        let pending = inner
            .pending
            .as_ref()
            .filter(|pending| pending.generation == generation);
        if pending.map(|pending| pending.completing).unwrap_or(false) {
            return false;
        }
        if inner.pending.is_none()
            && inner
                .completed
                .as_ref()
                .map(|completed| completed.generation)
                == Some(generation)
        {
            return false;
        }
        if inner.pending.as_ref().map(|p| p.generation) == Some(generation) {
            inner.pending = None;
        }
        inner.expired_generation = Some(generation);
        true
    }

    pub fn cancel_pending(&self) -> Result<(), String> {
        let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        if let Some(pending) = inner.pending.take() {
            inner.expired_generation = Some(pending.generation);
        }
        Ok(())
    }

    pub async fn handle_callback(&self, url: &str) -> Result<J, String> {
        let parsed = Url::parse(url).map_err(|_| "OAuth 回调 URL 无效".to_string())?;
        {
            let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
            inner.callbacks += 1;
        }
        let _callback_guard = CallbackGuard { state: self };
        let params: Map<String, J> = parsed
            .query_pairs()
            .map(|(key, value)| (key.to_string(), J::String(value.to_string())))
            .collect();
        let state = params
            .get("state")
            .and_then(J::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .map(str::to_string);
        let attribution = login_attribution(&params);
        let code = params
            .get("code")
            .or_else(|| params.get("authCode"))
            .and_then(J::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .map(str::to_string);
        let Some(state) = state else {
            return Err("OAuth state 不匹配或已过期".to_string());
        };

        let (pending, completed) = {
            let inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
            (inner.pending.clone(), inner.completed.clone())
        };
        let Some(pending) = pending else {
            if let Some(completed) = completed {
                if completed.state == state
                    && completed.generation
                        == self
                            .inner
                            .lock()
                            .unwrap_or_else(|p| p.into_inner())
                            .generation
                    && now_ms() < completed.expires_at_ms
                {
                    if let Some(attribution) = attribution {
                        self.save_attribution(&attribution)?;
                    }
                    return Ok(json!({"kind": "duplicate", "provider": completed.provider}));
                }
            }
            return Err("OAuth state 不匹配或已过期".to_string());
        };
        if pending.state != state {
            return Err("OAuth state 不匹配或已过期".to_string());
        }
        // A deep link can arrive long after the flow's server-advertised lifetime. Polling
        // checks this before every request; the callback must too, otherwise a stale link
        // would still exchange a one-time code and persist credentials for an expired flow.
        if self.expire_flow_if_due(pending.generation) {
            return Err("OAuth flow 已过期".to_string());
        }
        if attribution.is_some() && code.is_none() {
            let attribution = attribution.unwrap_or(J::Null);
            self.save_attribution(&attribution)?;
            return Ok(json!({
                "kind": "attribution",
                "provider": pending.provider,
                "attribution": attribution,
            }));
        }
        if pending.provider == "zai_cn" {
            // The browser callback carries only attribution for CN flows; the same flow's
            // polling submits the code, so never race the one-time code here.
            return Ok(J::Null);
        }
        let Some(code) = code else {
            return Err("OAuth 回调缺少 code".to_string());
        };
        let cfg =
            provider_cfg(&pending.provider).ok_or_else(|| "OAuth provider 不存在".to_string())?;
        let token_url = provider_token_url(&cfg);
        let body = json!({
            "provider": pending.provider,
            "code": code,
            "redirect_uri": pending.redirect_uri,
            "state": pending.state,
        });
        // Claim the flow *before* the one-time code is exchanged. This is what makes the
        // callback safe to wait for a busy poll: only the claim owner can exchange the code,
        // so two deep links cannot consume it twice, and a poll that loses the race simply
        // retries on its next tick (its completion path returns `Ok(None)`).
        let Some(_claim) = self.acquire_callback_claim(pending.generation).await? else {
            // Another completer consumed the flow (or a newer login replaced it) while this
            // callback waited. The callback is genuinely redundant now.
            return Ok(J::Null);
        };
        if self.expire_flow_if_due(pending.generation) {
            return Ok(J::Null);
        }
        let response = match self
            .http
            .post(&token_url)
            .header("Content-Type", "application/json")
            .header("X-ZCode-App-Version", app_version())
            .json(&body)
            .send()
            .await
        {
            Ok(response) => response,
            // A transport failure (timeout/reset) is retryable: the flow stays installed so
            // polling can still finish it from the server's `ready` state. Reporting an error
            // here would make the one-shot deep link fail even though the login may be valid.
            Err(error) => {
                eprintln!("[zcode-oauth] callback token exchange retry: {error}");
                return Ok(J::Null);
            }
        };
        let status = response.status();
        let text = response.text().await.unwrap_or_default();
        if !self.generation_is_current(pending.generation) {
            // A newer login replaced this flow while the token exchange was in flight.
            return Ok(J::Null);
        }
        // The exchange may have outlived the flow's deadline: do not persist a session for an
        // expired flow.
        if self.expire_flow_if_due(pending.generation) {
            return Ok(J::Null);
        }
        if !status.is_success() {
            let code = status.as_u16();
            if code >= 500 || code == 408 || code == 429 {
                // Match the polling path: a transient server failure keeps the flow installed
                // so the next poll can still finish it from the server's `ready` state.
                eprintln!("[zcode-oauth] callback token exchange retry: HTTP {code}");
                return Ok(J::Null);
            }
            self.clear_pending(pending.generation);
            return Err(format!(
                "Token 交换失败：HTTP {code} {}",
                truncate(&text, 200)
            ));
        }
        let envelope: J = match serde_json::from_str(&text) {
            Ok(value) => value,
            Err(_) => {
                self.clear_pending(pending.generation);
                return Err("Token 交换响应无效".to_string());
            }
        };
        if envelope.get("code").and_then(J::as_i64).unwrap_or(-1) != 0 {
            let message = envelope
                .get("msg")
                .and_then(J::as_str)
                .filter(|msg| !msg.trim().is_empty())
                .unwrap_or("Token 交换失败")
                .to_string();
            self.clear_pending(pending.generation);
            return Err(message);
        }
        let data = envelope.get("data").cloned().unwrap_or(J::Null);
        match self
            .complete_session_claimed(&pending.provider, &data, pending.generation)
            .await
        {
            Ok(Some(session)) => {
                self.finish_pending(&pending);
                Ok(session)
            }
            // The flow was replaced or canceled while the token was being exchanged.
            Ok(None) => Ok(J::Null),
            Err(CompletionError::Terminal(error)) => {
                // A terminal failure ends the flow. Clear it while this callback still owns
                // the claim; otherwise the guard would release the claim, the flow would stay
                // pending, and later polls would re-run the business login until the deadline.
                self.clear_pending(pending.generation);
                Err(error)
            }
            Err(CompletionError::Retryable(error)) => {
                // A transient failure (5xx/408/429/transport) must not make the one-shot deep
                // link report an error and discard the credentials it already exchanged. Keep
                // the flow installed so the polling loop can still finish it with `ready`.
                eprintln!("[zcode-oauth] callback completion retry: {error}");
                Ok(J::Null)
            }
        }
    }

    /// Persist a completed polling (`ready`) or legacy token-exchange payload. Returns `None`
    /// when `expected_generation` is no longer the current flow or another completer already
    /// owns it; in both cases nothing is written to the credential store.
    #[cfg(test)]
    async fn complete_with_ready(
        &self,
        provider: &str,
        ready: &J,
        expected_generation: u64,
    ) -> Result<Option<J>, String> {
        self.complete_session(provider, ready, expected_generation)
            .await
            .map_err(CompletionError::into_message)
    }

    /// Claim the flow before doing any network work and hold the claim for the rest of the
    /// completion. A second completer observes the claim and returns `Ok(None)` without
    /// requesting the business token again. On failure or cancellation the [`CompletionClaim`]
    /// guard releases the claim (leaving the flow retryable); success consumes the flow inside
    /// the final gate, after which releasing is a no-op.
    async fn complete_session(
        &self,
        provider: &str,
        payload: &J,
        expected_generation: u64,
    ) -> Result<Option<J>, CompletionError> {
        if !self.try_claim_completion(expected_generation) {
            return Ok(None);
        }
        let _claim = CompletionClaim {
            state: self,
            generation: expected_generation,
        };
        match self
            .complete_session_claimed(provider, payload, expected_generation)
            .await
        {
            Ok(result) => Ok(result),
            Err(error @ CompletionError::Terminal(_)) => {
                // Clear the flow while the claim is still held: a waiting callback must not
                // wake up and start a token exchange for a flow the server already rejected.
                self.clear_pending(expected_generation);
                Err(error)
            }
            // Retryable failures leave the flow installed; the claim is released by `_claim`'s
            // `Drop` so a later poll (or the callback waiting for it) can try again.
            Err(error) => Err(error),
        }
    }

    async fn complete_session_claimed(
        &self,
        provider: &str,
        payload: &J,
        expected_generation: u64,
    ) -> Result<Option<J>, CompletionError> {
        let cfg = provider_cfg(provider)
            .ok_or_else(|| CompletionError::Terminal("OAuth provider 不存在".to_string()))?;
        let scoped = |name: &str| -> Option<String> {
            payload
                .get(name)
                .and_then(|value| {
                    value
                        .get("access_token")
                        .or_else(|| value.get("accessToken"))
                        .and_then(J::as_str)
                })
                .map(|value| value.trim().to_string())
                .filter(|value| !value.is_empty())
        };
        let mut access_token = if matches!(provider, "zai" | "zai_cn") {
            scoped("zai")
        } else {
            scoped("bigmodel")
        };
        if access_token.is_none() {
            access_token = payload
                .get("access_token")
                .and_then(J::as_str)
                .map(|value| value.trim().to_string())
                .filter(|value| !value.is_empty());
        }
        let access_token = access_token.ok_or_else(|| {
            CompletionError::Terminal("Token 交换失败：响应缺少 access_token".to_string())
        })?;
        let zcode_jwt = payload
            .get("token")
            .and_then(J::as_str)
            .map(|value| value.trim().to_string())
            .filter(|value| !value.is_empty())
            .ok_or_else(|| {
                CompletionError::Terminal("Token 交换失败：响应缺少 data.token".to_string())
            })?;
        let user = payload
            .get("user")
            .filter(|value| value.is_object())
            .cloned()
            .ok_or_else(|| {
                CompletionError::Terminal("Token 交换失败：响应缺少 data.user".to_string())
            })?;
        let user_id = user
            .get("user_id")
            .or_else(|| user.get("userId"))
            .and_then(J::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .ok_or_else(|| {
                CompletionError::Terminal("Token 交换失败：响应缺少 data.user.user_id".to_string())
            })?
            .to_string();
        let username = user
            .get("name")
            .or_else(|| user.get("email"))
            .and_then(J::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .unwrap_or(&user_id)
            .to_string();
        let avatar = user
            .get("avatar")
            .and_then(J::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .map(str::to_string);
        let refresh_token = if provider == "bigmodel" {
            payload
                .get("bigmodel")
                .and_then(|value| {
                    value
                        .get("refresh_token")
                        .or_else(|| value.get("refreshToken"))
                        .and_then(J::as_str)
                })
                .map(|value| value.trim().to_string())
                .filter(|value| !value.is_empty())
        } else {
            None
        };
        let linked = if matches!(provider, "zai" | "zai_cn") {
            payload
                .get("bigmodel")
                .filter(|value| value.is_object())
                .and_then(|value| {
                    let customer = value
                        .get("customer_id")
                        .or_else(|| value.get("customerId"))
                        .and_then(J::as_str)
                        .map(str::trim)
                        .filter(|text| !text.is_empty())?;
                    let token = value
                        .get("access_token")
                        .or_else(|| value.get("accessToken"))
                        .and_then(J::as_str)
                        .map(str::trim)
                        .filter(|text| !text.is_empty())?;
                    Some(json!({"customerId": customer, "accessToken": token}))
                })
        } else {
            None
        };
        // Z.AI persists the business token (`/api/auth/z/login`), not the OAuth token.
        let persisted_access = if provider == "zai" {
            match self.exchange_business_token(&cfg, &access_token).await {
                Ok(token) => token,
                Err(error) => {
                    // The window between the token exchange and this second request is exactly
                    // where a newer login can take over; do not surface that as a failure.
                    if !self.generation_is_current(expected_generation) {
                        return Ok(None);
                    }
                    return Err(error);
                }
            }
        } else {
            access_token
        };
        let profile = if matches!(provider, "zai" | "zai_cn") {
            user.clone()
        } else {
            let mut profile = Map::new();
            profile.insert("id".into(), J::String(user_id.clone()));
            profile.insert("username".into(), J::String(username.clone()));
            profile.insert("displayName".into(), J::String(username.clone()));
            if let Some(avatar) = &avatar {
                profile.insert("avatarUrl".into(), J::String(avatar.clone()));
            }
            J::Object(profile)
        };
        let provider_id = provider.to_string();
        let mut updates: Vec<(String, Option<String>)> = vec![
            ("oauth:active_provider".into(), Some(provider_id.clone())),
            (
                format!("oauth:{provider_id}:access_token"),
                Some(persisted_access),
            ),
            (
                format!("oauth:{provider_id}:refresh_token"),
                refresh_token.clone(),
            ),
            (
                format!("oauth:{provider_id}:user_info"),
                Some(profile.to_string()),
            ),
            ("zcodejwttoken".into(), Some(zcode_jwt)),
            (
                "oauth:session_revision".into(),
                Some(uuid::Uuid::new_v4().to_string()),
            ),
            (
                "oauth:linked_bigmodel".into(),
                linked.as_ref().map(|value| value.to_string()),
            ),
        ];
        // A different provider login clears the previously active provider's tokens.
        for other in ["bigmodel", "zai", "zai_cn"] {
            if other != provider_id {
                updates.push((format!("oauth:{other}:access_token"), None));
                updates.push((format!("oauth:{other}:refresh_token"), None));
                updates.push((format!("oauth:{other}:user_info"), None));
            }
        }
        // Final gate: the flow can be replaced or canceled while any of the network requests
        // above were in flight. Re-check while holding the inner lock, write the store, and
        // consume the flow in the same critical section. Two completers can arrive for the
        // same generation (two in-flight polls, or a poll racing the deep-link callback):
        // whoever gets here first consumes `pending`, so the second one fails this gate and
        // returns `Ok(None)` instead of running `update_many` again.
        let mut inner = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        if inner.generation != expected_generation
            || inner.pending.as_ref().map(|pending| pending.generation) != Some(expected_generation)
        {
            return Ok(None);
        }
        if inner
            .pending
            .as_ref()
            .map(|pending| Instant::now() >= pending.deadline)
            .unwrap_or(false)
        {
            // The flow outlived its deadline while the completion was in flight (e.g. a slow
            // business-login request). Never persist credentials past the advertised lifetime;
            // the next poll reports the terminal expiry.
            inner.pending = None;
            inner.expired_generation = Some(expected_generation);
            return Ok(None);
        }
        let completed = inner.pending.as_ref().map(|pending| CompletedFlow {
            state: pending.state.clone(),
            provider: pending.provider.clone(),
            generation: pending.generation,
            expires_at_ms: now_ms() + OAUTH_TIMEOUT_MS,
        });
        self.store
            .update_many(&updates)
            .map_err(|error| CompletionError::Terminal(error.to_string()))?;
        inner.pending = None;
        inner.completed = completed;
        drop(inner);
        let mut user_info = Map::new();
        user_info.insert("id".into(), J::String(user_id));
        user_info.insert("username".into(), J::String(username.clone()));
        user_info.insert("displayName".into(), J::String(username));
        if let Some(avatar) = avatar {
            user_info.insert("avatarUrl".into(), J::String(avatar));
        }
        Ok(Some(json!({
            "kind": "session",
            "provider": provider,
            "userInfo": J::Object(user_info),
        })))
    }

    async fn exchange_business_token(
        &self,
        cfg: &ProviderCfg,
        oauth_access_token: &str,
    ) -> Result<String, CompletionError> {
        let url = business_login_url(cfg);
        let response = self
            .http
            .post(&url)
            .header("Content-Type", "application/json")
            .header("X-ZCode-App-Version", app_version())
            .json(&json!({"token": oauth_access_token}))
            .send()
            .await
            .map_err(|_| CompletionError::Retryable("zai_oauth_required".to_string()))?;
        let status = response.status();
        let text = response
            .text()
            .await
            .map_err(|_| CompletionError::Retryable("zai_oauth_required".to_string()))?;
        if !status.is_success() {
            // 5xx / 408 / 429 are transient: the server may accept the same token on retry.
            // Any other status is an explicit rejection of this token.
            let retryable =
                status.is_server_error() || status.as_u16() == 408 || status.as_u16() == 429;
            let error = if retryable {
                CompletionError::Retryable("zai_oauth_required".to_string())
            } else {
                CompletionError::Terminal("zai_oauth_required".to_string())
            };
            return Err(error);
        }
        let payload: J = serde_json::from_str(&text)
            .map_err(|_| CompletionError::Terminal("zai_oauth_required".to_string()))?;
        let success = payload.get("success").and_then(J::as_bool);
        let code = payload.get("code").and_then(J::as_i64);
        if success == Some(false) || matches!(code, Some(value) if value != 0 && value != 200) {
            return Err(CompletionError::Terminal("zai_oauth_required".to_string()));
        }
        payload
            .get("data")
            .and_then(|data| {
                data.get("access_token")
                    .or_else(|| data.get("accessToken"))
                    .and_then(J::as_str)
            })
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .map(str::to_string)
            .ok_or_else(|| CompletionError::Terminal("zai_oauth_required".to_string()))
    }

    fn save_attribution(&self, attribution: &J) -> Result<(), String> {
        self.store
            .update_many(&[(
                "oauth:login_attribution".into(),
                Some(attribution.to_string()),
            )])
            .map_err(|error| error.to_string())
    }

    pub fn logout(&self, provider: Option<&str>) -> Result<(), String> {
        let active = self
            .store
            .get("oauth:active_provider")
            .map_err(|e| e.to_string())?;
        let target = provider
            .map(str::to_string)
            .or_else(|| active.clone())
            .ok_or_else(|| "当前没有可用的登录 provider".to_string())?;
        if provider_cfg(&target).is_none() {
            return Err(format!("unknown OAuth provider: {target}"));
        }
        let mut updates: Vec<(String, Option<String>)> = vec![
            (format!("oauth:{target}:access_token"), None),
            (format!("oauth:{target}:refresh_token"), None),
            (format!("oauth:{target}:user_info"), None),
        ];
        if active.as_deref() == Some(target.as_str()) {
            updates.push(("oauth:active_provider".into(), None));
            updates.push(("zcodejwttoken".into(), None));
            updates.push(("oauth:linked_bigmodel".into(), None));
        }
        updates.push((
            "oauth:session_revision".into(),
            Some(uuid::Uuid::new_v4().to_string()),
        ));
        self.store
            .update_many(&updates)
            .map_err(|error| error.to_string())
    }

    pub fn logout_all(&self) -> Result<(), String> {
        let mut updates: Vec<(String, Option<String>)> = vec![
            ("oauth:active_provider".into(), None),
            ("zcodejwttoken".into(), None),
            ("oauth:linked_bigmodel".into(), None),
            (
                "oauth:session_revision".into(),
                Some(uuid::Uuid::new_v4().to_string()),
            ),
        ];
        for provider in ["bigmodel", "zai", "zai_cn"] {
            updates.push((format!("oauth:{provider}:access_token"), None));
            updates.push((format!("oauth:{provider}:refresh_token"), None));
            updates.push((format!("oauth:{provider}:user_info"), None));
        }
        self.store
            .update_many(&updates)
            .map_err(|error| error.to_string())
    }

    pub async fn refresh_token(&self, provider: Option<&str>) -> Result<(), String> {
        let active = self
            .store
            .get("oauth:active_provider")
            .map_err(|e| e.to_string())?
            .ok_or_else(|| "当前没有可用的登录 provider".to_string())?;
        let target = provider.unwrap_or(&active);
        if target != active {
            return Err("只能刷新当前 App 登录 provider，请重新登录".to_string());
        }
        if target != "bigmodel" {
            return Err("当前登录方式不支持 refresh token，请重新登录".to_string());
        }
        let cfg = provider_cfg(target).ok_or_else(|| "OAuth provider 不存在".to_string())?;
        let refresh = self
            .store
            .get(&format!("oauth:{target}:refresh_token"))
            .map_err(|e| e.to_string())?
            .ok_or_else(|| "当前账号缺少 refresh_token，请重新登录".to_string())?;
        let response = self
            .http
            .post(provider_token_url(&cfg))
            .header("Content-Type", "application/json")
            .json(&json!({
                "provider": "bigmodel",
                "grant_type": "refresh_token",
                "refresh_token": refresh,
            }))
            .send()
            .await
            .map_err(|error| format!("刷新 token 失败：{error}"))?;
        let status = response.status();
        let text = response.text().await.unwrap_or_default();
        if !status.is_success() {
            return Err(format!("刷新 token 失败：HTTP {}", status.as_u16()));
        }
        let payload: J =
            serde_json::from_str(&text).map_err(|_| "刷新 token 响应无效".to_string())?;
        if payload.get("code").and_then(J::as_i64).unwrap_or(-1) != 0 {
            return Err(payload
                .get("msg")
                .and_then(J::as_str)
                .unwrap_or("刷新 token 失败")
                .to_string());
        }
        let data = payload.get("data").cloned().unwrap_or(J::Null);
        let access = data
            .get("bigmodel")
            .and_then(|value| {
                value
                    .get("access_token")
                    .or_else(|| value.get("accessToken"))
            })
            .and_then(J::as_str)
            .or_else(|| data.get("access_token").and_then(J::as_str))
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .ok_or_else(|| "刷新 token 响应无效".to_string())?;
        let mut updates = vec![(
            format!("oauth:{target}:access_token"),
            Some(access.to_string()),
        )];
        if let Some(refresh) = data
            .get("bigmodel")
            .and_then(|value| {
                value
                    .get("refresh_token")
                    .or_else(|| value.get("refreshToken"))
                    .and_then(J::as_str)
            })
            .map(str::trim)
            .filter(|value| !value.is_empty())
        {
            updates.push((
                format!("oauth:{target}:refresh_token"),
                Some(refresh.to_string()),
            ));
        }
        if let Some(jwt) = data.get("token").and_then(J::as_str) {
            updates.push(("zcodejwttoken".into(), Some(jwt.to_string())));
        }
        self.store.update_many(&updates).map_err(|e| e.to_string())
    }
}

/// Replaces a query parameter in place (same semantics as JS `URLSearchParams.set`). The
/// authorize URL returned by `/oauth/cli/init` already carries its own `redirect_uri`; appending
/// a second one makes the authorize server pick the wrong callback and build `...&state` URLs.
fn set_query_param(url: &mut Url, key: &str, value: &str) {
    let pairs: Vec<(String, String)> = url
        .query_pairs()
        .filter(|(name, _)| name != key)
        .map(|(name, value)| (name.into_owned(), value.into_owned()))
        .collect();
    url.set_query(None);
    let mut query = url.query_pairs_mut();
    for (name, value) in pairs {
        query.append_pair(&name, &value);
    }
    query.append_pair(key, value);
}

fn desktop_redirect_uri() -> String {
    let base = env_trim("ZCODE_GUI_OAUTH_WEBSITE_ORIGIN")
        .unwrap_or_else(|| "https://zcode.z.ai".to_string());
    let mut url = Url::parse(&format!("{}/app/oauth/login", base.trim_end_matches('/')))
        .unwrap_or_else(|_| Url::parse("https://zcode.z.ai/app/oauth/login").unwrap());
    url.query_pairs_mut()
        .append_pair("redirect", "zcode://oauth/callback")
        .append_pair("app_version", &app_version());
    url.to_string()
}

fn login_attribution(params: &Map<String, J>) -> Option<J> {
    let mut attribution = Map::new();
    for key in ["channel_id", "utm_source", "utm_campaign"] {
        if let Some(value) = params
            .get(key)
            .and_then(J::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
        {
            attribution.insert(key.to_string(), J::String(value.to_string()));
        }
    }
    if attribution.is_empty() {
        None
    } else {
        Some(J::Object(attribution))
    }
}

fn profile_from_stored(provider: &str, raw: &str) -> Option<J> {
    let value: J = serde_json::from_str(raw).ok()?;
    if matches!(provider, "zai" | "zai_cn") {
        if let Some(user_id) = value
            .get("user_id")
            .or_else(|| value.get("userId"))
            .and_then(J::as_str)
            .map(str::trim)
            .filter(|text| !text.is_empty())
        {
            let username = value
                .get("name")
                .or_else(|| value.get("email"))
                .and_then(J::as_str)
                .map(str::trim)
                .filter(|text| !text.is_empty())
                .unwrap_or(user_id)
                .to_string();
            let mut profile = Map::new();
            profile.insert("id".into(), J::String(user_id.to_string()));
            profile.insert("username".into(), J::String(username.clone()));
            profile.insert("displayName".into(), J::String(username));
            if let Some(avatar) = value
                .get("avatar")
                .and_then(J::as_str)
                .map(str::trim)
                .filter(|text| !text.is_empty())
            {
                profile.insert("avatarUrl".into(), J::String(avatar.to_string()));
            }
            return Some(J::Object(profile));
        }
    }
    let id = value.get("id").and_then(J::as_str)?;
    let username = value.get("username").and_then(J::as_str).unwrap_or(id);
    let display_name = value
        .get("displayName")
        .and_then(J::as_str)
        .unwrap_or(username);
    let mut profile = Map::new();
    profile.insert("id".into(), J::String(id.to_string()));
    profile.insert("username".into(), J::String(username.to_string()));
    profile.insert("displayName".into(), J::String(display_name.to_string()));
    if let Some(avatar) = value
        .get("avatarUrl")
        .and_then(J::as_str)
        .map(str::trim)
        .filter(|text| !text.is_empty())
    {
        profile.insert("avatarUrl".into(), J::String(avatar.to_string()));
    }
    Some(J::Object(profile))
}

/// Local JWT expiry check (only reads `exp`, never verifies the signature; the server is the
/// authority). Mirrors `resolveJwtExpiration` from the official shared package.
fn jwt_expired(token: &str) -> bool {
    let Some(payload) = token.split('.').nth(1) else {
        return false;
    };
    let normalized = payload.replace('-', "+").replace('_', "/");
    let padded = format!(
        "{normalized:=<width$}",
        width = normalized.len().div_ceil(4) * 4
    );
    let Ok(decoded) = base64::engine::general_purpose::STANDARD.decode(padded) else {
        return false;
    };
    let Ok(value) = serde_json::from_slice::<J>(&decoded) else {
        return false;
    };
    let Some(exp) = value.get("exp").and_then(J::as_f64) else {
        return false;
    };
    if exp <= 0.0 {
        return false;
    }
    now_ms() + 30_000 >= (exp * 1000.0) as u64
}

fn truncate(value: &str, limit: usize) -> String {
    value.chars().take(limit).collect()
}

fn hex_lower(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        use std::fmt::Write as _;
        let _ = write!(out, "{byte:02x}");
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::engine::general_purpose::URL_SAFE_NO_PAD;
    use base64::Engine;
    use std::io::{Read, Write};
    use std::net::TcpListener;
    use std::sync::atomic::{AtomicU64, Ordering};
    use std::sync::{Arc, Mutex};

    static ENV_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn set_query_param_replaces_instead_of_appending() {
        let mut url = Url::parse(
            "https://zchat.z.ai/api/oauth/authorize?client_id=c&redirect_uri=cli&state=s",
        )
        .unwrap();
        set_query_param(
            &mut url,
            "redirect_uri",
            "https://zcode.z.ai/app/oauth/login",
        );
        let pairs: Vec<(String, String)> = url
            .query_pairs()
            .map(|(name, value)| (name.into_owned(), value.into_owned()))
            .collect();
        assert_eq!(
            pairs
                .iter()
                .filter(|(name, _)| name == "redirect_uri")
                .count(),
            1
        );
        assert_eq!(
            pairs
                .iter()
                .find(|(name, _)| name == "redirect_uri")
                .map(|(_, value)| value.as_str()),
            Some("https://zcode.z.ai/app/oauth/login")
        );
        assert!(pairs.iter().any(|(name, _)| name == "client_id"));
        assert!(pairs.iter().any(|(name, _)| name == "state"));
    }

    fn save_env() -> Vec<(&'static str, Option<std::ffi::OsString>)> {
        const KEYS: &[&str] = &[
            "ZCODE_GUI_OAUTH_API_BASE",
            "ZCODE_API_BASE",
            "ZAI_OAUTH_TOKEN_URL",
            "ZAI_BUSINESS_LOGIN_URL",
            "ZAI_OAUTH_AUTHORIZE_URL",
            "BIGMODEL_OAUTH_AUTHORIZE_URL",
            "ZCODE_GUI_OAUTH_APP_VERSION",
            "ZCODE_CREDENTIAL_SECRET",
            "ZCODE_CREDENTIAL_SECRET_FILE",
            "ZCODE_CREDENTIALS_FILE",
            "ZCODE_DATA_BASE_DIR",
        ];
        KEYS.iter()
            .map(|key| (*key, std::env::var_os(key)))
            .collect()
    }

    fn restore_env(saved: Vec<(&'static str, Option<std::ffi::OsString>)>) {
        for (key, value) in saved {
            match value {
                Some(value) => std::env::set_var(key, value),
                None => std::env::remove_var(key),
            }
        }
    }

    /// Serialize tests that mutate process-wide env vars, and always restore the previous
    /// values even when the test panics. A poisoned lock (an earlier test panicked while
    /// holding it) is recovered: its owner's [`EnvGuard`] has already restored the snapshot
    /// on unwind, so there is no inconsistent env state to protect against.
    struct EnvGuard {
        // Held for the whole test. `Drop::drop` restores the snapshot before this field is
        // released, so no other test can observe the temporary env.
        _lock: std::sync::MutexGuard<'static, ()>,
        saved: Vec<(&'static str, Option<std::ffi::OsString>)>,
    }

    impl EnvGuard {
        fn acquire() -> Self {
            let lock = ENV_LOCK
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            Self {
                _lock: lock,
                saved: save_env(),
            }
        }
    }

    impl Drop for EnvGuard {
        fn drop(&mut self) {
            restore_env(std::mem::take(&mut self.saved));
        }
    }

    /// Pin the credential store to the per-test temp home. `CredentialStore::resolve`
    /// prefers `ZCODE_CREDENTIALS_FILE` / `ZCODE_DATA_BASE_DIR` over the `home` fallback,
    /// so leaving an inherited value in place makes these tests read (and rewrite) the real
    /// `~/.zcode/v2/credentials.json` instead of their temp directory.
    fn isolate_credential_store() {
        std::env::remove_var("ZCODE_CREDENTIALS_FILE");
        std::env::remove_var("ZCODE_DATA_BASE_DIR");
    }

    /// Snapshot of the internal duplicate-callback record (`inner.completed`), if any.
    ///
    /// `handle_callback` only consults that record once `inner.pending` is `None`, so a late
    /// callback for a stale state is rejected by the pending/state check first. Asserting on
    /// the slot documents the invariant, but on its own it does not prove the stale paths are
    /// safe: they return before `finish_pending` runs, so a regression inside `finish_pending`
    /// is detected by the direct `finish_pending_*` tests below instead.
    fn completed_record(state: &OAuthState) -> Option<(String, u64)> {
        let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
        inner
            .completed
            .as_ref()
            .map(|completed| (completed.state.clone(), completed.generation))
    }

    fn temp_home(name: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "zcode-oauth-{name}-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        std::fs::create_dir_all(dir.join(".zcode").join("v2")).unwrap();
        std::fs::write(
            dir.join(".zcode").join("v2").join("credential-secret"),
            "0123456789abcdef0123456789abcdef",
        )
        .unwrap();
        dir
    }

    fn spawn_mock(handler: impl Fn(&str) -> String + Send + 'static) -> String {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                let Ok(mut stream) = stream else { break };
                let mut buffer = [0u8; 8192];
                let Ok(read) = stream.read(&mut buffer) else {
                    continue;
                };
                let request = String::from_utf8_lossy(&buffer[..read]).to_string();
                let line = request.lines().next().unwrap_or("");
                let path = line.split_whitespace().nth(1).unwrap_or("").to_string();
                let body = handler(&path);
                let response = format!(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                    body.len(),
                    body
                );
                let _ = stream.write_all(response.as_bytes());
            }
        });
        format!("http://{address}")
    }

    /// Like [`spawn_mock`], but handles each connection on its own thread so a handler can
    /// block one response (e.g. a slow poll) while another request (a new `init`) is served.
    fn spawn_mock_threaded(handler: impl Fn(&str) -> String + Send + Sync + 'static) -> String {
        spawn_mock_status_threaded(move |path: &str| (200, handler(path)))
    }

    /// [`spawn_mock_threaded`] with an explicit HTTP status, so tests can exercise transient
    /// (5xx) versus terminal (4xx / 200-with-rejection) completion failures.
    fn spawn_mock_status_threaded(
        handler: impl Fn(&str) -> (u16, String) + Send + Sync + 'static,
    ) -> String {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        let handler = std::sync::Arc::new(handler);
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                let Ok(mut stream) = stream else { break };
                let handler = std::sync::Arc::clone(&handler);
                std::thread::spawn(move || {
                    let mut buffer = [0u8; 8192];
                    let Ok(read) = stream.read(&mut buffer) else {
                        return;
                    };
                    let request = String::from_utf8_lossy(&buffer[..read]).to_string();
                    let line = request.lines().next().unwrap_or("");
                    let path = line.split_whitespace().nth(1).unwrap_or("").to_string();
                    let (status, body) = (*handler)(&path);
                    let response = format!(
                        "HTTP/1.1 {status} STATUS\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                        body.len(),
                        body
                    );
                    let _ = stream.write_all(response.as_bytes());
                });
            }
        });
        format!("http://{address}")
    }

    fn configure_mock_env(mock: &str) {
        isolate_credential_store();
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
        std::env::set_var("ZCODE_GUI_OAUTH_API_BASE", mock);
        std::env::set_var("ZAI_OAUTH_TOKEN_URL", format!("{mock}/oauth/token"));
        std::env::set_var("ZAI_BUSINESS_LOGIN_URL", format!("{mock}/api/auth/z/login"));
        std::env::set_var("ZCODE_GUI_OAUTH_APP_VERSION", "4.0.0");
    }

    /// Await a signal from a mock handler without blocking the async runtime thread.
    async fn wait_for_signal(receiver: std::sync::mpsc::Receiver<()>) {
        tokio::task::spawn_blocking(move || receiver.recv())
            .await
            .expect("mock signal task")
            .expect("mock signal");
    }

    fn setup() -> (OAuthState, std::path::PathBuf, String) {
        isolate_credential_store();
        let home = temp_home("flow");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
        let mock = spawn_mock(|path| {
            let now = now_ms() / 1000;
            if path.starts_with("/oauth/cli/init") {
                json!({
                    "code": 0,
                    "data": {
                        "flow_id": "flow-1",
                        "authorize_url": "https://example.invalid/authorize?state=state-1",
                        "expires_at": now + 300,
                        "server_time": now,
                        "poll_interval_sec": 1
                    }
                })
                .to_string()
            } else if path.starts_with("/oauth/cli/poll/flow-1") {
                json!({
                    "code": 0,
                    "data": {
                        "status": "ready",
                        "token": "jwt-token",
                        "user": {"user_id": "u1", "name": "Tester"},
                        "zai": {"access_token": "oauth-access"}
                    }
                })
                .to_string()
            } else if path.starts_with("/api/auth/z/login") {
                json!({"code": 200, "data": {"access_token": "business-access"}}).to_string()
            } else {
                json!({"code": -1, "msg": "not found"}).to_string()
            }
        });
        std::env::set_var("ZCODE_GUI_OAUTH_API_BASE", &mock);
        std::env::set_var("ZAI_BUSINESS_LOGIN_URL", format!("{mock}/api/auth/z/login"));
        std::env::set_var("ZCODE_GUI_OAUTH_APP_VERSION", "4.0.0");
        let store = CredentialStore::resolve(&home);
        (OAuthState::new(store), home, mock)
    }

    /// Regression: `CredentialStore::resolve` prefers `ZCODE_CREDENTIALS_FILE` /
    /// `ZCODE_DATA_BASE_DIR` over the `home` the tests pass in. An inherited value (CI, or a
    /// developer shell) used to point these tests at the real `~/.zcode/v2/credentials.json`,
    /// so one test's login/logout rewrote the user's credentials and failed the others.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn setup_ignores_inherited_credential_store_overrides() {
        let _env = EnvGuard::acquire();
        let decoy = temp_home("decoy");
        // Point the override at the decoy's own `.zcode/v2` so a regression would find the
        // sibling `credential-secret` and actually write there (the failure we assert on).
        let decoy_store = decoy.join(".zcode").join("v2").join("credentials.json");
        std::env::set_var("ZCODE_CREDENTIALS_FILE", &decoy_store);
        std::env::set_var("ZCODE_DATA_BASE_DIR", &decoy);
        let (state, home, _mock) = setup();

        // setup() must drop the inherited overrides so `resolve` falls back to its `home`.
        assert!(std::env::var_os("ZCODE_CREDENTIALS_FILE").is_none());
        assert!(std::env::var_os("ZCODE_DATA_BASE_DIR").is_none());

        state.start_oauth_with_polling("zai").await.unwrap();
        state.poll_pending().await.unwrap();

        assert!(home
            .join(".zcode")
            .join("v2")
            .join("credentials.json")
            .exists());
        assert!(!decoy_store.exists());

        let _ = std::fs::remove_dir_all(decoy);
        let _ = std::fs::remove_dir_all(home);
    }

    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn polling_flow_persists_and_restores_session() {
        let _env = EnvGuard::acquire();
        let (state, home, _mock) = setup();

        let started = state.start_oauth_with_polling("zai").await.unwrap();
        assert_eq!(started["state"], "state-1");
        let authorize = started["authorizeUrl"].as_str().unwrap();
        assert!(authorize.contains("redirect_uri="));
        assert!(started["provider"] == "zai");

        let session = state.poll_pending().await.unwrap();
        assert_eq!(session["kind"], "session");
        assert_eq!(session["provider"], "zai");
        assert_eq!(session["userInfo"]["id"], "u1");

        let store = CredentialStore::resolve(&home);
        assert_eq!(
            store.get("oauth:active_provider").unwrap().as_deref(),
            Some("zai")
        );
        assert_eq!(
            store.get("oauth:zai:access_token").unwrap().as_deref(),
            Some("business-access")
        );
        assert_eq!(
            store.get("zcodejwttoken").unwrap().as_deref(),
            Some("jwt-token")
        );

        let restored = state.restore_cached_session_state().unwrap();
        assert_eq!(restored["status"], "authenticated");
        assert_eq!(restored["userInfo"]["id"], "u1");
        assert_eq!(
            state.get_active_provider().unwrap(),
            J::String("zai".into())
        );
        let availability = state.get_account_availability().unwrap();
        assert_eq!(availability["loginProvider"], "zai");
        assert_eq!(availability["families"], json!(["zai"]));

        // A late deep link after polling success is reported as a duplicate.
        let duplicate = state
            .handle_callback("zcode://oauth/callback?state=state-1&utm_source=late")
            .await
            .unwrap();
        assert_eq!(duplicate["kind"], "duplicate");

        state.logout(None).unwrap();
        assert_eq!(
            state.restore_cached_session_state().unwrap()["status"],
            "signed-out"
        );
        assert_eq!(state.get_active_provider().unwrap(), J::Null);
        let _ = std::fs::remove_dir_all(home);
    }

    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn attribution_only_callback_keeps_flow_open() {
        let _env = EnvGuard::acquire();
        let (state, home, _mock) = setup();
        state.start_oauth_with_polling("zai").await.unwrap();
        let attribution = state
            .handle_callback("zcode://oauth/callback?state=state-1&utm_source=launch")
            .await
            .unwrap();
        assert_eq!(attribution["kind"], "attribution");
        assert_eq!(attribution["attribution"]["utm_source"], "launch");
        let store = CredentialStore::resolve(&home);
        assert!(store
            .get("oauth:login_attribution")
            .unwrap()
            .unwrap()
            .contains("launch"));
        // Polling still completes after the attribution hop.
        let session = state.poll_pending().await.unwrap();
        assert_eq!(session["kind"], "session");
        let _ = std::fs::remove_dir_all(home);
    }

    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn stale_poll_response_does_not_override_new_login() {
        let _env = EnvGuard::acquire();
        let (poll_seen_tx, poll_seen_rx) = std::sync::mpsc::channel::<()>();
        let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
        let release_rx = Mutex::new(release_rx);
        let init_count = AtomicU64::new(0);
        let mock = spawn_mock_threaded(move |path: &str| {
            let now = now_ms() / 1000;
            if path.starts_with("/oauth/cli/init") {
                let n = init_count.fetch_add(1, Ordering::SeqCst) + 1;
                json!({
                    "code": 0,
                    "data": {
                        "flow_id": format!("flow-{n}"),
                        "authorize_url": format!("https://example.invalid/authorize?state=state-{n}"),
                        "expires_at": now + 300,
                        "server_time": now,
                        "poll_interval_sec": 1
                    }
                })
                .to_string()
            } else if path.starts_with("/oauth/cli/poll/flow-1") {
                // Hold the first flow's `ready` response until the test has started a new
                // login, so the completion races a replaced generation.
                let _ = poll_seen_tx.send(());
                let _ = release_rx.lock().unwrap().recv();
                json!({
                    "code": 0,
                    "data": {
                        "status": "ready",
                        "token": "jwt-token",
                        "user": {"user_id": "old-user", "name": "Old"},
                        "bigmodel": {"access_token": "old-access"}
                    }
                })
                .to_string()
            } else if path.starts_with("/oauth/cli/poll/") {
                json!({"code": 0, "data": {"status": "pending"}}).to_string()
            } else {
                json!({"code": -1, "msg": "not found"}).to_string()
            }
        });
        configure_mock_env(&mock);
        let home = temp_home("stale-poll");
        let state = Arc::new(OAuthState::new(CredentialStore::resolve(&home)));

        let first = state.start_oauth_with_polling("bigmodel").await.unwrap();
        assert_eq!(first["state"], "state-1");
        let poll_state = Arc::clone(&state);
        let poll_task = tokio::spawn(async move { poll_state.poll_pending().await });
        wait_for_signal(poll_seen_rx).await;

        let second = state.start_oauth_with_polling("zai").await.unwrap();
        assert_eq!(second["state"], "state-2");
        release_tx.send(()).unwrap();

        let result = poll_task.await.unwrap().unwrap();
        assert_eq!(result, J::Null);

        let store = CredentialStore::resolve(&home);
        assert!(store.get("oauth:active_provider").unwrap().is_none());
        assert!(store.get("zcodejwttoken").unwrap().is_none());
        assert!(store.get("oauth:bigmodel:access_token").unwrap().is_none());

        // The stale response must not clear the new flow's pending entry...
        let attribution = state
            .handle_callback("zcode://oauth/callback?state=state-2&utm_source=new")
            .await
            .unwrap();
        assert_eq!(attribution["kind"], "attribution");
        // ...and must not install a `completed` record that would fake a duplicate.
        // Note this only documents the invariant: the stale poll returns at the generation
        // gate above (`generation_is_current`), so it never reaches `finish_pending`. The
        // "finish_pending writes completed without clearing pending" regression is covered
        // directly by `finish_pending_clears_pending_when_recording_completion` and by the
        // duplicate assertion in `polling_flow_persists_and_restores_session`.
        assert_eq!(
            completed_record(&state),
            None,
            "stale poll path must not install a completed record"
        );
        assert!(state
            .handle_callback("zcode://oauth/callback?state=state-1&utm_source=old")
            .await
            .is_err());

        let _ = std::fs::remove_dir_all(home);
    }

    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn stale_callback_exchange_does_not_override_new_login() {
        let _env = EnvGuard::acquire();
        let (business_seen_tx, business_seen_rx) = std::sync::mpsc::channel::<()>();
        let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
        let release_rx = Mutex::new(release_rx);
        let init_count = AtomicU64::new(0);
        let mock = spawn_mock_threaded(move |path: &str| {
            let now = now_ms() / 1000;
            if path.starts_with("/oauth/cli/init") {
                let n = init_count.fetch_add(1, Ordering::SeqCst) + 1;
                json!({
                    "code": 0,
                    "data": {
                        "flow_id": format!("flow-{n}"),
                        "authorize_url": format!("https://example.invalid/authorize?state=state-{n}"),
                        "expires_at": now + 300,
                        "server_time": now,
                        "poll_interval_sec": 1
                    }
                })
                .to_string()
            } else if path.starts_with("/oauth/token") {
                json!({
                    "code": 0,
                    "data": {
                        "token": "jwt-token",
                        "user": {"user_id": "old-user", "name": "Old"},
                        "zai": {"access_token": "old-oauth"}
                    }
                })
                .to_string()
            } else if path.starts_with("/api/auth/z/login") {
                // Block inside `complete_session`'s second await: the last window before the
                // credential store write.
                let _ = business_seen_tx.send(());
                let _ = release_rx.lock().unwrap().recv();
                json!({"code": 200, "data": {"access_token": "old-business"}}).to_string()
            } else if path.starts_with("/oauth/cli/poll/") {
                json!({"code": 0, "data": {"status": "pending"}}).to_string()
            } else {
                json!({"code": -1, "msg": "not found"}).to_string()
            }
        });
        configure_mock_env(&mock);
        let home = temp_home("stale-callback");
        let state = Arc::new(OAuthState::new(CredentialStore::resolve(&home)));

        let first = state.start_oauth_with_polling("zai").await.unwrap();
        assert_eq!(first["state"], "state-1");
        let callback_state = Arc::clone(&state);
        let callback_task = tokio::spawn(async move {
            callback_state
                .handle_callback("zcode://oauth/callback?state=state-1&code=legacy-code")
                .await
        });
        wait_for_signal(business_seen_rx).await;

        let second = state.start_oauth_with_polling("bigmodel").await.unwrap();
        assert_eq!(second["state"], "state-2");
        release_tx.send(()).unwrap();

        let result = callback_task.await.unwrap().unwrap();
        assert_eq!(result, J::Null);

        let store = CredentialStore::resolve(&home);
        assert!(store.get("oauth:active_provider").unwrap().is_none());
        assert!(store.get("zcodejwttoken").unwrap().is_none());
        assert!(store.get("oauth:zai:access_token").unwrap().is_none());

        let attribution = state
            .handle_callback("zcode://oauth/callback?state=state-2&utm_source=new")
            .await
            .unwrap();
        assert_eq!(attribution["kind"], "attribution");
        // Same as the polling case: the new flow is still pending, so a late state-1 callback
        // never reaches the duplicate branch. This slot assertion is an invariant only — the
        // stale callback returns `None` at `complete_session`'s final gate, before
        // `finish_pending` runs — so the regression that records completion while leaving
        // `pending` installed is caught by
        // `finish_pending_clears_pending_when_recording_completion` (and by the duplicate
        // assertion on the successful path), not by this test.
        assert_eq!(
            completed_record(&state),
            None,
            "stale callback path must not install a completed record"
        );
        assert!(state
            .handle_callback("zcode://oauth/callback?state=state-1&utm_source=old")
            .await
            .is_err());

        let _ = std::fs::remove_dir_all(home);
    }

    /// `finish_pending` must clear `pending` in the same critical section that installs the
    /// `completed` record. If it only wrote `completed`, the flow would stay pending, the late
    /// callback would be attributed instead of reported as a duplicate, and polling would keep
    /// running for a finished flow. Assert both slots so that regression fails here.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn finish_pending_clears_pending_when_recording_completion() {
        let _env = EnvGuard::acquire();
        let (state, home, _mock) = setup();
        state.start_oauth_with_polling("zai").await.unwrap();
        let pending = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .clone()
            .expect("pending flow");

        state.finish_pending(&pending);

        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(
                inner.pending.is_none(),
                "finish_pending must clear pending, not only record completion"
            );
        }
        assert_eq!(
            completed_record(&state),
            Some((pending.state.clone(), pending.generation))
        );
        let _ = std::fs::remove_dir_all(home);
    }

    /// The two stale tests above never reach `finish_pending` — the poll returns at
    /// `generation_is_current` and the callback returns `None` at `complete_session`'s final
    /// gate — so exercise its stale guard directly. Completing a flow that has already been
    /// replaced must neither clear the newer pending entry nor install a `completed` record
    /// for the old state.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn finish_pending_ignores_replaced_flow() {
        let _env = EnvGuard::acquire();
        let (state, home, _mock) = setup();
        state.start_oauth_with_polling("zai").await.unwrap();
        let stale = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .clone()
            .expect("pending flow");
        state.start_oauth_with_polling("bigmodel").await.unwrap();
        let current = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .clone()
            .expect("replacement pending flow");
        assert_ne!(stale.generation, current.generation);

        state.finish_pending(&stale);

        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert_eq!(
                inner.pending.as_ref().map(|pending| pending.generation),
                Some(current.generation),
                "a stale completion must not clear the newer flow"
            );
            assert!(inner.completed.is_none());
        }
        assert_eq!(completed_record(&state), None);
        let _ = std::fs::remove_dir_all(home);
    }

    /// Two completers for the same generation (two in-flight polls, or a poll racing the
    /// deep-link callback) must consume the flow exactly once. The claim is taken before any
    /// network work, so only one of them may POST the business login; the other observes the
    /// claim and returns `Ok(None)`. The winner writes the store and clears `pending` in the
    /// final gate, so a second `update_many` cannot happen either.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn concurrent_completers_consume_the_flow_once() {
        let _env = EnvGuard::acquire();
        let business_calls = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let (started_tx, started_rx) = std::sync::mpsc::channel::<()>();
        let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
        let release_rx = std::sync::Arc::new(std::sync::Mutex::new(release_rx));
        let mock = {
            let business_calls = std::sync::Arc::clone(&business_calls);
            spawn_mock_threaded(move |path: &str| {
                let now = now_ms() / 1000;
                if path.starts_with("/oauth/cli/init") {
                    json!({
                        "code": 0,
                        "data": {
                            "flow_id": "flow-1",
                            "authorize_url": "https://example.invalid/authorize?state=state-1",
                            "expires_at": now + 300,
                            "server_time": now,
                            "poll_interval_sec": 1
                        }
                    })
                    .to_string()
                } else if path.starts_with("/api/auth/z/login") {
                    business_calls.fetch_add(1, Ordering::SeqCst);
                    // Hold the winner inside its request so the second completer overlaps an
                    // in-progress completion instead of arriving after the flow is gone.
                    let _ = started_tx.send(());
                    let _ = release_rx.lock().unwrap_or_else(|p| p.into_inner()).recv();
                    json!({"code": 200, "data": {"access_token": "business-access"}}).to_string()
                } else {
                    json!({"code": -1, "msg": "not found"}).to_string()
                }
            })
        };
        configure_mock_env(&mock);
        let home = temp_home("concurrent-completion");
        let state = Arc::new(OAuthState::new(CredentialStore::resolve(&home)));
        state.start_oauth_with_polling("zai").await.unwrap();
        let generation = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .as_ref()
            .expect("pending flow")
            .generation;
        let ready = json!({
            "status": "ready",
            "token": "jwt-token",
            "user": {"user_id": "u1", "name": "Tester"},
            "zai": {"access_token": "oauth-access"}
        });

        let first = tokio::spawn({
            let state = Arc::clone(&state);
            let ready = ready.clone();
            async move { state.complete_with_ready("zai", &ready, generation).await }
        });
        wait_for_signal(started_rx).await;

        let second = state
            .complete_with_ready("zai", &ready, generation)
            .await
            .unwrap();
        assert_eq!(
            second, None,
            "the losing completer must return None without joining the network phase"
        );
        assert_eq!(
            business_calls.load(Ordering::SeqCst),
            1,
            "only the claim owner may request the business token"
        );

        release_tx.send(()).unwrap();
        let first = first.await.unwrap().unwrap();
        assert!(first.is_some(), "the claim owner must persist the session");
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(inner.pending.is_none(), "the flow must be consumed");
            assert_eq!(
                inner
                    .completed
                    .as_ref()
                    .map(|completed| completed.generation),
                Some(generation)
            );
        }
        let store = CredentialStore::resolve(&home);
        assert_eq!(
            store.get("oauth:zai:access_token").unwrap().as_deref(),
            Some("business-access")
        );
        let _ = std::fs::remove_dir_all(home);
    }

    /// A completer that owns the claim and then fails must release it without clearing the
    /// flow. Another concurrent completer must not join the network phase while the claim is
    /// held, and because the flow survives the failure a later completion can still persist the
    /// session. This is the ordering the old code lost: the failing completer cleared `pending`
    /// (and marked the generation expired), so the other one's success was dropped at the gate.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn failed_completer_releases_claim_without_dropping_flow() {
        let _env = EnvGuard::acquire();
        let business_calls = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let (started_tx, started_rx) = std::sync::mpsc::channel::<()>();
        let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
        let release_rx = std::sync::Arc::new(std::sync::Mutex::new(release_rx));
        let mock = {
            let business_calls = std::sync::Arc::clone(&business_calls);
            spawn_mock_status_threaded(move |path: &str| {
                let now = now_ms() / 1000;
                if path.starts_with("/oauth/cli/init") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "flow_id": "flow-1",
                                "authorize_url": "https://example.invalid/authorize?state=state-1",
                                "expires_at": now + 300,
                                "server_time": now,
                                "poll_interval_sec": 1
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/api/auth/z/login") {
                    let call = business_calls.fetch_add(1, Ordering::SeqCst);
                    if call == 0 {
                        // Park the claim owner inside its request so the test can prove the
                        // other completer stays out of the network phase.
                        let _ = started_tx.send(());
                        let _ = release_rx.lock().unwrap_or_else(|p| p.into_inner()).recv();
                        // A transient (retryable) failure: the flow must survive it.
                        (
                            503,
                            json!({"code": -1, "msg": "temporary outage"}).to_string(),
                        )
                    } else {
                        (
                            200,
                            json!({"code": 200, "data": {"access_token": "business-access"}})
                                .to_string(),
                        )
                    }
                } else {
                    (404, json!({"code": -1, "msg": "not found"}).to_string())
                }
            })
        };
        configure_mock_env(&mock);
        let home = temp_home("completion-failure-retry");
        let state = Arc::new(OAuthState::new(CredentialStore::resolve(&home)));
        state.start_oauth_with_polling("zai").await.unwrap();
        let generation = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .as_ref()
            .expect("pending flow")
            .generation;
        let ready = json!({
            "status": "ready",
            "token": "test-jwt",
            "user": {"user_id": "u1", "name": "Tester"},
            "zai": {"access_token": "oauth-access"}
        });

        let failing = tokio::spawn({
            let state = Arc::clone(&state);
            let ready = ready.clone();
            async move { state.complete_with_ready("zai", &ready, generation).await }
        });
        wait_for_signal(started_rx).await;

        let second = state
            .complete_with_ready("zai", &ready, generation)
            .await
            .unwrap();
        assert_eq!(
            second, None,
            "a second completer must not join a claimed flow's network phase"
        );
        assert_eq!(
            business_calls.load(Ordering::SeqCst),
            1,
            "the claim must prevent a duplicate business-login request"
        );

        release_tx.send(()).unwrap();
        assert!(
            failing.await.unwrap().is_err(),
            "the claim owner's request failed"
        );
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert_eq!(
                inner.pending.as_ref().map(|pending| pending.generation),
                Some(generation),
                "a failed completion must leave the flow for a retry"
            );
            assert!(
                !inner
                    .pending
                    .as_ref()
                    .map(|pending| pending.completing)
                    .unwrap_or(true),
                "the failed completer must release its claim"
            );
            assert!(inner.completed.is_none());
            assert_ne!(
                inner.expired_generation,
                Some(generation),
                "a failed completion must not expire the flow"
            );
        }
        let store = CredentialStore::resolve(&home);
        assert!(store.get("oauth:zai:access_token").unwrap().is_none());

        // The flow is still claimable, so the session is not lost after all.
        let retried = state
            .complete_with_ready("zai", &ready, generation)
            .await
            .unwrap();
        assert!(retried.is_some(), "the retry must persist the session");
        assert_eq!(business_calls.load(Ordering::SeqCst), 2);
        assert_eq!(
            store.get("oauth:zai:access_token").unwrap().as_deref(),
            Some("business-access")
        );
        let _ = std::fs::remove_dir_all(home);
    }

    /// Two consecutive failed completions must leave the flow retryable instead of expiring it.
    /// This drives `poll_pending` itself, whose old error branch called `clear_pending` (and so
    /// discarded a flow that a concurrent completer could still have finished).
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn repeated_failed_completions_stay_retryable() {
        let _env = EnvGuard::acquire();
        let business_calls = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let mock = {
            let business_calls = std::sync::Arc::clone(&business_calls);
            spawn_mock_status_threaded(move |path: &str| {
                let now = now_ms() / 1000;
                if path.starts_with("/oauth/cli/init") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "flow_id": "flow-1",
                                "authorize_url": "https://example.invalid/authorize?state=state-1",
                                "expires_at": now + 300,
                                "server_time": now,
                                "poll_interval_sec": 1
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/cli/poll/flow-1") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "status": "ready",
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "oauth-access"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/api/auth/z/login") {
                    let call = business_calls.fetch_add(1, Ordering::SeqCst);
                    if call < 2 {
                        // 5xx is transient, so polling must keep the flow retryable.
                        (
                            503,
                            json!({"code": -1, "msg": "temporary outage"}).to_string(),
                        )
                    } else {
                        (
                            200,
                            json!({"code": 200, "data": {"access_token": "business-access"}})
                                .to_string(),
                        )
                    }
                } else {
                    (404, json!({"code": -1, "msg": "not found"}).to_string())
                }
            })
        };
        configure_mock_env(&mock);
        let home = temp_home("completion-repeated-failure");
        let state = OAuthState::new(CredentialStore::resolve(&home));
        state.start_oauth_with_polling("zai").await.unwrap();
        let generation = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .as_ref()
            .expect("pending flow")
            .generation;

        for _ in 0..2 {
            // A retryable failure is reported as the empty (still-pending) result, which keeps
            // the renderer's polling loop alive instead of tearing it down with an error.
            assert_eq!(
                state.poll_pending().await.unwrap(),
                J::Null,
                "a transient completion failure must keep the renderer polling"
            );
            let mut inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert_eq!(
                inner.pending.as_ref().map(|pending| pending.generation),
                Some(generation),
                "a retryable failure must leave the flow for a retry"
            );
            assert!(!inner
                .pending
                .as_ref()
                .map(|pending| pending.completing)
                .unwrap_or(true));
            assert_ne!(
                inner.expired_generation,
                Some(generation),
                "a failed poll must not expire the flow"
            );
            // Reset the poll schedule so the next attempt runs immediately.
            if let Some(pending) = inner.pending.as_mut() {
                pending.next_poll = Instant::now();
            }
        }

        assert!(state.poll_pending().await.unwrap()["kind"] == "session");
        assert_eq!(business_calls.load(Ordering::SeqCst), 3);
        let store = CredentialStore::resolve(&home);
        assert_eq!(
            store.get("oauth:zai:access_token").unwrap().as_deref(),
            Some("business-access")
        );
        let _ = std::fs::remove_dir_all(home);
    }

    /// A terminal rejection (4xx / explicit payload rejection) must still end the flow so the
    /// renderer shows the error instead of polling a dead flow forever. This is the counterpart
    /// of the retryable case above: the distinction must not collapse into "always retry".
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn terminal_completion_failure_clears_flow() {
        let _env = EnvGuard::acquire();
        let mock = spawn_mock_status_threaded(|path: &str| {
            let now = now_ms() / 1000;
            if path.starts_with("/oauth/cli/init") {
                (
                    200,
                    json!({
                        "code": 0,
                        "data": {
                            "flow_id": "flow-1",
                            "authorize_url": "https://example.invalid/authorize?state=state-1",
                            "expires_at": now + 300,
                            "server_time": now,
                            "poll_interval_sec": 1
                        }
                    })
                    .to_string(),
                )
            } else if path.starts_with("/oauth/cli/poll/flow-1") {
                (
                    200,
                    json!({
                        "code": 0,
                        "data": {
                            "status": "ready",
                            "token": "jwt-token",
                            "user": {"user_id": "u1", "name": "Tester"},
                            "zai": {"access_token": "oauth-access"}
                        }
                    })
                    .to_string(),
                )
            } else if path.starts_with("/api/auth/z/login") {
                // The server explicitly rejects this token: retrying cannot help.
                (
                    403,
                    json!({"code": -1, "msg": "token rejected"}).to_string(),
                )
            } else {
                (404, json!({"code": -1, "msg": "not found"}).to_string())
            }
        });
        configure_mock_env(&mock);
        let home = temp_home("completion-terminal-failure");
        let state = OAuthState::new(CredentialStore::resolve(&home));
        state.start_oauth_with_polling("zai").await.unwrap();
        let generation = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .as_ref()
            .expect("pending flow")
            .generation;

        assert_eq!(
            state.poll_pending().await.unwrap_err(),
            "zai_oauth_required"
        );
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(
                inner.pending.is_none(),
                "a terminal failure consumes the flow"
            );
            assert_eq!(inner.expired_generation, Some(generation));
        }
        // Later polls keep reporting the terminal state instead of polling forever.
        assert_eq!(state.poll_pending().await.unwrap_err(), "OAuth flow 已过期");
        let _ = std::fs::remove_dir_all(home);
    }

    /// A deep link that arrives while a poll owns the claim must not be silently dropped. The
    /// poll's business-login request fails with a retryable 5xx, releases the claim, and the
    /// callback (which is one-shot from the renderer's point of view) finishes the login with
    /// the code it already carries.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn callback_waits_for_busy_claim_and_completes_after_owner_fails() {
        let _env = EnvGuard::acquire();
        let business_calls = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let (started_tx, started_rx) = std::sync::mpsc::channel::<()>();
        let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
        let release_rx = std::sync::Arc::new(std::sync::Mutex::new(release_rx));
        let mock = {
            let business_calls = std::sync::Arc::clone(&business_calls);
            spawn_mock_status_threaded(move |path: &str| {
                let now = now_ms() / 1000;
                if path.starts_with("/oauth/cli/init") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "flow_id": "flow-1",
                                "authorize_url": "https://example.invalid/authorize?state=state-1",
                                "expires_at": now + 300,
                                "server_time": now,
                                "poll_interval_sec": 1
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/cli/poll/flow-1") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "status": "ready",
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "oauth-access"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/token") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "callback-oauth"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/api/auth/z/login") {
                    let call = business_calls.fetch_add(1, Ordering::SeqCst);
                    if call == 0 {
                        let _ = started_tx.send(());
                        let _ = release_rx.lock().unwrap_or_else(|p| p.into_inner()).recv();
                        (
                            503,
                            json!({"code": -1, "msg": "temporary outage"}).to_string(),
                        )
                    } else {
                        (
                            200,
                            json!({"code": 200, "data": {"access_token": "business-access"}})
                                .to_string(),
                        )
                    }
                } else {
                    (404, json!({"code": -1, "msg": "not found"}).to_string())
                }
            })
        };
        configure_mock_env(&mock);
        let home = temp_home("callback-waits-busy-claim");
        let state = Arc::new(OAuthState::new(CredentialStore::resolve(&home)));
        state.start_oauth_with_polling("zai").await.unwrap();

        let polling = tokio::spawn({
            let state = Arc::clone(&state);
            async move { state.poll_pending().await }
        });
        wait_for_signal(started_rx).await;
        assert!(
            state
                .inner
                .lock()
                .unwrap_or_else(|p| p.into_inner())
                .pending
                .as_ref()
                .map(|pending| pending.completing)
                .unwrap_or(false),
            "the poll must own the claim while its business login is in flight"
        );

        let callback = tokio::spawn({
            let state = Arc::clone(&state);
            async move {
                state
                    .handle_callback("zcode://oauth/callback?state=state-1&code=legacy-code")
                    .await
            }
        });
        // Let the callback observe the busy claim before the owner is released.
        tokio::time::sleep(Duration::from_millis(150)).await;
        assert_eq!(
            business_calls.load(Ordering::SeqCst),
            1,
            "the callback must not exchange while another completer owns the claim"
        );
        release_tx.send(()).unwrap();

        assert_eq!(
            polling.await.unwrap().unwrap(),
            J::Null,
            "the poll's retryable failure must keep the renderer polling"
        );
        let callback_result = callback.await.unwrap().unwrap();
        assert_eq!(
            callback_result["kind"], "session",
            "the callback must finish the login after the claim owner failed"
        );
        assert_eq!(business_calls.load(Ordering::SeqCst), 2);
        let store = CredentialStore::resolve(&home);
        assert_eq!(
            store.get("oauth:zai:access_token").unwrap().as_deref(),
            Some("business-access")
        );
        let _ = std::fs::remove_dir_all(home);
    }

    /// When the claim owner succeeds, a waiting callback is genuinely redundant: the flow is
    /// consumed, the callback returns `null`, and the one-time code is never exchanged a second
    /// time (the callback claims before touching `/oauth/token`).
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn callback_for_consumed_flow_returns_null() {
        let _env = EnvGuard::acquire();
        let business_calls = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let token_calls = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let (started_tx, started_rx) = std::sync::mpsc::channel::<()>();
        let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
        let release_rx = std::sync::Arc::new(std::sync::Mutex::new(release_rx));
        let mock = {
            let business_calls = std::sync::Arc::clone(&business_calls);
            let token_calls = std::sync::Arc::clone(&token_calls);
            spawn_mock_status_threaded(move |path: &str| {
                let now = now_ms() / 1000;
                if path.starts_with("/oauth/cli/init") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "flow_id": "flow-1",
                                "authorize_url": "https://example.invalid/authorize?state=state-1",
                                "expires_at": now + 300,
                                "server_time": now,
                                "poll_interval_sec": 1
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/cli/poll/flow-1") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "status": "ready",
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "oauth-access"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/token") {
                    token_calls.fetch_add(1, Ordering::SeqCst);
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "callback-oauth"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/api/auth/z/login") {
                    business_calls.fetch_add(1, Ordering::SeqCst);
                    let _ = started_tx.send(());
                    let _ = release_rx.lock().unwrap_or_else(|p| p.into_inner()).recv();
                    (
                        200,
                        json!({"code": 200, "data": {"access_token": "business-access"}})
                            .to_string(),
                    )
                } else {
                    (404, json!({"code": -1, "msg": "not found"}).to_string())
                }
            })
        };
        configure_mock_env(&mock);
        let home = temp_home("callback-consumed-flow");
        let state = Arc::new(OAuthState::new(CredentialStore::resolve(&home)));
        state.start_oauth_with_polling("zai").await.unwrap();

        let polling = tokio::spawn({
            let state = Arc::clone(&state);
            async move { state.poll_pending().await }
        });
        wait_for_signal(started_rx).await;

        let (busy_tx, busy_rx) = std::sync::mpsc::channel::<()>();
        state.watch_callback_busy(busy_tx);
        let callback = tokio::spawn({
            let state = Arc::clone(&state);
            async move {
                state
                    .handle_callback("zcode://oauth/callback?state=state-1&code=legacy-code")
                    .await
            }
        });
        // Wait until the callback has actually observed the poll's claim and entered its wait
        // loop; a fixed sleep races a loaded machine and would let the poll finish first, in
        // which case the callback takes the `completed` branch and returns `duplicate`.
        wait_for_signal(busy_rx).await;
        release_tx.send(()).unwrap();

        assert_eq!(polling.await.unwrap().unwrap()["kind"], "session");
        assert_eq!(
            callback.await.unwrap().unwrap(),
            J::Null,
            "a callback that lost the race to a successful completer is a no-op"
        );
        assert_eq!(business_calls.load(Ordering::SeqCst), 1);
        assert_eq!(
            token_calls.load(Ordering::SeqCst),
            0,
            "the losing callback must not exchange the one-time code"
        );
        let _ = std::fs::remove_dir_all(home);
    }

    /// A callback that owns the claim and hits a *terminal* completion failure must clear the
    /// flow itself. Otherwise the claim guard releases it, `pending` survives, and later polls
    /// keep re-running the business login (e.g. a 403) until the deadline.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn callback_terminal_completion_failure_clears_flow() {
        let _env = EnvGuard::acquire();
        let mock = spawn_mock_status_threaded(|path: &str| {
            let now = now_ms() / 1000;
            if path.starts_with("/oauth/cli/init") {
                (
                    200,
                    json!({
                        "code": 0,
                        "data": {
                            "flow_id": "flow-1",
                            "authorize_url": "https://example.invalid/authorize?state=state-1",
                            "expires_at": now + 300,
                            "server_time": now,
                            "poll_interval_sec": 1
                        }
                    })
                    .to_string(),
                )
            } else if path.starts_with("/oauth/token") {
                (
                    200,
                    json!({
                        "code": 0,
                        "data": {
                            "token": "jwt-token",
                            "user": {"user_id": "u1", "name": "Tester"},
                            "zai": {"access_token": "callback-oauth"}
                        }
                    })
                    .to_string(),
                )
            } else if path.starts_with("/api/auth/z/login") {
                // The server explicitly rejects this token: retrying cannot help.
                (
                    403,
                    json!({"code": -1, "msg": "token rejected"}).to_string(),
                )
            } else {
                (404, json!({"code": -1, "msg": "not found"}).to_string())
            }
        });
        configure_mock_env(&mock);
        let home = temp_home("callback-terminal-failure");
        let state = OAuthState::new(CredentialStore::resolve(&home));
        state.start_oauth_with_polling("zai").await.unwrap();
        let generation = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .as_ref()
            .expect("pending flow")
            .generation;

        assert_eq!(
            state
                .handle_callback("zcode://oauth/callback?state=state-1&code=legacy-code")
                .await
                .unwrap_err(),
            "zai_oauth_required"
        );
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(
                inner.pending.is_none(),
                "a terminal callback failure must consume the flow"
            );
            assert_eq!(inner.expired_generation, Some(generation));
            assert!(inner.completed.is_none());
        }
        let store = CredentialStore::resolve(&home);
        assert!(store.get("oauth:zai:access_token").unwrap().is_none());
        assert!(store.get("zcodejwttoken").unwrap().is_none());
        let _ = std::fs::remove_dir_all(home);
    }

    /// The callback claims the flow first and is inside its token exchange when a poll sees
    /// `ready`. The poll must lose: return `Ok(J::Null)`, write nothing, and leave the flow to
    /// the callback's claim owner (which then completes it).
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn poll_loses_to_callback_and_leaves_flow() {
        let _env = EnvGuard::acquire();
        use std::sync::atomic::AtomicUsize;
        let token_calls = Arc::new(AtomicUsize::new(0));
        let business_calls = Arc::new(AtomicUsize::new(0));
        let poll_calls = Arc::new(AtomicUsize::new(0));
        let (token_seen_tx, token_seen_rx) = std::sync::mpsc::channel::<()>();
        let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
        let release_rx = Arc::new(Mutex::new(release_rx));
        let mock = {
            let token_calls = Arc::clone(&token_calls);
            let business_calls = Arc::clone(&business_calls);
            let poll_calls = Arc::clone(&poll_calls);
            spawn_mock_status_threaded(move |path: &str| {
                let now = now_ms() / 1000;
                if path.starts_with("/oauth/cli/init") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "flow_id": "flow-1",
                                "authorize_url": "https://example.invalid/authorize?state=state-1",
                                "expires_at": now + 300,
                                "server_time": now,
                                "poll_interval_sec": 1
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/cli/poll/flow-1") {
                    poll_calls.fetch_add(1, Ordering::SeqCst);
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "status": "ready",
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "oauth-access"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/token") {
                    token_calls.fetch_add(1, Ordering::SeqCst);
                    let _ = token_seen_tx.send(());
                    let _ = release_rx.lock().unwrap_or_else(|p| p.into_inner()).recv();
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "callback-oauth"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/api/auth/z/login") {
                    business_calls.fetch_add(1, Ordering::SeqCst);
                    (
                        200,
                        json!({"code": 200, "data": {"access_token": "business-access"}})
                            .to_string(),
                    )
                } else {
                    (404, json!({"code": -1, "msg": "not found"}).to_string())
                }
            })
        };
        configure_mock_env(&mock);
        let home = temp_home("poll-loses-to-callback");
        let state = Arc::new(OAuthState::new(CredentialStore::resolve(&home)));
        state.start_oauth_with_polling("zai").await.unwrap();
        let generation = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .as_ref()
            .expect("pending flow")
            .generation;

        let callback = tokio::spawn({
            let state = Arc::clone(&state);
            async move {
                state
                    .handle_callback("zcode://oauth/callback?state=state-1&code=legacy-code")
                    .await
            }
        });
        wait_for_signal(token_seen_rx).await;
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(
                inner
                    .pending
                    .as_ref()
                    .map(|pending| pending.completing)
                    .unwrap_or(false),
                "the callback must own the claim while its token exchange is in flight"
            );
        }

        assert_eq!(
            state.poll_pending().await.unwrap(),
            J::Null,
            "a poll that loses the claim race must not complete or fail the flow"
        );
        assert_eq!(
            poll_calls.load(Ordering::SeqCst),
            1,
            "the poll must have reached the server; otherwise this test proves nothing about the claim race"
        );
        assert_eq!(
            token_calls.load(Ordering::SeqCst),
            1,
            "the losing poll must not exchange the one-time code"
        );
        let store = CredentialStore::resolve(&home);
        assert!(
            store.get("oauth:zai:access_token").unwrap().is_none(),
            "the losing poll must not write the credential store"
        );
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert_eq!(
                inner.pending.as_ref().map(|pending| pending.generation),
                Some(generation),
                "the poll must leave the flow for its claim owner"
            );
            assert_ne!(
                inner.expired_generation,
                Some(generation),
                "the poll must not expire a flow another completer owns"
            );
            assert!(inner.completed.is_none());
        }

        release_tx.send(()).unwrap();
        assert_eq!(callback.await.unwrap().unwrap()["kind"], "session");
        assert_eq!(business_calls.load(Ordering::SeqCst), 1);
        assert_eq!(
            store.get("oauth:zai:access_token").unwrap().as_deref(),
            Some("business-access")
        );
        let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
        assert!(
            inner.pending.is_none(),
            "the callback must consume the flow"
        );
        assert_eq!(
            inner
                .completed
                .as_ref()
                .map(|completed| completed.generation),
            Some(generation)
        );
        drop(inner);
        let _ = std::fs::remove_dir_all(home);
    }

    /// A poll's terminal 4xx while a callback owns the claim must not tear the flow down: the
    /// callback has already exchanged the one-time code and would drop the resulting session
    /// at `generation_is_current`. The poll defers to the claim owner.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn poll_4xx_does_not_clear_callback_owned_flow() {
        let _env = EnvGuard::acquire();
        use std::sync::atomic::AtomicUsize;
        let token_calls = Arc::new(AtomicUsize::new(0));
        let business_calls = Arc::new(AtomicUsize::new(0));
        let poll_calls = Arc::new(AtomicUsize::new(0));
        let (token_seen_tx, token_seen_rx) = std::sync::mpsc::channel::<()>();
        let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
        let release_rx = Arc::new(Mutex::new(release_rx));
        let mock = {
            let token_calls = Arc::clone(&token_calls);
            let business_calls = Arc::clone(&business_calls);
            let poll_calls = Arc::clone(&poll_calls);
            spawn_mock_status_threaded(move |path: &str| {
                let now = now_ms() / 1000;
                if path.starts_with("/oauth/cli/init") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "flow_id": "flow-1",
                                "authorize_url": "https://example.invalid/authorize?state=state-1",
                                "expires_at": now + 300,
                                "server_time": now,
                                "poll_interval_sec": 1
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/cli/poll/flow-1") {
                    poll_calls.fetch_add(1, Ordering::SeqCst);
                    // The server already considers this flow dead.
                    (404, json!({"code": -1, "msg": "flow gone"}).to_string())
                } else if path.starts_with("/oauth/token") {
                    token_calls.fetch_add(1, Ordering::SeqCst);
                    let _ = token_seen_tx.send(());
                    let _ = release_rx.lock().unwrap_or_else(|p| p.into_inner()).recv();
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "callback-oauth"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/api/auth/z/login") {
                    business_calls.fetch_add(1, Ordering::SeqCst);
                    (
                        200,
                        json!({"code": 200, "data": {"access_token": "business-access"}})
                            .to_string(),
                    )
                } else {
                    (404, json!({"code": -1, "msg": "not found"}).to_string())
                }
            })
        };
        configure_mock_env(&mock);
        let home = temp_home("poll-4xx-callback-owned");
        let state = Arc::new(OAuthState::new(CredentialStore::resolve(&home)));
        state.start_oauth_with_polling("zai").await.unwrap();
        let generation = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .as_ref()
            .expect("pending flow")
            .generation;

        let callback = tokio::spawn({
            let state = Arc::clone(&state);
            async move {
                state
                    .handle_callback("zcode://oauth/callback?state=state-1&code=legacy-code")
                    .await
            }
        });
        wait_for_signal(token_seen_rx).await;
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(inner
                .pending
                .as_ref()
                .map(|pending| pending.completing)
                .unwrap_or(false));
        }

        assert_eq!(
            state.poll_pending().await.unwrap(),
            J::Null,
            "a non-owner poll must defer a terminal server answer to the claim owner"
        );
        assert_eq!(
            poll_calls.load(Ordering::SeqCst),
            1,
            "the poll must have reached the server; otherwise this test proves nothing about clear_pending_unless_claimed"
        );
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert_eq!(
                inner.pending.as_ref().map(|pending| pending.generation),
                Some(generation),
                "the poll must not clear a flow owned by the callback"
            );
            assert_ne!(inner.expired_generation, Some(generation));
            assert!(inner.completed.is_none());
        }
        let store = CredentialStore::resolve(&home);
        assert!(store.get("oauth:zai:access_token").unwrap().is_none());

        release_tx.send(()).unwrap();
        assert_eq!(callback.await.unwrap().unwrap()["kind"], "session");
        assert_eq!(token_calls.load(Ordering::SeqCst), 1);
        assert_eq!(business_calls.load(Ordering::SeqCst), 1);
        assert_eq!(
            store.get("oauth:zai:access_token").unwrap().as_deref(),
            Some("business-access")
        );
        let _ = std::fs::remove_dir_all(home);
    }

    /// The contract that keeps a one-shot deep link alive: a callback that owns the claim and
    /// exchanges its code, but whose business login fails transiently, must return `null`
    /// instead of an error and leave the flow installed and unclaimed, so the polling loop can
    /// still finish the login from the server's `ready` state.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn callback_retryable_completion_keeps_flow_for_polling() {
        let _env = EnvGuard::acquire();
        use std::sync::atomic::AtomicUsize;
        let token_calls = Arc::new(AtomicUsize::new(0));
        let business_calls = Arc::new(AtomicUsize::new(0));
        let poll_calls = Arc::new(AtomicUsize::new(0));
        let mock = {
            let token_calls = Arc::clone(&token_calls);
            let business_calls = Arc::clone(&business_calls);
            let poll_calls = Arc::clone(&poll_calls);
            spawn_mock_status_threaded(move |path: &str| {
                let now = now_ms() / 1000;
                if path.starts_with("/oauth/cli/init") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "flow_id": "flow-1",
                                "authorize_url": "https://example.invalid/authorize?state=state-1",
                                "expires_at": now + 300,
                                "server_time": now,
                                "poll_interval_sec": 1
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/cli/poll/flow-1") {
                    poll_calls.fetch_add(1, Ordering::SeqCst);
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "status": "ready",
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "oauth-access"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/token") {
                    token_calls.fetch_add(1, Ordering::SeqCst);
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "callback-oauth"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/api/auth/z/login") {
                    // The first attempt is a transient outage; the retry from polling succeeds.
                    let call = business_calls.fetch_add(1, Ordering::SeqCst);
                    if call == 0 {
                        (
                            503,
                            json!({"code": -1, "msg": "temporary outage"}).to_string(),
                        )
                    } else {
                        (
                            200,
                            json!({"code": 200, "data": {"access_token": "business-access"}})
                                .to_string(),
                        )
                    }
                } else {
                    (404, json!({"code": -1, "msg": "not found"}).to_string())
                }
            })
        };
        configure_mock_env(&mock);
        let home = temp_home("callback-retryable-keeps-flow");
        let state = OAuthState::new(CredentialStore::resolve(&home));
        state.start_oauth_with_polling("zai").await.unwrap();
        let generation = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .as_ref()
            .expect("pending flow")
            .generation;

        assert_eq!(
            state
                .handle_callback("zcode://oauth/callback?state=state-1&code=legacy-code")
                .await
                .unwrap(),
            J::Null,
            "a transient completion failure must not fail the one-shot deep link"
        );
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            let pending = inner
                .pending
                .as_ref()
                .expect("the flow must stay installed for polling");
            assert_eq!(pending.generation, generation);
            assert!(
                !pending.completing,
                "the callback must release its claim when it leaves the flow behind"
            );
            assert!(inner.completed.is_none());
            assert_ne!(inner.expired_generation, Some(generation));
        }
        let store = CredentialStore::resolve(&home);
        assert!(
            store.get("oauth:zai:access_token").unwrap().is_none(),
            "a retryable failure must not persist a half-finished session"
        );

        let session = state.poll_pending().await.unwrap();
        assert_eq!(
            session["kind"], "session",
            "polling must still be able to finish the flow the callback left behind"
        );
        assert_eq!(poll_calls.load(Ordering::SeqCst), 1);
        assert_eq!(
            token_calls.load(Ordering::SeqCst),
            1,
            "the poll must not exchange the one-time code a second time"
        );
        assert_eq!(business_calls.load(Ordering::SeqCst), 2);
        assert_eq!(
            store.get("oauth:zai:access_token").unwrap().as_deref(),
            Some("business-access")
        );
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(inner.pending.is_none());
            assert_eq!(
                inner
                    .completed
                    .as_ref()
                    .map(|completed| completed.generation),
                Some(generation)
            );
        }
        let _ = std::fs::remove_dir_all(home);
    }

    /// A callback waiting for a busy claim whose owner fails *terminally* must not be silently
    /// dropped as a redundant no-op: the flow is gone without a session, so the deep link
    /// reports the state change instead of pretending the login succeeded.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn callback_reports_state_change_when_owner_clears_flow() {
        let _env = EnvGuard::acquire();
        use std::sync::atomic::AtomicUsize;
        let token_calls = Arc::new(AtomicUsize::new(0));
        let (started_tx, started_rx) = std::sync::mpsc::channel::<()>();
        let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
        let release_rx = Arc::new(Mutex::new(release_rx));
        let mock = {
            let token_calls = Arc::clone(&token_calls);
            spawn_mock_status_threaded(move |path: &str| {
                let now = now_ms() / 1000;
                if path.starts_with("/oauth/cli/init") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "flow_id": "flow-1",
                                "authorize_url": "https://example.invalid/authorize?state=state-1",
                                "expires_at": now + 300,
                                "server_time": now,
                                "poll_interval_sec": 1
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/cli/poll/flow-1") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "status": "ready",
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "oauth-access"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/token") {
                    token_calls.fetch_add(1, Ordering::SeqCst);
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "token": "jwt-token",
                                "user": {"user_id": "u1", "name": "Tester"},
                                "zai": {"access_token": "callback-oauth"}
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/api/auth/z/login") {
                    let _ = started_tx.send(());
                    let _ = release_rx.lock().unwrap_or_else(|p| p.into_inner()).recv();
                    // An explicit rejection: retrying this token cannot help.
                    (
                        403,
                        json!({"code": -1, "msg": "token rejected"}).to_string(),
                    )
                } else {
                    (404, json!({"code": -1, "msg": "not found"}).to_string())
                }
            })
        };
        configure_mock_env(&mock);
        let home = temp_home("callback-owner-cleared-flow");
        let state = Arc::new(OAuthState::new(CredentialStore::resolve(&home)));
        state.start_oauth_with_polling("zai").await.unwrap();
        let generation = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .as_ref()
            .expect("pending flow")
            .generation;

        let polling = tokio::spawn({
            let state = Arc::clone(&state);
            async move { state.poll_pending().await }
        });
        wait_for_signal(started_rx).await;

        let (busy_tx, busy_rx) = std::sync::mpsc::channel::<()>();
        state.watch_callback_busy(busy_tx);
        let callback = tokio::spawn({
            let state = Arc::clone(&state);
            async move {
                state
                    .handle_callback("zcode://oauth/callback?state=state-1&code=legacy-code")
                    .await
            }
        });
        // The callback has read the pending flow and is now waiting on the poll's claim.
        wait_for_signal(busy_rx).await;
        release_tx.send(()).unwrap();

        assert_eq!(
            polling.await.unwrap().unwrap_err(),
            "zai_oauth_required",
            "the claim owner's terminal failure must surface to its own caller"
        );
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(
                inner.pending.is_none(),
                "the owner's terminal failure must clear the flow"
            );
            assert!(inner.completed.is_none());
            assert_eq!(inner.expired_generation, Some(generation));
        }
        assert_eq!(
            callback.await.unwrap().unwrap_err(),
            "OAuth flow 状态已变化，请重新登录",
            "a flow cleared without a session must not be reported as an ignored callback"
        );
        assert_eq!(
            token_calls.load(Ordering::SeqCst),
            0,
            "the waiting callback must never exchange the one-time code for a dead flow"
        );
        let store = CredentialStore::resolve(&home);
        assert!(store.get("oauth:zai:access_token").unwrap().is_none());
        let _ = std::fs::remove_dir_all(home);
    }

    /// A late deep link on an expired flow must be rejected before the token exchange, exactly
    /// like polling rejects the flow at its deadline.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn late_callback_after_deadline_does_not_exchange_token() {
        let _env = EnvGuard::acquire();
        let token_calls = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let mock = {
            let token_calls = std::sync::Arc::clone(&token_calls);
            spawn_mock_status_threaded(move |path: &str| {
                let now = now_ms() / 1000;
                if path.starts_with("/oauth/cli/init") {
                    (
                        200,
                        json!({
                            "code": 0,
                            "data": {
                                "flow_id": "flow-1",
                                "authorize_url": "https://example.invalid/authorize?state=state-1",
                                "expires_at": now + 300,
                                "server_time": now,
                                "poll_interval_sec": 1
                            }
                        })
                        .to_string(),
                    )
                } else if path.starts_with("/oauth/token") {
                    token_calls.fetch_add(1, Ordering::SeqCst);
                    (200, json!({"code": 0, "data": {}}).to_string())
                } else {
                    (404, json!({"code": -1, "msg": "not found"}).to_string())
                }
            })
        };
        configure_mock_env(&mock);
        let home = temp_home("late-callback-deadline");
        let state = OAuthState::new(CredentialStore::resolve(&home));
        state.start_oauth_with_polling("zai").await.unwrap();
        let generation = {
            let mut inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            let pending = inner.pending.as_mut().expect("pending flow");
            pending.deadline = Instant::now() - Duration::from_millis(1);
            pending.generation
        };

        assert_eq!(
            state
                .handle_callback("zcode://oauth/callback?state=state-1&code=legacy-code")
                .await
                .unwrap_err(),
            "OAuth flow 已过期"
        );
        assert_eq!(
            token_calls.load(Ordering::SeqCst),
            0,
            "an expired flow must not exchange the one-time code"
        );
        let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
        assert!(inner.pending.is_none());
        assert_eq!(inner.expired_generation, Some(generation));
        drop(inner);
        let _ = std::fs::remove_dir_all(home);
    }

    /// The ordinary deep-link path (no poll racing it) must still complete on the first
    /// attempt now that the callback claims the flow itself before the exchange.
    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn callback_completes_login_without_poll_claim() {
        let _env = EnvGuard::acquire();
        let mock = spawn_mock_status_threaded(|path: &str| {
            let now = now_ms() / 1000;
            if path.starts_with("/oauth/cli/init") {
                (
                    200,
                    json!({
                        "code": 0,
                        "data": {
                            "flow_id": "flow-1",
                            "authorize_url": "https://example.invalid/authorize?state=state-1",
                            "expires_at": now + 300,
                            "server_time": now,
                            "poll_interval_sec": 1
                        }
                    })
                    .to_string(),
                )
            } else if path.starts_with("/oauth/token") {
                (
                    200,
                    json!({
                        "code": 0,
                        "data": {
                            "token": "jwt-token",
                            "user": {"user_id": "u1", "name": "Tester"},
                            "zai": {"access_token": "callback-oauth"}
                        }
                    })
                    .to_string(),
                )
            } else if path.starts_with("/api/auth/z/login") {
                (
                    200,
                    json!({"code": 200, "data": {"access_token": "business-access"}}).to_string(),
                )
            } else {
                (404, json!({"code": -1, "msg": "not found"}).to_string())
            }
        });
        configure_mock_env(&mock);
        let home = temp_home("callback-normal-path");
        let state = OAuthState::new(CredentialStore::resolve(&home));
        state.start_oauth_with_polling("zai").await.unwrap();
        let generation = state
            .inner
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .pending
            .as_ref()
            .expect("pending flow")
            .generation;

        let session = state
            .handle_callback("zcode://oauth/callback?state=state-1&code=legacy-code")
            .await
            .unwrap();
        assert_eq!(session["kind"], "session");
        assert_eq!(session["provider"], "zai");
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(
                inner.pending.is_none(),
                "the callback must consume the flow"
            );
            assert_eq!(
                inner
                    .completed
                    .as_ref()
                    .map(|completed| completed.generation),
                Some(generation)
            );
        }
        let store = CredentialStore::resolve(&home);
        assert_eq!(
            store.get("oauth:zai:access_token").unwrap().as_deref(),
            Some("business-access")
        );
        // The late duplicate is still reported as `duplicate`, not as a second login.
        let duplicate = state
            .handle_callback("zcode://oauth/callback?state=state-1&utm_source=late")
            .await
            .unwrap();
        assert_eq!(duplicate["kind"], "duplicate");
        let _ = std::fs::remove_dir_all(home);
    }

    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn poll_pending_stops_at_flow_deadline() {
        let _env = EnvGuard::acquire();
        let (state, home, _mock) = setup();
        state.start_oauth_with_polling("zai").await.unwrap();
        {
            let mut inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            let pending = inner.pending.as_mut().expect("pending flow");
            pending.deadline = Instant::now() - Duration::from_millis(1);
        }
        assert_eq!(state.poll_pending().await.unwrap_err(), "OAuth flow 已过期");
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(inner.pending.is_none());
            assert_eq!(inner.expired_generation, Some(inner.generation));
        }
        // Later polls keep reporting the terminal state instead of polling forever.
        assert_eq!(state.poll_pending().await.unwrap_err(), "OAuth flow 已过期");
        let _ = std::fs::remove_dir_all(home);
    }

    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn callback_5xx_keeps_the_flow_for_polling() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        let saved = save_env();
        isolate_credential_store();
        let home = temp_home("callback-5xx");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
        let mock = spawn_mock_status_threaded(|path| {
            if path.starts_with("/oauth/cli/init") {
                let now = now_ms() / 1000;
                (
                    200,
                    json!({"code":0,"data":{"flow_id":"flow-1","authorize_url":"https://example.invalid/authorize?state=state-1","expires_at":now+300,"server_time":now,"poll_interval_sec":1}}).to_string(),
                )
            } else if path.starts_with("/oauth/token") {
                (500, "{}".to_string())
            } else {
                (404, "{}".to_string())
            }
        });
        configure_mock_env(&mock);
        let state = OAuthState::new(CredentialStore::resolve(&home));
        state.start_oauth_with_polling("zai").await.unwrap();
        let result = state
            .handle_callback("zcode://oauth/callback?state=state-1&code=c1")
            .await
            .unwrap();
        assert_eq!(
            result,
            J::Null,
            "5xx must be retryable, not a callback error"
        );
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(inner.pending.is_some(), "5xx must keep the flow installed");
            assert_eq!(inner.callbacks, 0);
        }
        restore_env(saved);
        let _ = std::fs::remove_dir_all(home);
    }

    #[tokio::test]
    #[allow(clippy::await_holding_lock)]
    async fn callback_4xx_clears_the_flow() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        let saved = save_env();
        isolate_credential_store();
        let home = temp_home("callback-4xx");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
        let mock = spawn_mock_status_threaded(|path| {
            if path.starts_with("/oauth/cli/init") {
                let now = now_ms() / 1000;
                (
                    200,
                    json!({"code":0,"data":{"flow_id":"flow-1","authorize_url":"https://example.invalid/authorize?state=state-1","expires_at":now+300,"server_time":now,"poll_interval_sec":1}}).to_string(),
                )
            } else if path.starts_with("/oauth/token") {
                (400, "{\"code\":-1,\"msg\":\"bad code\"}".to_string())
            } else {
                (404, "{}".to_string())
            }
        });
        configure_mock_env(&mock);
        let state = OAuthState::new(CredentialStore::resolve(&home));
        state.start_oauth_with_polling("zai").await.unwrap();
        let error = state
            .handle_callback("zcode://oauth/callback?state=state-1&code=c1")
            .await
            .unwrap_err();
        assert!(error.contains("HTTP 400"), "{error}");
        {
            let inner = state.inner.lock().unwrap_or_else(|p| p.into_inner());
            assert!(inner.pending.is_none(), "4xx must terminate the flow");
            assert_eq!(inner.expired_generation, Some(inner.generation));
            assert_eq!(inner.callbacks, 0);
        }
        restore_env(saved);
        let _ = std::fs::remove_dir_all(home);
    }

    #[test]
    fn jwt_expiry_detects_expired() {
        let payload = URL_SAFE_NO_PAD.encode(br#"{"exp":1000000000}"#);
        assert!(jwt_expired(&format!("h.{payload}.s")));
        let payload = URL_SAFE_NO_PAD.encode(br#"{"exp":9999999999}"#);
        assert!(!jwt_expired(&format!("h.{payload}.s")));
        assert!(!jwt_expired("not-a-jwt"));
    }
}
