//! Read-only multi-dimensional usage statistics over the official ZCode local SQLite store.
//!
//! Schema source of truth: the agent's `~/.zcode/cli/db/db.sqlite` (`turn_usage`, `model_usage`,
//! `tool_usage`, `session`). This module **never writes**, never opens a session transcript and
//! never reads message text: every query selects counters, timestamps and model/tool identifiers
//! only. Estimated cost comes from a bundled offline public price table (`USD` per 1M tokens) and
//! a fixed default exchange rate; the UI may switch display currency without another query.
//!
//! The public surface is deliberately plain JSON (`serde_json::Value`) so `zcode-hostd` can forward
//! it without a second typed layer, while the unit tests below exercise the aggregation and export
//! math directly.

use std::collections::{BTreeMap, HashMap};
use std::path::{Component, Path, PathBuf};

use chrono::{DateTime, Utc};
use rusqlite::types::Value as SqlValue;
use rusqlite::{params_from_iter, Connection, OpenFlags};
use serde_json::{json, Value as J};

use crate::pathutil::zcode_home;

/// Default USD→CNY rate used by the local estimator (the UI can mirror it in its settings).
pub const USD_CNY_RATE: f64 = 7.25;

/// Hard cap for one export (rows are per model request; no conversation text is ever included).
pub const MAX_EXPORT_ROWS: usize = 5_000;

// ── Public price table ────────────────────────────────────────────────────────────────────────

/// Public list price for one model, in USD per 1M tokens.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct ModelPrice {
    pub input: f64,
    pub output: f64,
    pub cache_read: f64,
    pub cache_write: f64,
}

const fn price(input: f64, output: f64, cache_read: f64, cache_write: f64) -> ModelPrice {
    ModelPrice {
        input,
        output,
        cache_read,
        cache_write,
    }
}

/// Ordered, case-insensitive substring table. Specific families come before generic ones, so
/// `claude-3-5-haiku` wins over `claude`, and `deepseek-r1` wins over `deepseek`.
const PRICES: &[(&str, ModelPrice)] = &[
    ("claude-opus-4", price(15.0, 75.0, 1.5, 18.75)),
    ("claude-opus-3", price(15.0, 75.0, 1.5, 18.75)),
    ("claude-3-7-sonnet", price(3.0, 15.0, 0.3, 3.75)),
    ("claude-3.7-sonnet", price(3.0, 15.0, 0.3, 3.75)),
    ("claude-sonnet-4", price(3.0, 15.0, 0.3, 3.75)),
    ("claude-3-5-sonnet", price(3.0, 15.0, 0.3, 3.75)),
    ("claude-3.5-sonnet", price(3.0, 15.0, 0.3, 3.75)),
    ("claude-3-5-haiku", price(0.8, 4.0, 0.08, 1.0)),
    ("claude-3.5-haiku", price(0.8, 4.0, 0.08, 1.0)),
    ("claude-haiku", price(0.8, 4.0, 0.08, 1.0)),
    ("gpt-4o-mini", price(0.15, 0.6, 0.075, 0.15)),
    ("gpt-5", price(1.25, 10.0, 0.125, 1.25)),
    ("o3-mini", price(1.1, 4.4, 0.55, 1.1)),
    ("o3", price(2.0, 8.0, 0.5, 2.0)),
    ("gpt-4.1", price(2.0, 8.0, 0.5, 2.0)),
    ("gpt-4-1", price(2.0, 8.0, 0.5, 2.0)),
    ("gpt-4o", price(2.5, 10.0, 1.25, 2.5)),
    ("gemini-3-pro", price(2.0, 12.0, 0.5, 2.0)),
    ("gemini-3", price(2.0, 12.0, 0.5, 2.0)),
    ("gemini-2.5-pro", price(1.25, 10.0, 0.31, 1.25)),
    ("gemini-2.5-flash", price(0.3, 2.5, 0.075, 0.3)),
    ("qwen3", price(0.3, 1.2, 0.06, 0.3)),
    ("qwen-3", price(0.3, 1.2, 0.06, 0.3)),
    ("glm-5", price(0.6, 2.2, 0.11, 0.6)),
    ("glm-4.5", price(0.6, 2.2, 0.11, 0.6)),
    ("glm-4-5", price(0.6, 2.2, 0.11, 0.6)),
    ("glm-4", price(0.6, 0.6, 0.11, 0.6)),
    ("deepseek-r1", price(0.55, 2.19, 0.14, 0.55)),
    ("deepseek-reasoner", price(0.55, 2.19, 0.14, 0.55)),
    ("deepseek-v4", price(0.27, 1.1, 0.07, 0.27)),
    ("deepseek-v3", price(0.27, 1.1, 0.07, 0.27)),
    ("deepseek", price(0.27, 1.1, 0.07, 0.27)),
    ("minimax", price(0.3, 1.2, 0.06, 0.3)),
    ("mimo", price(0.3, 1.2, 0.06, 0.3)),
    ("kimi", price(0.6, 2.5, 0.15, 0.6)),
    ("moonshot", price(0.6, 2.5, 0.15, 0.6)),
];

/// Unknown providers fall back to a conservative mid-range price instead of pretending to be free.
pub const FALLBACK_PRICE: ModelPrice = price(0.5, 1.5, 0.1, 0.5);

/// Resolve the public price for a wire model id (provider prefix allowed).
pub fn price_for(model_id: &str) -> ModelPrice {
    let lower = model_id.to_ascii_lowercase();
    PRICES
        .iter()
        .find(|(needle, _)| lower.contains(needle))
        .map(|(_, price)| *price)
        .unwrap_or(FALLBACK_PRICE)
}

/// Estimated cost for one request/turn, in USD and CNY.
///
/// `input_tokens` is the wire total (cache reads/writes included), so the uncached remainder is
/// priced at the normal input rate and the cached slices at their own rates.
pub fn estimate_cost(
    model_id: &str,
    input_tokens: u64,
    output_tokens: u64,
    cache_read_tokens: u64,
    cache_write_tokens: u64,
) -> (f64, f64) {
    let price = price_for(model_id);
    let cached = cache_read_tokens.saturating_add(cache_write_tokens);
    let uncached = input_tokens.saturating_sub(cached);
    let usd = (uncached as f64 * price.input
        + cache_read_tokens as f64 * price.cache_read
        + cache_write_tokens as f64 * price.cache_write
        + output_tokens as f64 * price.output)
        / 1_000_000.0;
    (round6(usd), round6(usd * USD_CNY_RATE))
}

fn round6(value: f64) -> f64 {
    (value * 1_000_000.0).round() / 1_000_000.0
}

// ── Query model ──────────────────────────────────────────────────────────────────────────────

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Scope {
    Turn,
    Session,
    Project,
    All,
}

impl Scope {
    pub fn parse(value: &str) -> Result<Self, String> {
        match value {
            "" | "all" => Ok(Self::All),
            "turn" => Ok(Self::Turn),
            "session" => Ok(Self::Session),
            "project" => Ok(Self::Project),
            other => Err(format!("scope must be turn|session|project|all (got {other})")),
        }
    }

    pub fn as_str(&self) -> &'static str {
        match self {
            Self::Turn => "turn",
            Self::Session => "session",
            Self::Project => "project",
            Self::All => "all",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Window {
    Today,
    Days7,
    Days30,
    Days90,
    Days365,
    All,
}

impl Window {
    pub fn parse(value: &str) -> Result<Self, String> {
        match value {
            "" | "7d" => Ok(Self::Days7),
            "today" => Ok(Self::Today),
            "30d" => Ok(Self::Days30),
            "90d" => Ok(Self::Days90),
            "365d" => Ok(Self::Days365),
            "all" => Ok(Self::All),
            other => Err(format!(
                "window must be today|7d|30d|90d|365d|all (got {other})"
            )),
        }
    }

    pub fn as_str(&self) -> &'static str {
        match self {
            Self::Today => "today",
            Self::Days7 => "7d",
            Self::Days30 => "30d",
            Self::Days90 => "90d",
            Self::Days365 => "365d",
            Self::All => "all",
        }
    }

    /// Inclusive lower bound in epoch milliseconds (`None` for `all`).
    pub fn cutoff_ms(&self, now_ms: i64, tz_offset_minutes: i64) -> Option<i64> {
        let offset = tz_offset_minutes * 60_000;
        match self {
            Self::All => None,
            Self::Today => Some(day_start_ms(now_ms, offset)),
            Self::Days7 => Some(day_start_ms(now_ms, offset) - 6 * 86_400_000),
            Self::Days30 => Some(day_start_ms(now_ms, offset) - 29 * 86_400_000),
            Self::Days90 => Some(day_start_ms(now_ms, offset) - 89 * 86_400_000),
            Self::Days365 => Some(day_start_ms(now_ms, offset) - 364 * 86_400_000),
        }
    }
}

fn day_start_ms(now_ms: i64, offset_ms: i64) -> i64 {
    let shifted = now_ms + offset_ms;
    shifted - shifted.rem_euclid(86_400_000) - offset_ms
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Currency {
    Usd,
    Cny,
}

impl Currency {
    pub fn parse(value: &str) -> Result<Self, String> {
        match value.to_ascii_uppercase().as_str() {
            "" | "USD" | "$" => Ok(Self::Usd),
            "CNY" | "RMB" | "¥" => Ok(Self::Cny),
            other => Err(format!("currency must be USD|CNY (got {other})")),
        }
    }

    pub fn as_str(&self) -> &'static str {
        match self {
            Self::Usd => "USD",
            Self::Cny => "CNY",
        }
    }
}

#[derive(Debug, Clone)]
pub struct UsageQuery {
    pub scope: Scope,
    pub window: Window,
    pub session_id: Option<String>,
    pub turn_id: Option<String>,
    pub project_id: Option<String>,
    pub currency: Currency,
    pub tz_offset_minutes: i64,
    pub now_ms: i64,
}

impl UsageQuery {
    pub fn new(scope: Scope, window: Window, now_ms: i64) -> Self {
        Self {
            scope,
            window,
            session_id: None,
            turn_id: None,
            project_id: None,
            currency: Currency::Usd,
            tz_offset_minutes: 0,
            now_ms,
        }
    }

    pub fn with_session(mut self, session_id: Option<String>) -> Self {
        self.session_id = session_id;
        self
    }

    pub fn with_turn(mut self, turn_id: Option<String>) -> Self {
        self.turn_id = turn_id;
        self
    }

    pub fn with_project(mut self, project_id: Option<String>) -> Self {
        self.project_id = project_id;
        self
    }

    pub fn with_currency(mut self, currency: Currency) -> Self {
        self.currency = currency;
        self
    }

    pub fn with_timezone(mut self, minutes: i64) -> Self {
        self.tz_offset_minutes = minutes.clamp(-14 * 60, 14 * 60);
        self
    }

    /// Validate the scope-specific parameters (`turn`/`session` need a session id, `turn` also a
    /// turn id, `project` a project id/root).
    pub fn validate(&self) -> Result<(), String> {
        match self.scope {
            Scope::Turn => {
                if self.session_id.as_deref().unwrap_or("").is_empty() {
                    return Err("sessionId is required for scope=turn".into());
                }
                if self.turn_id.as_deref().unwrap_or("").is_empty() {
                    return Err("turnId is required for scope=turn".into());
                }
            }
            Scope::Session => {
                if self.session_id.as_deref().unwrap_or("").is_empty() {
                    return Err("sessionId is required for scope=session".into());
                }
            }
            Scope::Project => {
                if self.project_id.as_deref().unwrap_or("").is_empty() {
                    return Err("projectId is required for scope=project".into());
                }
            }
            Scope::All => {}
        }
        Ok(())
    }
}

/// The official usage store; only a non-empty file counts (`v2/db.sqlite` is often a 0-byte stub).
pub fn usage_db_path(home: &Path) -> Option<PathBuf> {
    [
        ".zcode/cli/db/db.sqlite",
        ".zcode/cli/database/db.sqlite",
        ".zcode/v2/db.sqlite",
    ]
    .iter()
    .map(|relative| home.join(relative))
    .find(|path| {
        path.is_file()
            && std::fs::metadata(path)
                .map(|meta| meta.len() > 0)
                .unwrap_or(false)
    })
}

fn open_readonly(path: &Path) -> Result<Connection, String> {
    Connection::open_with_flags(path, OpenFlags::SQLITE_OPEN_READ_ONLY)
        .map_err(|error| format!("usage-db.open: {error}"))
}

// ── Row inputs ───────────────────────────────────────────────────────────────────────────────

#[derive(Debug, Clone, Default)]
struct SessionMeta {
    title: String,
    project_id: String,
    directory: String,
}

#[derive(Debug, Clone, Default)]
struct TurnRow {
    session_id: String,
    turn_id: String,
    duration_ms: i64,
    ttft_ms: i64,
    input_tokens: i64,
    output_tokens: i64,
    cache_read: i64,
    cache_write: i64,
    tool_calls: i64,
    tool_errors: i64,
}

#[derive(Debug, Clone, Default)]
struct ModelRow {
    session_id: String,
    provider_id: String,
    model_id: String,
    started_at: i64,
    duration_ms: i64,
    ttft_ms: i64,
    input_tokens: i64,
    output_tokens: i64,
    cache_read: i64,
    cache_write: i64,
    total_tokens: i64,
}

#[derive(Debug, Clone, Default)]
struct ToolRow {
    tool_name: String,
    status: String,
    duration_ms: i64,
}

/// SQL `WHERE` fragment + bound values. Every value is a string/integer; no text is interpolated.
#[derive(Default)]
struct Filter {
    clauses: Vec<String>,
    values: Vec<SqlValue>,
}

impl Filter {
    fn push_text(&mut self, clause: impl Fn(usize) -> String, value: &str) {
        self.values.push(SqlValue::Text(value.to_string()));
        let index = self.values.len();
        self.clauses.push(clause(index));
    }

    fn sql(&self) -> String {
        if self.clauses.is_empty() {
            String::new()
        } else {
            format!(" WHERE {}", self.clauses.join(" AND "))
        }
    }
}

fn filter_for(query: &UsageQuery, alias: &str, cutoff: Option<i64>, has_owner_path: bool) -> Filter {
    let mut filter = Filter::default();
    if let Some(cutoff) = cutoff {
        let index = filter.values.len() + 1;
        filter.values.push(SqlValue::Integer(cutoff));
        filter.clauses.push(format!("{alias}.started_at >= ?{index}"));
    }
    match query.scope {
        Scope::Turn => {
            if let Some(session_id) = query.session_id.as_deref() {
                filter.push_text(|i| format!("{alias}.session_id = ?{i}"), session_id);
            }
            if let Some(turn_id) = query.turn_id.as_deref() {
                filter.push_text(|i| format!("{alias}.turn_id = ?{i}"), turn_id);
            }
        }
        Scope::Session => {
            if let Some(session_id) = query.session_id.as_deref() {
                filter.push_text(|i| format!("{alias}.session_id = ?{i}"), session_id);
            }
        }
        Scope::Project => {
            if let Some(project) = query.project_id.as_deref() {
                let index = filter.values.len();
                filter.values.push(SqlValue::Text(project.to_string()));
                filter.values.push(SqlValue::Text(project.to_string()));
                if has_owner_path {
                    filter.values.push(SqlValue::Text(project.to_string()));
                    filter.clauses.push(format!(
                        "{alias}.session_id IN (SELECT id FROM session \
                         WHERE project_id = ?{a} OR owner_project_path = ?{b} OR directory = ?{c})",
                        a = index + 1,
                        b = index + 2,
                        c = index + 3,
                    ));
                } else {
                    filter.clauses.push(format!(
                        "{alias}.session_id IN (SELECT id FROM session \
                         WHERE project_id = ?{a} OR directory = ?{b})",
                        a = index + 1,
                        b = index + 2,
                    ));
                }
            }
        }
        Scope::All => {}
    }
    filter
}

fn read_sessions(conn: &Connection) -> HashMap<String, SessionMeta> {
    let mut out = HashMap::new();
    let Ok(mut stmt) = conn.prepare("SELECT id, title, project_id, directory FROM session")
    else {
        return out;
    };
    let Ok(rows) = stmt.query_map([], |row| {
        Ok((
            row.get::<_, String>(0)?,
            SessionMeta {
                title: row.get::<_, String>(1).unwrap_or_default(),
                project_id: row.get::<_, String>(2).unwrap_or_default(),
                directory: row.get::<_, String>(3).unwrap_or_default(),
            },
        ))
    }) else {
        return out;
    };
    for (id, meta) in rows.flatten() {
        out.insert(id, meta);
    }
    out
}

fn session_has_owner_path(conn: &Connection) -> bool {
    conn.prepare("SELECT owner_project_path FROM session LIMIT 0")
        .is_ok()
}

fn read_turns(conn: &Connection, query: &UsageQuery) -> Result<Vec<TurnRow>, String> {
    let cutoff = query.window.cutoff_ms(query.now_ms, query.tz_offset_minutes);
    let filter = filter_for(query, "t", cutoff, session_has_owner_path(conn));
    let sql = format!(
        "SELECT session_id, turn_id, duration_ms, time_to_first_token_ms,
                input_tokens, output_tokens, cache_read_input_tokens, cache_creation_input_tokens,
                tool_call_count, tool_error_count
         FROM turn_usage t{}",
        filter.sql()
    );
    let mut stmt = conn
        .prepare(&sql)
        .map_err(|error| format!("usage-db.turns: {error}"))?;
    let rows = stmt
        .query_map(params_from_iter(filter.values.iter()), |row| {
            Ok(TurnRow {
                session_id: row.get(0)?,
                turn_id: row.get(1)?,
                duration_ms: row.get::<_, Option<i64>>(2)?.unwrap_or(0),
                ttft_ms: row.get::<_, Option<i64>>(3)?.unwrap_or(0),
                input_tokens: row.get::<_, Option<i64>>(4)?.unwrap_or(0),
                output_tokens: row.get::<_, Option<i64>>(5)?.unwrap_or(0),
                cache_read: row.get::<_, Option<i64>>(6)?.unwrap_or(0),
                cache_write: row.get::<_, Option<i64>>(7)?.unwrap_or(0),
                tool_calls: row.get::<_, Option<i64>>(8)?.unwrap_or(0),
                tool_errors: row.get::<_, Option<i64>>(9)?.unwrap_or(0),
            })
        })
        .map_err(|error| format!("usage-db.turns: {error}"))?;
    Ok(rows.flatten().collect())
}

fn read_models(conn: &Connection, query: &UsageQuery) -> Result<Vec<ModelRow>, String> {
    let cutoff = query.window.cutoff_ms(query.now_ms, query.tz_offset_minutes);
    let filter = filter_for(query, "m", cutoff, session_has_owner_path(conn));
    let sql = format!(
        "SELECT session_id, provider_id, model_id, started_at, duration_ms,
                time_to_first_token_ms, input_tokens, output_tokens,
                cache_read_input_tokens, cache_creation_input_tokens, computed_total_tokens
         FROM model_usage m{}",
        filter.sql()
    );
    let mut stmt = conn
        .prepare(&sql)
        .map_err(|error| format!("usage-db.models: {error}"))?;
    let rows = stmt
        .query_map(params_from_iter(filter.values.iter()), |row| {
            let input: i64 = row.get::<_, Option<i64>>(6)?.unwrap_or(0);
            let output: i64 = row.get::<_, Option<i64>>(7)?.unwrap_or(0);
            let total: i64 = row.get::<_, Option<i64>>(10)?.unwrap_or(input + output);
            Ok(ModelRow {
                session_id: row.get(0)?,
                provider_id: row.get(1)?,
                model_id: row.get(2)?,
                started_at: row.get(3)?,
                duration_ms: row.get::<_, Option<i64>>(4)?.unwrap_or(0),
                ttft_ms: row.get::<_, Option<i64>>(5)?.unwrap_or(0),
                input_tokens: input,
                output_tokens: output,
                cache_read: row.get::<_, Option<i64>>(8)?.unwrap_or(0),
                cache_write: row.get::<_, Option<i64>>(9)?.unwrap_or(0),
                total_tokens: if total > 0 { total } else { input + output },
            })
        })
        .map_err(|error| format!("usage-db.models: {error}"))?;
    Ok(rows.flatten().collect())
}

fn read_tools(conn: &Connection, query: &UsageQuery) -> Result<Vec<ToolRow>, String> {
    let cutoff = query.window.cutoff_ms(query.now_ms, query.tz_offset_minutes);
    let filter = filter_for(query, "g", cutoff, session_has_owner_path(conn));
    let sql = format!(
        "SELECT tool_name, status, duration_ms FROM tool_usage g{}",
        filter.sql()
    );
    let mut stmt = conn
        .prepare(&sql)
        .map_err(|error| format!("usage-db.tools: {error}"))?;
    let rows = stmt
        .query_map(params_from_iter(filter.values.iter()), |row| {
            Ok(ToolRow {
                tool_name: row.get(0)?,
                status: row.get(1)?,
                duration_ms: row.get::<_, Option<i64>>(2)?.unwrap_or(0),
            })
        })
        .map_err(|error| format!("usage-db.tools: {error}"))?;
    Ok(rows.flatten().collect())
}

// ── Aggregation ──────────────────────────────────────────────────────────────────────────────

fn cache_hit_rate(cache_read: f64, input: f64) -> f64 {
    if input <= 0.0 {
        0.0
    } else {
        (cache_read / input).clamp(0.0, 1.0)
    }
}

fn rate(output_tokens: f64, duration_ms: f64) -> f64 {
    if duration_ms <= 0.0 || output_tokens <= 0.0 {
        0.0
    } else {
        round2(output_tokens * 1000.0 / duration_ms)
    }
}

fn round2(value: f64) -> f64 {
    (value * 100.0).round() / 100.0
}

fn mean(values: &[f64]) -> f64 {
    if values.is_empty() {
        0.0
    } else {
        values.iter().sum::<f64>() / values.len() as f64
    }
}

/// Nearest-rank linear-interpolated percentile (`p` in 0..=100).
pub fn percentile(values: &[f64], p: f64) -> f64 {
    if values.is_empty() {
        return 0.0;
    }
    let mut sorted = values.to_vec();
    sorted.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    let clamped = p.clamp(0.0, 100.0) / 100.0;
    let position = clamped * (sorted.len() - 1) as f64;
    let lower = position.floor() as usize;
    let upper = position.ceil() as usize;
    if lower == upper {
        return sorted[lower];
    }
    let weight = position - lower as f64;
    sorted[lower] * (1.0 - weight) + sorted[upper] * weight
}

fn date_for(ms: i64, tz_offset_minutes: i64) -> String {
    let shifted = ms + tz_offset_minutes * 60_000;
    let seconds = shifted.div_euclid(1000);
    DateTime::<Utc>::from_timestamp(seconds, 0)
        .unwrap_or_else(|| DateTime::<Utc>::from_timestamp(0, 0).expect("epoch"))
        .format("%Y-%m-%d")
        .to_string()
}

fn tool_category(name: &str) -> &'static str {
    let lower = name.to_ascii_lowercase();
    if lower.starts_with("bash") || lower.contains("shell") || lower.contains("terminal") {
        "Bash"
    } else if lower.starts_with("edit") || lower.starts_with("write") || lower.contains("patch") {
        "Edit"
    } else if lower.starts_with("read") || lower.contains("view") || lower.contains("cat") {
        "Read"
    } else if lower.contains("search") || lower.contains("grep") || lower.contains("glob")
        || lower.contains("find") || lower.contains("web")
    {
        "Search"
    } else if lower.starts_with("agent") || lower.starts_with("task") || lower.contains("subagent")
    {
        "Agent"
    } else {
        "Other"
    }
}

fn tool_stats_json(tools: &[ToolRow]) -> J {
    let mut grouped: BTreeMap<String, (u64, u64, f64)> = BTreeMap::new();
    for tool in tools {
        let entry = grouped.entry(tool.tool_name.clone()).or_insert((0, 0, 0.0));
        entry.0 += 1;
        if tool.status == "error" {
            entry.1 += 1;
        }
        if tool.duration_ms > 0 {
            entry.2 += tool.duration_ms as f64;
        }
    }
    let items: Vec<J> = grouped
        .into_iter()
        .map(|(name, (calls, errors, duration))| {
            json!({
                "toolName": name,
                "category": tool_category(&name),
                "calls": calls,
                "errors": errors,
                "errorRate": if calls > 0 { round4(errors as f64 / calls as f64) } else { 0.0 },
                "avgDurationMs": if calls > 0 { round2(duration / calls as f64) } else { 0.0 },
            })
        })
        .collect();
    J::Array(items)
}

fn round4(value: f64) -> f64 {
    (value * 10_000.0).round() / 10_000.0
}

fn priced(model_id: &str, input: i64, output: i64, cache_read: i64, cache_write: i64) -> (f64, f64) {
    estimate_cost(
        model_id,
        input.max(0) as u64,
        output.max(0) as u64,
        cache_read.max(0) as u64,
        cache_write.max(0) as u64,
    )
}

/// One query that returns the whole `usage.detail` payload.
pub fn detail(home: &Path, query: &UsageQuery) -> Result<J, String> {
    query.validate()?;
    let cutoff = query.window.cutoff_ms(query.now_ms, query.tz_offset_minutes);

    let Some(path) = usage_db_path(home) else {
        return Ok(empty_detail(query));
    };
    let conn = open_readonly(&path)?;
    let sessions = read_sessions(&conn);
    let turns = read_turns(&conn, query)?;
    let models = read_models(&conn, query)?;
    let tools = read_tools(&conn, query)?;
    let distinct_turns = turns
        .iter()
        .map(|turn| (turn.session_id.as_str(), turn.turn_id.as_str()))
        .collect::<std::collections::HashSet<_>>()
        .len();

    // Token totals come from model_usage (real per-request split); turn_usage is the fallback.
    let mut input: f64 = models.iter().map(|m| m.input_tokens.max(0) as f64).sum();
    let mut output: f64 = models.iter().map(|m| m.output_tokens.max(0) as f64).sum();
    let mut cache_read: f64 = models.iter().map(|m| m.cache_read.max(0) as f64).sum();
    let mut cache_write: f64 = models.iter().map(|m| m.cache_write.max(0) as f64).sum();
    let mut total: f64 = models.iter().map(|m| m.total_tokens.max(0) as f64).sum();
    if models.is_empty() {
        input = turns.iter().map(|t| t.input_tokens.max(0) as f64).sum();
        output = turns.iter().map(|t| t.output_tokens.max(0) as f64).sum();
        cache_read = turns.iter().map(|t| t.cache_read.max(0) as f64).sum();
        cache_write = turns.iter().map(|t| t.cache_write.max(0) as f64).sum();
        total = input + output;
    }

    let turn_rates: Vec<f64> = turns
        .iter()
        .filter(|t| t.duration_ms > 0 && t.output_tokens > 0)
        .map(|t| rate(t.output_tokens as f64, t.duration_ms as f64))
        .collect();
    let turn_durations: Vec<f64> = turns
        .iter()
        .filter(|t| t.duration_ms > 0)
        .map(|t| t.duration_ms as f64)
        .collect();
    let mut ttfts: Vec<f64> = turns
        .iter()
        .filter(|t| t.ttft_ms > 0)
        .map(|t| t.ttft_ms as f64)
        .collect();
    if ttfts.is_empty() {
        ttfts = models
            .iter()
            .filter(|model| model.ttft_ms > 0)
            .map(|model| model.ttft_ms as f64)
            .collect();
    }

    let mut cost_usd = 0.0;
    let mut model_groups: BTreeMap<(String, String), ModelAgg> = BTreeMap::new();
    let mut session_groups: HashMap<String, SessionAgg> = HashMap::new();
    let mut project_groups: BTreeMap<String, ProjectAgg> = BTreeMap::new();
    let mut daily_groups: BTreeMap<String, DailyAgg> = BTreeMap::new();
    for model in &models {
        let (usd, cny) = priced(
            &model.model_id,
            model.input_tokens,
            model.output_tokens,
            model.cache_read,
            model.cache_write,
        );
        cost_usd += usd;
        model_groups
            .entry((model.provider_id.clone(), model.model_id.clone()))
            .or_default()
            .push(model, usd, cny);

        let session = sessions.get(&model.session_id);
        let project_id = session.map(|s| s.project_id.clone()).unwrap_or_default();
        let directory = session.map(|s| s.directory.clone()).unwrap_or_default();
        let title = session.map(|s| s.title.clone()).unwrap_or_default();
        session_groups
            .entry(model.session_id.clone())
            .or_insert_with(|| SessionAgg {
                session_id: model.session_id.clone(),
                title,
                project_id: project_id.clone(),
                directory: directory.clone(),
                ..SessionAgg::default()
            })
            .push(model, usd, cny);
        project_groups
            .entry(project_id.clone())
            .or_default()
            .push(&model.session_id, model, usd, cny);
        daily_groups
            .entry(date_for(model.started_at, query.tz_offset_minutes))
            .or_default()
            .push(model, usd);
    }
    let cost_cny = round6(cost_usd * USD_CNY_RATE);
    cost_usd = round6(cost_usd);

    let tool_calls: u64 = if tools.is_empty() {
        turns.iter().map(|t| t.tool_calls.max(0) as u64).sum()
    } else {
        tools.len() as u64
    };
    let tool_errors: u64 = if tools.is_empty() {
        turns.iter().map(|t| t.tool_errors.max(0) as u64).sum()
    } else {
        tools.iter().filter(|tool| tool.status == "error").count() as u64
    };

    let mut models_json: Vec<J> = model_groups
        .into_iter()
        .map(|((provider, model), agg)| {
            json!({
                "providerId": provider,
                "model": model,
                "requests": agg.requests,
                "tokens": agg.tokens.round() as i64,
                "inputTokens": agg.input.round() as i64,
                "outputTokens": agg.output.round() as i64,
                "cacheHitRate": round4(cache_hit_rate(agg.cache_read, agg.input)),
                "avgTokPerSec": rate(agg.output, agg.duration),
                "costUsd": round6(agg.usd),
                "costCny": round6(agg.cny),
            })
        })
        .collect();
    models_json.sort_by(|a, b| {
        b["tokens"]
            .as_i64()
            .unwrap_or(0)
            .cmp(&a["tokens"].as_i64().unwrap_or(0))
    });

    let mut sessions_json: Vec<J> = session_groups
        .into_values()
        .map(|agg| {
            json!({
                "sessionId": agg.session_id,
                "title": agg.title,
                "projectId": agg.project_id,
                "directory": agg.directory,
                "requests": agg.requests,
                "tokens": agg.tokens.round() as i64,
                "avgTokPerSec": rate(agg.output, agg.duration),
                "costUsd": round6(agg.usd),
                "costCny": round6(agg.cny),
            })
        })
        .collect();
    sessions_json.sort_by(|a, b| {
        b["tokens"]
            .as_i64()
            .unwrap_or(0)
            .cmp(&a["tokens"].as_i64().unwrap_or(0))
    });

    let projects_json: Vec<J> = project_groups
        .into_iter()
        .map(|(project_id, agg)| {
            json!({
                "projectId": project_id,
                "sessions": agg.sessions.len() as u64,
                "requests": agg.requests,
                "tokens": agg.tokens.round() as i64,
                "costUsd": round6(agg.usd),
                "costCny": round6(agg.cny),
            })
        })
        .collect();

    let daily_json: Vec<J> = daily_groups
        .into_iter()
        .map(|(date, agg)| {
            json!({
                "date": date,
                "tokens": agg.tokens.round() as i64,
                "requests": agg.requests,
                "costUsd": round6(agg.usd),
            })
        })
        .collect();

    let overview = json!({
        "totalTokens": total.round() as i64,
        "inputTokens": input.round() as i64,
        "outputTokens": output.round() as i64,
        "cacheReadTokens": cache_read.round() as i64,
        "cacheWriteTokens": cache_write.round() as i64,
        "cacheHitRate": round4(cache_hit_rate(cache_read, input)),
        "requests": models.len() as u64,
        "turns": distinct_turns as u64,
        "avgTtftMs": round2(mean(&ttfts)),
        "avgTokPerSec": rate(output, turn_durations.iter().sum::<f64>()),
        "avgDurationMs": round2(mean(&turn_durations)),
        "p50TokPerSec": round2(percentile(&turn_rates, 50.0)),
        "p95TokPerSec": round2(percentile(&turn_rates, 95.0)),
        "p50DurationMs": round2(percentile(&turn_durations, 50.0)),
        "p95DurationMs": round2(percentile(&turn_durations, 95.0)),
        "toolCalls": tool_calls,
        "toolErrors": tool_errors,
        "costUsd": cost_usd,
        "costCny": cost_cny,
    });

    Ok(json!({
        "scope": query.scope.as_str(),
        "window": query.window.as_str(),
        "currency": query.currency.as_str(),
        "exchangeRate": USD_CNY_RATE,
        "generatedAt": query.now_ms,
        "source": "local-db",
        "fromMs": cutoff,
        "toMs": query.now_ms,
        "overview": overview,
        "models": models_json,
        "sessions": sessions_json,
        "projects": projects_json,
        "daily": daily_json,
        "tools": tool_stats_json(&tools),
    }))
}

fn empty_detail(query: &UsageQuery) -> J {
    json!({
        "scope": query.scope.as_str(),
        "window": query.window.as_str(),
        "currency": query.currency.as_str(),
        "exchangeRate": USD_CNY_RATE,
        "generatedAt": query.now_ms,
        "source": "local-db",
        "fromMs": query.window.cutoff_ms(query.now_ms, query.tz_offset_minutes),
        "toMs": query.now_ms,
        "overview": {
            "totalTokens": 0, "inputTokens": 0, "outputTokens": 0,
            "cacheReadTokens": 0, "cacheWriteTokens": 0, "cacheHitRate": 0.0,
            "requests": 0, "turns": 0, "avgTtftMs": 0.0, "avgTokPerSec": 0.0,
            "avgDurationMs": 0.0, "p50TokPerSec": 0.0, "p95TokPerSec": 0.0,
            "p50DurationMs": 0.0, "p95DurationMs": 0.0, "toolCalls": 0, "toolErrors": 0,
            "costUsd": 0.0, "costCny": 0.0
        },
        "models": [],
        "sessions": [],
        "projects": [],
        "daily": [],
        "tools": [],
    })
}

#[derive(Default)]
struct ModelAgg {
    requests: u64,
    tokens: f64,
    input: f64,
    output: f64,
    cache_read: f64,
    duration: f64,
    usd: f64,
    cny: f64,
}

impl ModelAgg {
    fn push(&mut self, row: &ModelRow, usd: f64, cny: f64) {
        self.requests += 1;
        self.tokens += row.total_tokens.max(0) as f64;
        self.input += row.input_tokens.max(0) as f64;
        self.output += row.output_tokens.max(0) as f64;
        self.cache_read += row.cache_read.max(0) as f64;
        self.duration += row.duration_ms.max(0) as f64;
        self.usd += usd;
        self.cny += cny;
    }
}

#[derive(Default)]
struct SessionAgg {
    session_id: String,
    title: String,
    project_id: String,
    directory: String,
    requests: u64,
    tokens: f64,
    output: f64,
    duration: f64,
    usd: f64,
    cny: f64,
}

impl SessionAgg {
    fn push(&mut self, row: &ModelRow, usd: f64, cny: f64) {
        self.requests += 1;
        self.tokens += row.total_tokens.max(0) as f64;
        self.output += row.output_tokens.max(0) as f64;
        self.duration += row.duration_ms.max(0) as f64;
        self.usd += usd;
        self.cny += cny;
    }
}

#[derive(Default)]
struct ProjectAgg {
    sessions: std::collections::BTreeSet<String>,
    requests: u64,
    tokens: f64,
    usd: f64,
    cny: f64,
}

impl ProjectAgg {
    fn push(&mut self, session_id: &str, row: &ModelRow, usd: f64, cny: f64) {
        self.sessions.insert(session_id.to_string());
        self.requests += 1;
        self.tokens += row.total_tokens.max(0) as f64;
        self.usd += usd;
        self.cny += cny;
    }
}

#[derive(Default)]
struct DailyAgg {
    requests: u64,
    tokens: f64,
    usd: f64,
}

impl DailyAgg {
    fn push(&mut self, row: &ModelRow, usd: f64) {
        self.requests += 1;
        self.tokens += row.total_tokens.max(0) as f64;
        self.usd += usd;
    }
}

// ── Export ───────────────────────────────────────────────────────────────────────────────────

/// Ensure the requested export path is safe: no `..` component, an absolute path or a file under
/// `$ZCODE_HOME/exports/`, and a `.csv`/`.json` extension that matches the format.
pub fn resolve_export_path(
    home: &Path,
    requested: Option<&str>,
    format: &str,
) -> Result<PathBuf, String> {
    let extension = match format {
        "csv" => "csv",
        "json" => "json",
        other => return Err(format!("format must be csv|json (got {other})")),
    };
    let base = zcode_home(home).join("exports");
    let mut path = match requested.map(str::trim).filter(|value| !value.is_empty()) {
        Some(value) => {
            if value.contains('\0') {
                return Err("export path contains a NUL byte".into());
            }
            let candidate = Path::new(value);
            if candidate
                .components()
                .any(|component| matches!(component, Component::ParentDir))
            {
                return Err("export path must not contain '..'".into());
            }
            if candidate.is_absolute() {
                candidate.to_path_buf()
            } else {
                base.join(candidate)
            }
        }
        None => {
            let stamp = std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|duration| duration.as_millis())
                .unwrap_or(0);
            base.join(format!("usage-{stamp}.{extension}"))
        }
    };
    if path
        .components()
        .any(|component| matches!(component, Component::ParentDir))
    {
        return Err("export path must not contain '..'".into());
    }
    match path.extension().and_then(|value| value.to_str()) {
        None => {
            path.set_extension(extension);
        }
        Some(existing) if existing.eq_ignore_ascii_case(extension) => {}
        Some(_) => return Err(format!("export path must end with .{extension}")),
    }
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)
            .map_err(|error| format!("export directory: {error}"))?;
    }
    Ok(path)
}

fn csv_escape(value: &str) -> String {
    if value.contains([',', '"', '\n', '\r']) {
        format!("\"{}\"", value.replace('"', "\"\""))
    } else {
        value.to_string()
    }
}

#[derive(Debug, Clone)]
struct ExportRow {
    started_at: i64,
    session_id: String,
    turn_id: String,
    provider_id: String,
    model_id: String,
    input_tokens: i64,
    output_tokens: i64,
    cache_read: i64,
    cache_write: i64,
    total_tokens: i64,
    duration_ms: i64,
    ttft_ms: i64,
    status: String,
    cost_usd: f64,
    cost_cny: f64,
}

fn export_rows(home: &Path, query: &UsageQuery) -> Result<Vec<ExportRow>, String> {
    query.validate()?;
    let Some(path) = usage_db_path(home) else {
        return Ok(Vec::new());
    };
    let conn = open_readonly(&path)?;
    let cutoff = query.window.cutoff_ms(query.now_ms, query.tz_offset_minutes);
    let filter = filter_for(query, "m", cutoff, session_has_owner_path(&conn));
    let sql = format!(
        "SELECT started_at, session_id, turn_id, provider_id, model_id, input_tokens,
                output_tokens, cache_read_input_tokens, cache_creation_input_tokens,
                computed_total_tokens, duration_ms, time_to_first_token_ms, status
         FROM model_usage m{}
         ORDER BY started_at DESC LIMIT {}",
        filter.sql(),
        MAX_EXPORT_ROWS
    );
    let mut stmt = conn
        .prepare(&sql)
        .map_err(|error| format!("usage-export.query: {error}"))?;
    let rows = stmt
        .query_map(params_from_iter(filter.values.iter()), |row| {
            let input: i64 = row.get::<_, Option<i64>>(5)?.unwrap_or(0);
            let output: i64 = row.get::<_, Option<i64>>(6)?.unwrap_or(0);
            let cache_read: i64 = row.get::<_, Option<i64>>(7)?.unwrap_or(0);
            let cache_write: i64 = row.get::<_, Option<i64>>(8)?.unwrap_or(0);
            let total: i64 = row.get::<_, Option<i64>>(9)?.unwrap_or(input + output);
            let model_id: String = row.get(4)?;
            let (usd, cny) = priced(&model_id, input, output, cache_read, cache_write);
            Ok(ExportRow {
                started_at: row.get(0)?,
                session_id: row.get(1)?,
                turn_id: row.get::<_, Option<String>>(2)?.unwrap_or_default(),
                provider_id: row.get(3)?,
                model_id,
                input_tokens: input,
                output_tokens: output,
                cache_read,
                cache_write,
                total_tokens: if total > 0 { total } else { input + output },
                duration_ms: row.get::<_, Option<i64>>(10)?.unwrap_or(0),
                ttft_ms: row.get::<_, Option<i64>>(11)?.unwrap_or(0),
                status: row.get(12)?,
                cost_usd: usd,
                cost_cny: cny,
            })
        })
        .map_err(|error| format!("usage-export.rows: {error}"))?;
    Ok(rows.flatten().collect())
}

/// Export the filtered per-request rows (never conversation text or credentials).
pub fn export(
    home: &Path,
    query: &UsageQuery,
    format: &str,
    requested_path: Option<&str>,
) -> Result<J, String> {
    let format = format.to_ascii_lowercase();
    let path = resolve_export_path(home, requested_path, &format)?;
    let rows = export_rows(home, query)?;
    let content = match format.as_str() {
        "csv" => {
            let mut text = String::from(
                "startedAt,sessionId,turnId,providerId,modelId,inputTokens,outputTokens,\
                 cacheReadTokens,cacheWriteTokens,totalTokens,durationMs,ttftMs,status,costUsd,costCny\n",
            );
            for row in &rows {
                let line = [
                    row.started_at.to_string(),
                    row.session_id.clone(),
                    row.turn_id.clone(),
                    row.provider_id.clone(),
                    row.model_id.clone(),
                    row.input_tokens.to_string(),
                    row.output_tokens.to_string(),
                    row.cache_read.to_string(),
                    row.cache_write.to_string(),
                    row.total_tokens.to_string(),
                    row.duration_ms.to_string(),
                    row.ttft_ms.to_string(),
                    row.status.clone(),
                    format!("{:.6}", row.cost_usd),
                    format!("{:.6}", row.cost_cny),
                ]
                .iter()
                .map(|value| csv_escape(value))
                .collect::<Vec<_>>()
                .join(",");
                text.push_str(&line);
                text.push('\n');
            }
            text
        }
        "json" => {
            let items: Vec<J> = rows
                .iter()
                .map(|row| {
                    json!({
                        "startedAt": row.started_at,
                        "sessionId": row.session_id,
                        "turnId": row.turn_id,
                        "providerId": row.provider_id,
                        "model": row.model_id,
                        "inputTokens": row.input_tokens,
                        "outputTokens": row.output_tokens,
                        "cacheReadTokens": row.cache_read,
                        "cacheWriteTokens": row.cache_write,
                        "totalTokens": row.total_tokens,
                        "durationMs": row.duration_ms,
                        "ttftMs": row.ttft_ms,
                        "status": row.status,
                        "costUsd": row.cost_usd,
                        "costCny": row.cost_cny,
                    })
                })
                .collect();
            serde_json::to_string_pretty(&json!({
                "scope": query.scope.as_str(),
                "window": query.window.as_str(),
                "currency": query.currency.as_str(),
                "exchangeRate": USD_CNY_RATE,
                "generatedAt": query.now_ms,
                "rows": items,
            }))
            .map_err(|error| format!("usage-export.json: {error}"))?
        }
        _ => unreachable!("validated format"),
    };
    std::fs::write(&path, content.as_bytes())
        .map_err(|error| format!("usage-export.write: {error}"))?;
    Ok(json!({
        "format": format,
        "path": path.to_string_lossy(),
        "rows": rows.len(),
        "bytes": content.len(),
    }))
}

#[cfg(test)]
mod tests {
    use super::*;
    use rusqlite::Connection;
    use std::fs;

    fn now_ms() -> i64 {
        1_800_000_000_000
    }

    fn fixture() -> (tempfile::TempDir, i64) {
        let dir = tempfile::tempdir().unwrap();
        let db_dir = dir.path().join(".zcode/cli/db");
        fs::create_dir_all(&db_dir).unwrap();
        let path = db_dir.join("db.sqlite");
        let conn = Connection::open(&path).unwrap();
        conn.execute_batch(
            r#"
            CREATE TABLE session (
                id TEXT PRIMARY KEY, project_id TEXT NOT NULL, directory TEXT NOT NULL,
                title TEXT NOT NULL, time_created INTEGER NOT NULL
            );
            CREATE TABLE turn_usage (
                session_id TEXT NOT NULL, turn_id TEXT NOT NULL, status TEXT NOT NULL,
                started_at INTEGER NOT NULL, duration_ms INTEGER, time_to_first_token_ms INTEGER,
                model_request_count INTEGER NOT NULL DEFAULT 0, tool_call_count INTEGER NOT NULL DEFAULT 0,
                tool_error_count INTEGER NOT NULL DEFAULT 0, input_tokens INTEGER NOT NULL DEFAULT 0,
                output_tokens INTEGER NOT NULL DEFAULT 0, reasoning_tokens INTEGER NOT NULL DEFAULT 0,
                cache_creation_input_tokens INTEGER NOT NULL DEFAULT 0,
                cache_read_input_tokens INTEGER NOT NULL DEFAULT 0,
                computed_total_tokens INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(session_id, turn_id)
            );
            CREATE TABLE model_usage (
                id TEXT PRIMARY KEY, session_id TEXT NOT NULL, turn_id TEXT,
                query_source TEXT NOT NULL, provider_id TEXT NOT NULL, model_id TEXT NOT NULL,
                status TEXT NOT NULL, started_at INTEGER NOT NULL, duration_ms INTEGER,
                time_to_first_token_ms INTEGER, input_tokens INTEGER NOT NULL DEFAULT 0,
                output_tokens INTEGER NOT NULL DEFAULT 0, reasoning_tokens INTEGER NOT NULL DEFAULT 0,
                cache_creation_input_tokens INTEGER NOT NULL DEFAULT 0,
                cache_read_input_tokens INTEGER NOT NULL DEFAULT 0,
                computed_total_tokens INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE tool_usage (
                id TEXT PRIMARY KEY, session_id TEXT NOT NULL, turn_id TEXT,
                tool_call_id TEXT NOT NULL, tool_name TEXT NOT NULL, status TEXT NOT NULL,
                started_at INTEGER NOT NULL, duration_ms INTEGER
            );
            "#,
        )
        .unwrap();

        let base = now_ms();
        conn.execute(
            "INSERT INTO session VALUES ('s1', 'p1', '/ws/one', 'First session', ?1)",
            [base],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO session VALUES ('s2', 'p2', '/ws/two', 'Second session', ?1)",
            [base],
        )
        .unwrap();
        for (idx, (session, turn, start, duration, ttft, output, tools, errors)) in [
            ("s1", "t1", base - 1000, 10_000, 800, 500, 2, 0),
            ("s1", "t2", base - 2000, 20_000, 1200, 2000, 1, 1),
            ("s2", "t3", base - 3000, 5_000, 400, 100, 0, 0),
        ]
        .into_iter()
        .enumerate()
        {
            conn.execute(
                "INSERT INTO turn_usage (session_id,turn_id,status,started_at,duration_ms,
                    time_to_first_token_ms,tool_call_count,tool_error_count,input_tokens,
                    output_tokens,cache_read_input_tokens,computed_total_tokens)
                 VALUES (?1,?2,'completed',?3,?4,?5,?6,?7,?8,?9,?10,?11)",
                rusqlite::params![
                    session, turn, start, duration, ttft, tools, errors,
                    1000 * (idx as i64 + 1), output, 200, 1000 * (idx as i64 + 1) + output
                ],
            )
            .unwrap();
            conn.execute(
                "INSERT INTO model_usage VALUES (?1,?2,?3,'main','prov','deepseek-v4.1-flash',
                    'completed',?4,?5,?6,?7,?8,0,0,200,?9)",
                rusqlite::params![
                    format!("m{idx}"), session, turn, start, duration, ttft,
                    1000 * (idx as i64 + 1), output, 1000 * (idx as i64 + 1) + output
                ],
            )
            .unwrap();
        }
        conn.execute(
            "INSERT INTO tool_usage VALUES ('tool1','s1','t1','c1','Bash','completed',?1,1200)",
            [base - 900],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO tool_usage VALUES ('tool2','s1','t2','c2','Edit','error',?1,300)",
            [base - 1900],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO tool_usage VALUES ('tool3','s1','t1','c3','Read','completed',?1,50)",
            [base - 800],
        )
        .unwrap();
        (dir, base)
    }

    #[test]
    fn price_table_covers_public_families_and_fallback() {
        assert_eq!(price_for("auto/deepseek-v4.1-flash").output, 1.1);
        assert_eq!(price_for("GLM-5.3-Flash").input, 0.6);
        assert_eq!(price_for("claude-3-5-haiku-20241022").output, 4.0);
        assert_eq!(price_for("gpt-4o-mini").input, 0.15);
        assert_eq!(price_for("totally-unknown-model"), FALLBACK_PRICE);
    }

    #[test]
    fn cost_estimator_splits_cached_input() {
        // 1M uncached input + 1M cache read + 1M output at deepseek-v4 prices.
        let (usd, cny) = estimate_cost("deepseek-v4", 2_000_000, 1_000_000, 1_000_000, 0);
        let expected = 0.27 + 0.07 + 1.1;
        assert!((usd - expected).abs() < 1e-6, "{usd} vs {expected}");
        assert!((cny - expected * USD_CNY_RATE).abs() < 1e-5);
    }

    #[test]
    fn percentiles_interpolate_and_handle_empty() {
        assert_eq!(percentile(&[], 50.0), 0.0);
        assert_eq!(percentile(&[10.0], 95.0), 10.0);
        assert!((percentile(&[10.0, 20.0], 50.0) - 15.0).abs() < 1e-9);
        assert!((percentile(&[0.0, 10.0, 20.0, 30.0], 95.0) - 28.5).abs() < 1e-9);
    }

    #[test]
    fn detail_aggregates_overview_models_sessions_projects_daily_tools() {
        let (dir, base) = fixture();
        let query = UsageQuery::new(Scope::All, Window::All, base + 1000);
        let result = detail(dir.path(), &query).unwrap();

        assert_eq!(result["overview"]["turns"], 3);
        assert_eq!(result["overview"]["requests"], 3);
        assert_eq!(result["overview"]["totalTokens"], 1000 + 500 + 2000 + 2000 + 3000 + 100);
        assert_eq!(result["overview"]["toolCalls"], 3);
        assert_eq!(result["overview"]["toolErrors"], 1);
        assert_eq!(result["overview"]["inputTokens"], 6000);
        let cache_rate = result["overview"]["cacheHitRate"].as_f64().unwrap();
        assert!((cache_rate - 600.0 / 6000.0).abs() < 1e-3);
        assert!(result["overview"]["p50TokPerSec"].as_f64().unwrap() > 0.0);
        assert!(result["overview"]["costUsd"].as_f64().unwrap() > 0.0);

        assert_eq!(result["models"].as_array().unwrap().len(), 1);
        assert_eq!(result["models"][0]["providerId"], "prov");
        assert_eq!(result["sessions"].as_array().unwrap().len(), 2);
        assert_eq!(result["projects"].as_array().unwrap().len(), 2);
        assert_eq!(result["daily"].as_array().unwrap().len(), 1);
        let tools = result["tools"].as_array().unwrap();
        assert_eq!(tools.len(), 3);
        let edit = tools.iter().find(|tool| tool["toolName"] == "Edit").unwrap();
        assert_eq!(edit["errors"], 1);
        assert_eq!(edit["category"], "Edit");
    }

    #[test]
    fn detail_scopes_by_session_turn_and_project() {
        let (dir, base) = fixture();
        let query = UsageQuery::new(Scope::Session, Window::All, base + 1000)
            .with_session(Some("s1".into()));
        let session = detail(dir.path(), &query).unwrap();
        assert_eq!(session["overview"]["turns"], 2);
        assert_eq!(session["overview"]["totalTokens"], 5500);

        let query = UsageQuery::new(Scope::Turn, Window::All, base + 1000)
            .with_session(Some("s1".into()))
            .with_turn(Some("t2".into()));
        let turn = detail(dir.path(), &query).unwrap();
        assert_eq!(turn["overview"]["turns"], 1);
        assert_eq!(turn["overview"]["totalTokens"], 4000);

        let query = UsageQuery::new(Scope::Project, Window::All, base + 1000)
            .with_project(Some("p2".into()));
        let project = detail(dir.path(), &query).unwrap();
        assert_eq!(project["overview"]["turns"], 1);
        assert_eq!(project["overview"]["totalTokens"], 3100);
    }

    #[test]
    fn window_filter_excludes_old_rows() {
        let (dir, base) = fixture();
        // The fixture rows live minutes before `base`; a window anchored 200 days later keeps them
        // only for 365d/all, never for 30d.
        let query = UsageQuery::new(Scope::All, Window::Days30, base + 200 * 86_400_000);
        let recent = detail(dir.path(), &query).unwrap();
        assert_eq!(recent["overview"]["turns"], 0);
        let query = UsageQuery::new(Scope::All, Window::Days365, base + 200 * 86_400_000);
        assert_eq!(detail(dir.path(), &query).unwrap()["overview"]["turns"], 3);
    }

    #[test]
    fn missing_database_returns_empty_payload() {
        let dir = tempfile::tempdir().unwrap();
        let query = UsageQuery::new(Scope::All, Window::Days7, now_ms());
        let result = detail(dir.path(), &query).unwrap();
        assert_eq!(result["overview"]["totalTokens"], 0);
        assert_eq!(result["source"], "local-db");
    }

    #[test]
    fn export_csv_and_json_are_redacted_and_counted() {
        let (dir, base) = fixture();
        let query = UsageQuery::new(Scope::All, Window::All, base + 1000);
        let csv = export(dir.path(), &query, "csv", Some("report.csv")).unwrap();
        let path = PathBuf::from(csv["path"].as_str().unwrap());
        assert!(path.starts_with(dir.path().join(".zcode/exports")));
        let text = fs::read_to_string(&path).unwrap();
        assert!(text.contains("startedAt,sessionId"));
        assert!(text.contains("deepseek-v4.1-flash"));
        assert!(!text.contains("First session"), "no conversation text");
        assert!(!text.contains("apiKey"), "no credentials");
        assert_eq!(csv["rows"], 3);

        let json = export(dir.path(), &query, "json", Some("/tmp/../oops.json")).unwrap_err();
        assert!(json.contains(".."), "{json}");
    }

    #[test]
    fn export_rejects_wrong_extension_and_traversal() {
        let dir = tempfile::tempdir().unwrap();
        assert!(resolve_export_path(dir.path(), Some("../x.csv"), "csv").is_err());
        assert!(resolve_export_path(dir.path(), Some("x.txt"), "csv").is_err());
        let safe = resolve_export_path(dir.path(), Some("nested/x.csv"), "csv").unwrap();
        assert!(safe.ends_with("nested/x.csv"));
    }
}
