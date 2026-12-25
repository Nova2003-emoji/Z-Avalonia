//! `notification.focus` — the UI's focus report for desktop notifications.
//!
//! hostd cannot see the window, so the single stdio client tells it which session is on screen
//! and whether the window is active. `evt.notification.task` is only raised when a completion or
//! permission prompt is not already visible in that focused session.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::RpcError;

use crate::host::Host;
use crate::methods::bool_param;

impl Host {
    pub(crate) async fn notification_focus(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        // An explicit null clears the session (e.g. the window closed its only session).
        let session_id = match params.get("sessionId") {
            None => None,
            Some(Value::Null) => None,
            Some(Value::String(value)) => {
                let value = value.trim();
                (!value.is_empty()).then(|| value.to_string())
            }
            Some(_) => {
                return Err(RpcError::invalid_params("sessionId must be a string or null"));
            }
        };
        let focused = bool_param(&params, "focused").unwrap_or(true);
        let state = self.set_notification_focus(session_id, focused).await;
        Ok(json!({
            "ok": true,
            "sessionId": state.get("sessionId").cloned().unwrap_or(Value::Null),
            "focused": state.get("focused").cloned().unwrap_or(json!(true)),
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn focus_round_trips_and_validates() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());

        let result = host
            .notification_focus(json!({ "sessionId": "sess_1", "focused": false }))
            .await
            .unwrap();
        assert_eq!(result["ok"], true);
        assert_eq!(result["sessionId"], "sess_1");
        assert_eq!(result["focused"], false);

        let cleared = host
            .notification_focus(json!({ "sessionId": null, "focused": true }))
            .await
            .unwrap();
        assert!(cleared["sessionId"].is_null());
        assert_eq!(cleared["focused"], true);

        let error = host
            .notification_focus(json!({ "sessionId": 7 }))
            .await
            .unwrap_err();
        assert_eq!(error.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }
}
