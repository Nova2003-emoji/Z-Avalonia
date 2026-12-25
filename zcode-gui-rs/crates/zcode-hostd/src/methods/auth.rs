//! OAuth / account methods. All state and crypto live in `zcode-core::oauth`.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::{error_codes, RpcError};

use crate::host::Host;
use crate::methods::string_param;

impl Host {
    pub(crate) async fn auth_status(self: &Arc<Self>) -> Result<Value, RpcError> {
        let user = self.oauth.session_user().map_err(auth_error)?;
        let provider = self.oauth.get_active_provider().unwrap_or(Value::Null);
        let account = user.as_ref().and_then(|profile| {
            profile
                .get("displayName")
                .or_else(|| profile.get("username"))
                .or_else(|| profile.get("id"))
                .and_then(Value::as_str)
                .map(String::from)
        });
        Ok(json!({
            "providers": self.oauth.get_providers(),
            "activeProvider": provider,
            "availability": self.oauth.get_account_availability().unwrap_or(Value::Null),
            "websiteSession": self.oauth.get_website_session().unwrap_or(Value::Null),
            // Canonical client fields (the raw catalog above stays for the settings page).
            "signedIn": user.is_some(),
            "account": account,
            "provider": provider,
            "user": user,
        }))
    }

    pub(crate) async fn auth_start(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let provider = string_param(&params, "provider")
            .or_else(|| string_param(&params, "providerId"))
            .ok_or_else(|| RpcError::invalid_params("provider is required"))?;
        let flow = self
            .oauth
            .start_oauth_with_polling(&provider)
            .await
            .map_err(auth_error)?;
        // The audited flow returns `{provider, authorizeUrl, state}`. Domain RPC v1 names the
        // browser URL `verificationUrl` and the flow identity `flowId` (the OAuth `state` is
        // unique per flow); keep the original fields too.
        let state = flow
            .get("state")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string();
        let authorize_url = flow
            .get("authorizeUrl")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string();
        Ok(json!({
            "provider": provider,
            "authorizeUrl": authorize_url,
            "state": state,
            "flowId": state,
            "verificationUrl": authorize_url,
        }))
    }

    /// `flowId` is accepted for symmetry with `auth.start`; the audited OAuth state machine keeps
    /// exactly one pending flow per host, so a stale id simply observes that flow's state.
    pub(crate) async fn auth_poll(self: &Arc<Self>, _params: Value) -> Result<Value, RpcError> {
        let value = self.oauth.poll_pending().await.map_err(auth_error)?;
        if value.is_null() {
            return Ok(json!({"state": "pending"}));
        }
        let account = value
            .get("displayName")
            .or_else(|| value.get("username"))
            .or_else(|| value.get("id"))
            .and_then(Value::as_str)
            .map(String::from);
        Ok(json!({"state": "done", "account": account, "session": value}))
    }

    pub(crate) async fn auth_cancel(self: &Arc<Self>) -> Result<Value, RpcError> {
        self.oauth.cancel_pending().map_err(auth_error)?;
        Ok(json!({"cancelled": true}))
    }

    /// `zcode://oauth/callback` forwarded by the desktop shell. The host owns the pending flow, so
    /// the callback is attributed there: the `state` is echoed and an immediate poll is attempted
    /// (the flow's own schedule still bounds the network calls).
    pub(crate) async fn auth_callback(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let state = string_param(&params, "state").unwrap_or_default();
        let value = self.oauth.poll_pending().await.map_err(auth_error)?;
        if value.is_null() {
            return Ok(json!({
                "attributed": !state.is_empty(),
                "state": state,
                "flowState": "pending",
            }));
        }
        let account = value
            .get("displayName")
            .or_else(|| value.get("username"))
            .or_else(|| value.get("id"))
            .and_then(Value::as_str)
            .map(String::from);
        Ok(json!({
            "attributed": true,
            "state": state,
            "flowState": "done",
            "account": account,
            "session": value,
        }))
    }

    pub(crate) async fn auth_logout(self: &Arc<Self>, params: Value) -> Result<Value, RpcError> {
        let provider =
            string_param(&params, "provider").or_else(|| string_param(&params, "providerId"));
        match provider.as_deref() {
            Some(provider) => self.oauth.logout(Some(provider)).map_err(auth_error)?,
            None => self.oauth.logout_all().map_err(auth_error)?,
        }
        Ok(json!({"ok": true, "provider": provider}))
    }
}

fn auth_error(error: String) -> RpcError {
    RpcError::domain(error_codes::AUTH_ERROR, error, "auth.error", false, None)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn status_exposes_provider_catalog_without_network() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let status = host.auth_status().await.unwrap();
        assert!(!status["providers"].as_array().unwrap().is_empty());
        assert_eq!(status["signedIn"], false);
        assert!(status["provider"].is_null());
        assert!(status["account"].is_null());
    }

    #[tokio::test]
    async fn poll_without_a_flow_reports_pending() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let polled = host.auth_poll(json!({"flowId": "none"})).await.unwrap();
        assert_eq!(polled["state"], "pending");
    }

    #[tokio::test]
    async fn start_requires_provider() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host.auth_start(json!({})).await.unwrap_err();
        assert_eq!(error.code, error_codes::INVALID_PARAMS);
    }
}
