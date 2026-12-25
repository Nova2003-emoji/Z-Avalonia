//! App Usage statistics proxied from the agent's SQLite-backed `v4/usage/stats`.
//!
//! The agent is the only owner of its usage store; hostd never reads `~/.zcode` directly. We
//! validate the range (the agent's enum is `all|7d|30d`) and normalize the snapshot so the UI can
//! bind without depending on optional fields a newer/older agent may omit.

use std::sync::Arc;

use serde_json::{json, Value};
use zcode_rpc::RpcError;

use crate::host::{agent_error, Host};
use crate::methods::string_param;

/// Ranges accepted by `APP_USAGE_RANGES` in the agent protocol.
const USAGE_RANGES: &[&str] = &["all", "7d", "30d"];

impl Host {
    pub(crate) async fn usage_stats(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let range = string_param(&params, "range").unwrap_or_else(|| "7d".to_string());
        if !USAGE_RANGES.contains(&range.as_str()) {
            return Err(RpcError::invalid_params(format!(
                "range must be one of {}",
                USAGE_RANGES.join(", ")
            )));
        }

        // Usage is process-wide, but it still needs a live agent handle; the agent's own
        // connection/session state is irrelevant here.
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;
        let mut payload = json!({"range": range.clone()});
        if let Some(time_zone) = string_param(&params, "timeZone") {
            payload["timeZone"] = json!(time_zone);
        }

        let result = agent
            .request("v4/usage/stats", payload)
            .await
            .map_err(agent_error)?;

        Ok(json!({
            "range": result.get("range").cloned().unwrap_or_else(|| json!(range)),
            "generatedAt": result.get("generatedAt").cloned().unwrap_or(json!(0)),
            "timeZone": result.get("timeZone").cloned().unwrap_or_else(|| json!("")),
            "source": result.get("source").cloned().unwrap_or_else(|| json!("agent-db")),
            "summary": result.get("summary").cloned().unwrap_or_else(|| json!({})),
            "heatmap": result.get("heatmap").cloned().unwrap_or_else(|| json!({
                "startDate": Value::Null,
                "endDate": Value::Null,
                "maxTokens": 0,
                "weeks": []
            })),
            "dailyModelUsage": result.get("dailyModelUsage").cloned().unwrap_or_else(|| json!([])),
            "models": result.get("models").cloned().unwrap_or_else(|| json!([])),
            "tools": result.get("tools").cloned().unwrap_or_else(|| json!([])),
        }))
    }

    /// `usage.detail` (M7.0b): local read-only SQLite multi-dimensional stats + estimated cost.
    pub(crate) async fn usage_detail(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let query = usage_query(&params)?;
        zcode_core::usage_detail::detail(&self.home, &query).map_err(RpcError::internal)
    }

    /// `usage.export` (M7.0b): redacted CSV/JSON of the filtered per-request rows.
    pub(crate) async fn usage_export(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let query = usage_query(&params)?;
        let format = string_param(&params, "format").unwrap_or_else(|| "csv".to_string());
        let path = string_param(&params, "path");
        zcode_core::usage_detail::export(&self.home, &query, &format, path.as_deref())
            .map_err(export_error)
    }
}

fn usage_query(params: &Value) -> Result<zcode_core::usage_detail::UsageQuery, RpcError> {
    use zcode_core::usage_detail::{Currency, Scope, UsageQuery, Window};

    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_millis() as i64)
        .unwrap_or(0);
    let scope = Scope::parse(&string_param(params, "scope").unwrap_or_else(|| "all".into()))
        .map_err(RpcError::invalid_params)?;
    let window = Window::parse(&string_param(params, "window").unwrap_or_else(|| "7d".into()))
        .map_err(RpcError::invalid_params)?;
    let currency =
        Currency::parse(&string_param(params, "currency").unwrap_or_else(|| "USD".into()))
            .map_err(RpcError::invalid_params)?;
    let tz_offset = params
        .get("tzOffsetMinutes")
        .and_then(Value::as_i64)
        .unwrap_or_else(|| chrono::Local::now().offset().local_minus_utc() as i64 / 60);
    let query = UsageQuery::new(scope, window, now)
        .with_session(string_param(params, "sessionId"))
        .with_turn(string_param(params, "turnId"))
        .with_project(string_param(params, "projectId"))
        .with_currency(currency)
        .with_timezone(tz_offset);
    query.validate().map_err(RpcError::invalid_params)?;
    Ok(query)
}

fn export_error(message: String) -> RpcError {
    if message.starts_with("format must")
        || message.starts_with("export path")
        || message.starts_with("scope must")
        || message.starts_with("window must")
        || message.starts_with("currency must")
        || message.contains("is required for scope")
    {
        RpcError::invalid_params(message)
    } else {
        RpcError::internal(message)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    #[tokio::test]
    async fn usage_stats_forwards_range_and_timezone() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.respond("v4/usage/stats", json!({
            "range": "30d",
            "generatedAt": 1700,
            "timeZone": "Asia/Shanghai",
            "source": "agent-db",
            "summary": {"totalTokens": 1234, "favoriteModel": {"modelId": "m", "totalTokens": 1000, "share": 0.8}},
            "heatmap": {"startDate": "2026-01-01", "endDate": "2026-01-07", "maxTokens": 10, "weeks": []},
            "dailyModelUsage": [],
            "models": [],
            "tools": []
        }));

        let result = host
            .usage_stats(json!({"range": "30d", "timeZone": "Asia/Shanghai"}))
            .await
            .unwrap();
        assert_eq!(result["range"], "30d");
        assert_eq!(result["summary"]["totalTokens"], 1234);
        assert_eq!(result["summary"]["favoriteModel"]["modelId"], "m");

        let requests = factory.agents()[0].requests.lock().unwrap().clone();
        let (method, params) = requests.last().unwrap();
        assert_eq!(method, "v4/usage/stats");
        assert_eq!(params["range"], "30d");
        assert_eq!(params["timeZone"], "Asia/Shanghai");
        assert_eq!(params.as_object().unwrap().len(), 2, "strict agent schema");
    }

    #[tokio::test]
    async fn usage_stats_rejects_unknown_ranges_without_talking_to_the_agent() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host
            .usage_stats(json!({"range": "90d"}))
            .await
            .unwrap_err();
        assert_eq!(error.code, zcode_rpc::error_codes::INVALID_PARAMS);
        assert!(factory.agents().is_empty());
    }

    #[tokio::test]
    async fn usage_detail_reads_the_local_db_and_export_writes_csv() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let db_dir = home.path().join(".zcode/cli/db");
        std::fs::create_dir_all(&db_dir).unwrap();
        let conn = rusqlite::Connection::open(db_dir.join("db.sqlite")).unwrap();
        conn.execute_batch(
            r#"
            CREATE TABLE session (
                id TEXT PRIMARY KEY, title TEXT NOT NULL, project_id TEXT NOT NULL,
                directory TEXT NOT NULL, owner_project_path TEXT
            );
            CREATE TABLE turn_usage (
                session_id TEXT NOT NULL, turn_id TEXT NOT NULL, duration_ms INTEGER,
                time_to_first_token_ms INTEGER, input_tokens INTEGER, output_tokens INTEGER,
                cache_read_input_tokens INTEGER, cache_creation_input_tokens INTEGER,
                tool_call_count INTEGER, tool_error_count INTEGER
            );
            CREATE TABLE model_usage (
                session_id TEXT NOT NULL, turn_id TEXT, provider_id TEXT NOT NULL,
                model_id TEXT NOT NULL, started_at INTEGER NOT NULL, duration_ms INTEGER,
                time_to_first_token_ms INTEGER, input_tokens INTEGER, output_tokens INTEGER,
                cache_read_input_tokens INTEGER, cache_creation_input_tokens INTEGER,
                computed_total_tokens INTEGER, status TEXT NOT NULL
            );
            CREATE TABLE tool_usage (
                tool_name TEXT NOT NULL, status TEXT NOT NULL, duration_ms INTEGER
            );
            INSERT INTO session VALUES ('s1','E2E session','p1','/ws','/ws');
            INSERT INTO turn_usage VALUES ('s1','t1',10000,800,1000,500,200,0,2,1);
            INSERT INTO model_usage VALUES
                ('s1','t1','prov','deepseek-v4',1800000000000,10000,800,1000,500,200,0,1500,'completed');
            INSERT INTO tool_usage VALUES ('Bash','completed',1200);
            INSERT INTO tool_usage VALUES ('Edit','error',300);
            "#,
        )
        .unwrap();
        drop(conn);

        let (host, _factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let detail = host
            .usage_detail(json!({"scope": "all", "window": "all"}))
            .await
            .unwrap();
        assert_eq!(detail["source"], "local-db");
        assert_eq!(detail["overview"]["totalTokens"], 1500);
        assert_eq!(detail["overview"]["toolCalls"], 2);
        assert_eq!(detail["overview"]["toolErrors"], 1);
        assert_eq!(detail["models"][0]["model"], "deepseek-v4");
        assert!(detail["overview"]["costUsd"].as_f64().unwrap() > 0.0);

        let exported = host
            .usage_export(json!({"scope": "all", "window": "all", "format": "csv",
                                 "path": "handler.csv"}))
            .await
            .unwrap();
        assert_eq!(exported["rows"], 1);
        let path = std::path::PathBuf::from(exported["path"].as_str().unwrap());
        let text = std::fs::read_to_string(path).unwrap();
        assert!(text.contains("deepseek-v4"));
        assert!(!text.contains("E2E session"));

        let traversal = host
            .usage_export(json!({"format": "csv", "path": "../escape.csv"}))
            .await
            .unwrap_err();
        assert_eq!(traversal.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }

    #[tokio::test]
    async fn usage_detail_validates_scope_parameters() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, _factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let error = host
            .usage_detail(json!({"scope": "turn"}))
            .await
            .unwrap_err();
        assert_eq!(error.code, zcode_rpc::error_codes::INVALID_PARAMS);
    }
}
