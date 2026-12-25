//! Lightweight streaming turn telemetry (`tok/s`, TTFT, thinking/tool time, estimated cost).
//!
//! The tracker folds the same v4 deltas hostd already forwards: it never stores prompt/response
//! text beyond the current turn's row bodies (needed to estimate output tokens) and it never
//! touches credentials. `evt.session.turnMetrics` is throttled to ~500 ms while the turn runs; the
//! final snapshot is cached per session so `session.turnMetrics` can answer after the turn ended.

use std::collections::{BTreeMap, HashMap};

use serde::Serialize;
use serde_json::{json, Value as J};
use zcode_core::usage_detail::estimate_cost;

/// Throttle for live `evt.session.turnMetrics` frames.
pub const EMIT_INTERVAL_MS: i64 = 500;

/// Tool categories surfaced by the status bar and usage detail.
pub const TOOL_CATEGORIES: [&str; 6] = ["Bash", "Edit", "Read", "Search", "Agent", "Other"];

/// Wall-clock milliseconds; the tracker takes `now` explicitly so tests stay deterministic.
pub fn now_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_millis() as i64)
        .unwrap_or(0)
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolClassStats {
    pub calls: u64,
    pub errors: u64,
}

/// One immutable metrics snapshot (serialized on the wire and cached after completion).
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TurnMetrics {
    pub session_id: String,
    pub turn_id: String,
    /// `running` | `completed`.
    pub status: String,
    pub model_id: String,
    pub started_at: i64,
    pub updated_at: i64,
    pub duration_ms: i64,
    pub ttft_ms: Option<i64>,
    pub thinking_ms: i64,
    pub tool_ms: i64,
    pub output_chars: u64,
    pub output_tokens: u64,
    pub tok_per_sec: f64,
    pub peak_tok_per_sec: f64,
    pub avg_tok_per_sec: f64,
    pub tool_calls: u64,
    pub tool_errors: u64,
    pub tool_stats: BTreeMap<String, ToolClassStats>,
    pub input_tokens: u64,
    pub cache_read_tokens: u64,
    pub cache_write_tokens: u64,
    pub cost_usd: f64,
    pub cost_cny: f64,
    pub currency: String,
    pub rate_summary: String,
}

impl TurnMetrics {
    pub fn to_value(&self) -> J {
        serde_json::to_value(self).unwrap_or_else(|_| json!({}))
    }
}

#[derive(Debug)]
struct ActiveTool {
    started_at: i64,
    category: &'static str,
    closed: bool,
}

/// Mutable per-turn accumulator.
#[derive(Debug)]
pub struct TurnMetricsTracker {
    pub session_id: String,
    pub turn_id: String,
    pub model_id: String,
    pub started_at: i64,
    updated_at: i64,
    status: String,
    first_token_at: Option<i64>,
    reasoning: HashMap<i64, i64>,
    thinking_ms: i64,
    tools: HashMap<String, ActiveTool>,
    tool_ms: i64,
    tool_calls: u64,
    tool_errors: u64,
    tool_stats: BTreeMap<String, ToolClassStats>,
    text_rows: HashMap<i64, (String, String)>,
    row_kinds: HashMap<i64, String>,
    input_tokens: u64,
    cache_read_tokens: u64,
    cache_write_tokens: u64,
    reported_output_tokens: u64,
    peak_tok_per_sec: f64,
    last_rate_at: i64,
    last_rate_tokens: u64,
    last_emit_at: i64,
}

impl TurnMetricsTracker {
    pub fn new(
        session_id: impl Into<String>,
        turn_id: impl Into<String>,
        model_id: impl Into<String>,
        now_ms: i64,
    ) -> Self {
        let mut tool_stats = BTreeMap::new();
        for category in TOOL_CATEGORIES {
            tool_stats.insert(category.to_string(), ToolClassStats::default());
        }
        Self {
            session_id: session_id.into(),
            turn_id: turn_id.into(),
            model_id: model_id.into(),
            started_at: now_ms,
            updated_at: now_ms,
            status: "running".into(),
            first_token_at: None,
            reasoning: HashMap::new(),
            thinking_ms: 0,
            tools: HashMap::new(),
            tool_ms: 0,
            tool_calls: 0,
            tool_errors: 0,
            tool_stats,
            text_rows: HashMap::new(),
            row_kinds: HashMap::new(),
            input_tokens: 0,
            cache_read_tokens: 0,
            cache_write_tokens: 0,
            reported_output_tokens: 0,
            peak_tok_per_sec: 0.0,
            last_rate_at: now_ms,
            last_rate_tokens: 0,
            last_emit_at: now_ms,
        }
    }

    pub fn is_running(&self) -> bool {
        self.status == "running"
    }

    /// Fold one `payload` (`{kind: snapshot|deltas}`) into the accumulator.
    pub fn observe(&mut self, payload: &J, now_ms: i64) {
        self.updated_at = now_ms;
        match payload.get("kind").and_then(J::as_str) {
            Some("snapshot") => self.observe_snapshot(payload.get("snapshot"), now_ms),
            _ => {
                if let Some(deltas) = payload.get("deltas").and_then(J::as_array) {
                    for delta in deltas {
                        self.observe_delta(delta, now_ms);
                    }
                }
            }
        }
        self.sample_peak(now_ms);
    }

    fn observe_snapshot(&mut self, snapshot: Option<&J>, _now_ms: i64) {
        let Some(snapshot) = snapshot else { return };
        if let Some(config) = snapshot.get("config") {
            self.read_model(config);
        }
        if let Some(rows) = snapshot
            .pointer("/rows/window")
            .and_then(J::as_array)
        {
            for row in rows {
                self.observe_row(row, self.updated_at);
            }
        }
        if let Some(usage) = snapshot.get("usage") {
            self.read_usage(usage);
        }
    }

    fn observe_delta(&mut self, delta: &J, now_ms: i64) {
        match delta.get("op").and_then(J::as_str) {
            Some("row.appended" | "row.upserted") => {
                if let Some(row) = delta.get("row") {
                    self.observe_row(row, now_ms);
                }
            }
            Some("row.delta") => {
                let Some(row_id) = delta.get("rowId").and_then(J::as_i64) else {
                    return;
                };
                let path = delta.get("path").and_then(J::as_str).unwrap_or("text");
                let Some(append) = delta.get("append").and_then(J::as_str) else {
                    return;
                };
                if !matches!(path, "text" | "output.text" | "summaryText") {
                    return;
                }
                let kind = self
                    .row_kinds
                    .get(&row_id)
                    .cloned()
                    .unwrap_or_else(|| "assistantText".to_string());
                if kind == "toolCall" {
                    return;
                }
                if kind == "assistantText" || kind == "reasoning" {
                    self.close_reasoning_at(now_ms);
                    self.note_first_token(now_ms);
                }
                let entry = self
                    .text_rows
                    .entry(row_id)
                    .or_insert_with(|| (kind.clone(), String::new()));
                entry.1.push_str(append);
            }
            Some("state.updated") => {
                if let Some(patch) = delta.get("patch") {
                    if let Some(config) = patch.get("config") {
                        self.read_model(config);
                    }
                    if let Some(usage) = patch.get("usage") {
                        self.read_usage(usage);
                    }
                    if let Some(phase) = patch.pointer("/control/phase").and_then(J::as_str) {
                        self.apply_phase(phase, now_ms);
                    }
                }
                if let Some(usage) = delta.get("usage") {
                    self.read_usage(usage);
                }
            }
            _ => {}
        }
    }

    fn apply_phase(&mut self, phase: &str, now_ms: i64) {
        match phase {
            "running" => {
                if self.status != "running" {
                    self.status = "running".into();
                }
                self.started_at = if self.started_at == 0 {
                    now_ms
                } else {
                    self.started_at
                };
            }
            "" | "draft" => {}
            _ => self.finalize(now_ms),
        }
    }

    fn observe_row(&mut self, row: &J, now_ms: i64) {
        let row_id = row.get("rowId").and_then(J::as_i64);
        if let Some(turn_id) = row.get("turnId").and_then(J::as_str) {
            if !turn_id.is_empty() && self.turn_id.is_empty() {
                self.turn_id = turn_id.to_string();
            }
        }
        let kind = row.get("kind").and_then(J::as_str).unwrap_or("");
        if kind.is_empty() {
            return;
        }
        if let Some(row_id) = row_id {
            self.row_kinds.insert(row_id, kind.to_string());
        }
        let state = row.get("state").and_then(J::as_str).unwrap_or("");
        let status = row.get("status").and_then(J::as_str).unwrap_or("");
        let streaming = matches!(state, "streaming" | "inputStreaming");

        match kind {
            "reasoning" => {
                if let Some(row_id) = row_id {
                    if streaming {
                        self.reasoning.entry(row_id).or_insert(now_ms);
                    } else {
                        self.close_reasoning_row(row_id, now_ms);
                    }
                }
                if let Some(text) = row.get("text").and_then(J::as_str) {
                    self.set_row_text(row_id, kind, text);
                }
            }
            "assistantText" => {
                self.close_reasoning_at(now_ms);
                self.note_first_token(now_ms);
                if let Some(text) = row.get("text").and_then(J::as_str) {
                    self.set_row_text(row_id, kind, text);
                }
            }
            "toolCall" => {
                self.close_reasoning_at(now_ms);
                let key = row
                    .get("toolCallId")
                    .and_then(J::as_str)
                    .filter(|value| !value.is_empty())
                    .map(String::from)
                    .or_else(|| {
                        row.get("entityId")
                            .and_then(J::as_str)
                            .filter(|value| !value.is_empty())
                            .map(String::from)
                    })
                    .or_else(|| row_id.map(|id| format!("row-{id}")))
                    .unwrap_or_default();
                if key.is_empty() {
                    return;
                }
                let final_status = matches!(status, "success" | "error" | "cancelled");
                let exists = self.tools.contains_key(&key);
                if !exists {
                    let name = row.get("toolName").and_then(J::as_str).unwrap_or("other");
                    let category = tool_category(name);
                    self.tool_calls += 1;
                    self.tool_stats
                        .entry(category.to_string())
                        .or_default()
                        .calls += 1;
                    self.tools.insert(
                        key.clone(),
                        ActiveTool {
                            started_at: now_ms,
                            category,
                            closed: false,
                        },
                    );
                }
                if final_status {
                    if status == "error" {
                        self.tool_errors += 1;
                        if let Some(tool) = self.tools.get(&key) {
                            self.tool_stats
                                .entry(tool.category.to_string())
                                .or_default()
                                .errors += 1;
                        }
                    }
                    self.close_tool(&key, now_ms);
                }
            }
            "userInput" => {}
            _ => {}
        }
    }

    fn set_row_text(&mut self, row_id: Option<i64>, kind: &str, text: &str) {
        if let Some(row_id) = row_id {
            self.text_rows
                .insert(row_id, (kind.to_string(), text.to_string()));
        }
    }

    fn note_first_token(&mut self, now_ms: i64) {
        if self.first_token_at.is_none() {
            self.first_token_at = Some(now_ms);
        }
    }

    fn close_reasoning_row(&mut self, row_id: i64, now_ms: i64) {
        if let Some(started) = self.reasoning.remove(&row_id) {
            self.thinking_ms += (now_ms - started).max(0);
        }
    }

    fn close_reasoning_at(&mut self, now_ms: i64) {
        let open: Vec<i64> = self.reasoning.keys().copied().collect();
        for row_id in open {
            self.close_reasoning_row(row_id, now_ms);
        }
    }

    fn close_tool(&mut self, key: &str, now_ms: i64) {
        if let Some(tool) = self.tools.get_mut(key) {
            if !tool.closed {
                tool.closed = true;
                self.tool_ms += (now_ms - tool.started_at).max(0);
            }
        }
    }

    fn close_all_tools(&mut self, now_ms: i64) {
        let keys: Vec<String> = self.tools.keys().cloned().collect();
        for key in keys {
            self.close_tool(&key, now_ms);
        }
    }

    fn read_model(&mut self, config: &J) {
        let model = config.get("model").and_then(J::as_str).unwrap_or("");
        let provider = config.get("provider").and_then(J::as_str).unwrap_or("");
        if !model.is_empty() {
            self.model_id = if model.contains('/') || provider.is_empty() {
                model.to_string()
            } else {
                format!("{provider}/{model}")
            };
        }
    }

    fn read_usage(&mut self, usage: &J) {
        let input = find_u64(usage, &["inputTokens", "input_tokens", "promptTokens"]).unwrap_or(0);
        let output =
            find_u64(usage, &["outputTokens", "output_tokens", "completionTokens"]).unwrap_or(0);
        let cache_read = find_u64(
            usage,
            &["cacheReadInputTokens", "cacheReadTokens", "cache_read_input_tokens"],
        )
        .unwrap_or(0);
        let cache_write = find_u64(
            usage,
            &[
                "cacheCreationInputTokens",
                "cacheWriteTokens",
                "cache_creation_input_tokens",
            ],
        )
        .unwrap_or(0);
        self.input_tokens = self.input_tokens.max(input);
        self.cache_read_tokens = self.cache_read_tokens.max(cache_read);
        self.cache_write_tokens = self.cache_write_tokens.max(cache_write);
        self.reported_output_tokens = self.reported_output_tokens.max(output);
        if output > 0 && self.first_token_at.is_none() {
            self.first_token_at = Some(self.updated_at);
        }
    }

    fn sample_peak(&mut self, now_ms: i64) {
        let tokens = self.estimated_output_tokens();
        if now_ms - self.last_rate_at < 200 {
            return;
        }
        let elapsed = now_ms - self.last_rate_at;
        let delta = tokens.saturating_sub(self.last_rate_tokens);
        if elapsed > 0 && delta > 0 {
            let rate = delta as f64 * 1000.0 / elapsed as f64;
            if rate > self.peak_tok_per_sec {
                self.peak_tok_per_sec = rate;
            }
        }
        self.last_rate_at = now_ms;
        self.last_rate_tokens = tokens;
    }

    fn estimated_output_tokens(&self) -> u64 {
        let text: u64 = self
            .text_rows
            .values()
            .filter(|(kind, _)| kind == "assistantText" || kind == "reasoning")
            .map(|(_, text)| estimate_tokens_from_text(text))
            .sum();
        text.max(self.reported_output_tokens)
    }

    fn output_chars(&self) -> u64 {
        self.text_rows
            .values()
            .filter(|(kind, _)| kind == "assistantText" || kind == "reasoning")
            .map(|(_, text)| text.chars().count() as u64)
            .sum()
    }

    fn finalize(&mut self, now_ms: i64) {
        self.close_reasoning_at(now_ms);
        self.close_all_tools(now_ms);
        self.status = "completed".into();
        self.updated_at = now_ms;
    }

    pub fn snapshot(&self, now_ms: i64) -> TurnMetrics {
        let duration_ms = (self.updated_at.max(now_ms) - self.started_at).max(0);
        let output_tokens = self.estimated_output_tokens();
        let ttft_ms = self.first_token_at.map(|at| (at - self.started_at).max(0));
        let decode_elapsed = self
            .first_token_at
            .map(|at| (self.updated_at.max(now_ms) - at).max(0))
            .unwrap_or(0);
        let tok_per_sec = if decode_elapsed > 0 {
            round1(output_tokens as f64 * 1000.0 / decode_elapsed as f64)
        } else {
            0.0
        };
        let avg_tok_per_sec = if duration_ms > 0 {
            round1(output_tokens as f64 * 1000.0 / duration_ms as f64)
        } else {
            0.0
        };
        let peak = round1(self.peak_tok_per_sec.max(if self.status == "completed" {
            avg_tok_per_sec
        } else {
            0.0
        }));
        let (cost_usd, cost_cny) = estimate_cost(
            &self.model_id,
            self.input_tokens,
            output_tokens,
            self.cache_read_tokens,
            self.cache_write_tokens,
        );
        TurnMetrics {
            session_id: self.session_id.clone(),
            turn_id: self.turn_id.clone(),
            status: self.status.clone(),
            model_id: self.model_id.clone(),
            started_at: self.started_at,
            updated_at: self.updated_at.max(now_ms),
            duration_ms,
            ttft_ms,
            thinking_ms: self.thinking_ms,
            tool_ms: self.tool_ms,
            output_chars: self.output_chars(),
            output_tokens,
            tok_per_sec,
            peak_tok_per_sec: peak,
            avg_tok_per_sec,
            tool_calls: self.tool_calls,
            tool_errors: self.tool_errors,
            tool_stats: self.tool_stats.clone(),
            input_tokens: self.input_tokens,
            cache_read_tokens: self.cache_read_tokens,
            cache_write_tokens: self.cache_write_tokens,
            cost_usd,
            cost_cny,
            currency: "USD".into(),
            rate_summary: rate_summary(
                &self.model_id,
                tok_per_sec,
                ttft_ms,
                output_tokens,
                duration_ms,
                cost_usd,
            ),
        }
    }

    /// True (and marks the slot) when a live throttle interval elapsed.
    pub fn should_emit(&mut self, now_ms: i64) -> bool {
        if now_ms - self.last_emit_at >= EMIT_INTERVAL_MS {
            self.last_emit_at = now_ms;
            true
        } else {
            false
        }
    }
}

fn round1(value: f64) -> f64 {
    (value * 10.0).round() / 10.0
}

fn find_u64(value: &J, keys: &[&str]) -> Option<u64> {
    match value {
        J::Object(object) => {
            for key in keys {
                if let Some(number) = object.get(*key).and_then(J::as_u64) {
                    return Some(number);
                }
            }
            object.values().find_map(|nested| find_u64(nested, keys))
        }
        J::Array(items) => items.iter().find_map(|nested| find_u64(nested, keys)),
        _ => None,
    }
}

fn tool_category(name: &str) -> &'static str {
    let lower = name.to_ascii_lowercase();
    if lower.starts_with("bash") || lower.contains("shell") || lower.contains("terminal") {
        "Bash"
    } else if lower.starts_with("edit") || lower.starts_with("write") || lower.contains("patch") {
        "Edit"
    } else if lower.starts_with("read") || lower.contains("view") || lower.contains("cat") {
        "Read"
    } else if lower.contains("search")
        || lower.contains("grep")
        || lower.contains("glob")
        || lower.contains("find")
        || lower.contains("web")
    {
        "Search"
    } else if lower.starts_with("agent") || lower.starts_with("task") || lower.contains("subagent")
    {
        "Agent"
    } else {
        "Other"
    }
}

/// Rough output-token estimate: ASCII ≈ 4 chars/token, non-ASCII (CJK, emoji) ≈ 1 char/token.
pub fn estimate_tokens_from_text(text: &str) -> u64 {
    let mut ascii = 0u64;
    let mut other = 0u64;
    for ch in text.chars() {
        if ch.is_ascii() {
            ascii += 1;
        } else {
            other += 1;
        }
    }
    ((ascii as f64) / 4.0).round() as u64 + other
}

fn thousands(value: u64) -> String {
    let text = value.to_string();
    let mut out = String::with_capacity(text.len() + text.len() / 3);
    for (index, ch) in text.chars().enumerate() {
        if index > 0 && (text.len() - index).is_multiple_of(3) {
            out.push(',');
        }
        out.push(ch);
    }
    out
}

fn rate_summary(
    model: &str,
    tok_per_sec: f64,
    ttft_ms: Option<i64>,
    output_tokens: u64,
    duration_ms: i64,
    cost_usd: f64,
) -> String {
    let model = if model.is_empty() { "unknown" } else { model };
    format!(
        "{} · {:.1} tok/s · TTFT {:.1}s · {} tok · {:.1}s · ~${:.4}",
        model,
        tok_per_sec,
        ttft_ms.unwrap_or(duration_ms) as f64 / 1000.0,
        thousands(output_tokens),
        duration_ms as f64 / 1000.0,
        cost_usd
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn delta(op: &str, row: J) -> J {
        json!({"op": op, "row": row})
    }

    fn row(row_id: i64, kind: &str, text: &str, state: &str, turn: &str) -> J {
        json!({
            "rowId": row_id,
            "kind": kind,
            "text": text,
            "state": state,
            "turnId": turn,
        })
    }

    fn payload(deltas: Vec<J>) -> J {
        json!({"kind": "deltas", "deltas": deltas})
    }

    #[test]
    fn tracks_ttft_rates_peak_and_final_summary() {
        let mut tracker = TurnMetricsTracker::new("s1", "t1", "deepseek-v4.1-flash", 1_000);
        tracker.observe(
            &payload(vec![
                delta("state.updated", json!({})),
                delta(
                    "row.appended",
                    row(1, "reasoning", "", "streaming", "t1"),
                ),
            ]),
            1_100,
        );
        tracker.observe(
            &payload(vec![delta(
                "row.appended",
                row(2, "assistantText", "", "streaming", "t1"),
            )]),
            1_400,
        );
        // The assistant row closed the reasoning block after 300 ms.
        assert_eq!(tracker.snapshot(1_400).thinking_ms, 300);

        tracker.observe(
            &payload(vec![json!({
                "op": "row.delta", "rowId": 2, "path": "text",
                "append": "hello world, this is a moderately long answer"
            })]),
            2_400,
        );
        tracker.observe(
            &payload(vec![json!({
                "op": "row.delta", "rowId": 2, "path": "text",
                "append": " with even more words to raise the token estimate"
            })]),
            3_400,
        );

        let live = tracker.snapshot(3_400);
        assert_eq!(live.status, "running");
        assert_eq!(live.turn_id, "t1");
        assert!(live.ttft_ms.unwrap() >= 400);
        assert!(live.tok_per_sec > 0.0, "{live:?}");
        assert!(live.peak_tok_per_sec >= live.tok_per_sec);
        assert!(live.output_tokens > 10);

        tracker.observe(
            &payload(vec![
                delta(
                    "row.upserted",
                    row(2, "assistantText", "final text", "complete", "t1"),
                ),
                json!({
                    "op": "state.updated",
                    "patch": {"control": {"phase": "completedSuccess"}}
                }),
            ]),
            4_000,
        );
        let done = tracker.snapshot(4_000);
        assert_eq!(done.status, "completed");
        assert_eq!(done.duration_ms, 3_000);
        assert!(done.rate_summary.contains("tok/s"));
        assert!(done.rate_summary.contains("TTFT"));
        assert!(done.rate_summary.contains("~$"));
        assert!(!tracker.is_running());
    }

    #[test]
    fn aggregates_tool_calls_errors_and_categories() {
        let mut tracker = TurnMetricsTracker::new("s1", "t1", "glm-5", 0);
        let tool = |id: &str, name: &str, status: &str| {
            json!({
                "rowId": 10, "kind": "toolCall", "toolCallId": id, "toolName": name,
                "status": status, "turnId": "t1"
            })
        };
        tracker.observe(
            &payload(vec![
                delta("row.appended", tool("c1", "Bash", "running")),
                delta("row.appended", tool("c2", "Edit", "running")),
                delta("row.appended", tool("c3", "Read", "running")),
                delta("row.appended", tool("c4", "WebSearch", "running")),
                delta("row.appended", tool("c5", "Agent", "running")),
                delta("row.appended", tool("c6", "UnknownTool", "running")),
            ]),
            500,
        );
        tracker.observe(
            &payload(vec![
                delta("row.upserted", tool("c1", "Bash", "success")),
                delta("row.upserted", tool("c2", "Edit", "error")),
            ]),
            1_500,
        );
        let live = tracker.snapshot(1_500);
        assert_eq!(live.tool_calls, 6);
        assert_eq!(live.tool_errors, 1);
        assert_eq!(live.tool_stats["Bash"].calls, 1);
        assert_eq!(live.tool_stats["Edit"].errors, 1);
        assert_eq!(live.tool_stats["Search"].calls, 1);
        assert_eq!(live.tool_stats["Agent"].calls, 1);
        assert_eq!(live.tool_stats["Other"].calls, 1);
        assert!(live.tool_ms >= 1_000);
        assert_eq!(live.tool_stats.len(), 6);
    }

    #[test]
    fn reads_usage_from_state_updated_and_costs_it() {
        let mut tracker = TurnMetricsTracker::new("s1", "t1", "deepseek-v4", 0);
        tracker.observe(
            &payload(vec![json!({
                "op": "state.updated",
                "patch": {"usage": {
                    "inputTokens": 1_000_000,
                    "outputTokens": 1_000_000,
                    "cacheReadInputTokens": 500_000
                }}
            })]),
            1_000,
        );
        let snapshot = tracker.snapshot(1_000);
        assert_eq!(snapshot.input_tokens, 1_000_000);
        // 500k uncached input (0.27) + 500k cache read (0.07) + 1M output (1.1) = 1.27
        assert!((snapshot.cost_usd - 1.27).abs() < 1e-6, "{}", snapshot.cost_usd);
        assert!((snapshot.cost_cny - 1.27 * 7.25).abs() < 1e-4);
    }

    #[test]
    fn token_estimator_splits_ascii_and_cjk() {
        assert_eq!(estimate_tokens_from_text("abcdefgh"), 2);
        assert_eq!(estimate_tokens_from_text("你好世界"), 4);
        assert_eq!(estimate_tokens_from_text(""), 0);
    }

    #[test]
    fn emit_throttle_is_500ms() {
        let mut tracker = TurnMetricsTracker::new("s", "t", "m", 0);
        assert!(!tracker.should_emit(499));
        assert!(tracker.should_emit(500));
        assert!(!tracker.should_emit(999));
        assert!(tracker.should_emit(1_000));
    }
}
