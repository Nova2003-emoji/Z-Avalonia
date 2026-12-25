//! Host-side automation scheduler.
//!
//! The official desktop keeps automations in `tasks-index.sqlite` (`automations` +
//! `automation_runs`) and a host scheduler creates a session when a run is due. The agent
//! itself has no `automation/*` RPC, so this module owns storage, schedule computation and
//! dispatch. Runs are dispatched through the agent's plain `session/create` + `session/send`
//! APIs; a completion watcher consumes `session/event` notifications to settle the run.

use crate::agent::AgentHandle;
use crate::hostdb;
use chrono::{Datelike, Duration as ChronoDuration, Local, NaiveDate, TimeZone, Timelike};
use rusqlite::{named_params, Connection, OptionalExtension};
use serde_json::{json, Map, Value as J};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

const AUTOMATION_LIMIT: i64 = 20;
const STALE_CLAIM_MS: i64 = 10 * 60 * 1000;

pub fn now_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

fn gen_id(prefix: &str) -> String {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    format!("{prefix}-{nanos:x}-{}", std::process::id())
}

fn as_str(value: &J, key: &str) -> Option<String> {
    value
        .get(key)
        .and_then(|v| v.as_str())
        .map(|s| s.to_string())
}

fn as_i64(value: &J, key: &str) -> Option<i64> {
    value.get(key).and_then(|v| v.as_i64())
}

fn as_bool(value: &J, key: &str) -> Option<bool> {
    value.get(key).and_then(|v| v.as_bool())
}

fn opt_json_string(value: Option<&J>) -> Option<String> {
    match value {
        Some(J::Null) | None => None,
        Some(v) => serde_json::to_string(v).ok(),
    }
}

fn opt_parse_json(value: Option<String>) -> Option<J> {
    value.and_then(|s| serde_json::from_str::<J>(&s).ok())
}

fn schedule_rule(value: &J) -> Option<J> {
    value.get("scheduleRule").filter(|v| v.is_object()).cloned()
}

// ---------------------------------------------------------------------------
// Cron / schedule-rule computation (local time)
// ---------------------------------------------------------------------------

fn parse_cron_field(field: &str, min: u32, max: u32) -> Option<Vec<u32>> {
    let mut values = Vec::new();
    for part in field.split(',') {
        let part = part.trim();
        if part.is_empty() {
            return None;
        }
        let (range, step) = match part.split_once('/') {
            Some((range, step)) => {
                let step: u32 = step.parse().ok()?;
                if step == 0 {
                    return None;
                }
                (range, step)
            }
            None => (part, 1),
        };
        let (start, end) = if range == "*" || range == "?" {
            (min, max)
        } else if let Some((a, b)) = range.split_once('-') {
            (a.parse().ok()?, b.parse().ok()?)
        } else {
            let v: u32 = range.parse().ok()?;
            (v, v)
        };
        if start < min || end > max || start > end {
            return None;
        }
        let mut v = start;
        while v <= end {
            values.push(v);
            v += step;
        }
    }
    values.sort_unstable();
    values.dedup();
    if values.is_empty() {
        None
    } else {
        Some(values)
    }
}

/// Next local-time minute matching a standard 5-field cron expression.
pub fn next_cron(expr: &str, after_ms: i64) -> Option<i64> {
    let fields: Vec<&str> = expr.split_whitespace().collect();
    if fields.len() != 5 {
        return None;
    }
    let minutes = parse_cron_field(fields[0], 0, 59)?;
    let hours = parse_cron_field(fields[1], 0, 23)?;
    let month_days = parse_cron_field(fields[2], 1, 31)?;
    let months = parse_cron_field(fields[3], 1, 12)?;
    let weekdays = parse_cron_field(fields[4], 0, 7)?
        .into_iter()
        .map(|d| if d == 7 { 0 } else { d })
        .collect::<Vec<_>>();
    let dom_restricted = fields[2] != "*" && fields[2] != "?";
    let dow_restricted = fields[4] != "*" && fields[4] != "?";
    let mut dt = Local
        .timestamp_millis_opt(after_ms)
        .single()?
        .with_second(0)?
        .with_nanosecond(0)?;
    dt += ChronoDuration::minutes(1);
    // 366 days covers all yearly cron expressions except Feb 29 edge cases.
    for _ in 0..(366 * 24 * 60) {
        let dom_ok = month_days.contains(&dt.day());
        let dow_ok = weekdays.contains(&dt.weekday().num_days_from_sunday());
        let day_ok = if dom_restricted && dow_restricted {
            dom_ok || dow_ok
        } else if dom_restricted {
            dom_ok
        } else if dow_restricted {
            dow_ok
        } else {
            true
        };
        if day_ok
            && months.contains(&dt.month())
            && hours.contains(&dt.hour())
            && minutes.contains(&dt.minute())
        {
            return Some(dt.timestamp_millis());
        }
        dt += ChronoDuration::minutes(1);
    }
    None
}

fn local_at(date: NaiveDate, hour: i64, minute: i64) -> Option<i64> {
    let naive = date.and_hms_opt(hour as u32, minute as u32, 0)?;
    Local
        .from_local_datetime(&naive)
        .earliest()
        .map(|dt| dt.timestamp_millis())
}

/// Upper bound for schedule-rule intervals of units other than `minute`. The
/// renderer caps its editor well below this; clamping here keeps hostile or
/// buggy JSON from overflowing the millisecond step arithmetic (or spinning
/// through decades of dates).
const MAX_SCHEDULE_INTERVAL: i64 = 10_000;

/// `minute` intervals may legitimately exceed [`MAX_SCHEDULE_INTERVAL`]:
/// `create` accepts `delayMinutes` in `1..=525_600` and stores it verbatim as
/// a minute interval, and the renderer (`computeScheduleRuleNextRunAt` only
/// enforces `interval >= 1` for minute rules) does the same. Recomputing such a
/// stored rule (restart/update) must not shorten the schedule, so minutes are
/// capped at the same range `create` validates instead.
const MAX_MINUTE_SCHEDULE_INTERVAL: i64 = 525_600;

fn rule_interval(rule: &J) -> i64 {
    let max = match rule.get("unit").and_then(|v| v.as_str()) {
        Some("minute") => MAX_MINUTE_SCHEDULE_INTERVAL,
        _ => MAX_SCHEDULE_INTERVAL,
    };
    rule.get("interval")
        .and_then(|v| v.as_i64())
        .unwrap_or(1)
        .clamp(1, max)
}

fn next_schedule_rule(rule: &J, after_ms: i64) -> Option<i64> {
    let unit = rule.get("unit").and_then(|v| v.as_str())?;
    let interval = rule_interval(rule);
    let hour = rule.get("hour").and_then(|v| v.as_i64()).unwrap_or(0);
    let minute = rule.get("minute").and_then(|v| v.as_i64()).unwrap_or(0);
    let anchor = rule
        .get("anchorAt")
        .and_then(|v| v.as_i64())
        .unwrap_or(after_ms);
    let anchor_dt = Local.timestamp_millis_opt(anchor).single()?;
    match unit {
        "minute" => {
            let step = interval.checked_mul(60 * 1000)?;
            let k = after_ms.checked_sub(anchor)?.max(0) / step + 1;
            anchor.checked_add(k.checked_mul(step)?)
        }
        "hourly" => {
            let base = anchor_dt
                .with_minute(minute as u32)?
                .with_second(0)?
                .with_nanosecond(0)?;
            let base_ms = base.timestamp_millis();
            let step = interval.checked_mul(3600 * 1000)?;
            let k = after_ms.checked_sub(base_ms)?.max(0) / step + 1;
            base_ms.checked_add(k.checked_mul(step)?)
        }
        "daily" => {
            let mut date = anchor_dt.date_naive();
            for _ in 0..36_600 {
                if let Some(candidate) = local_at(date, hour, minute) {
                    if candidate > after_ms {
                        return Some(candidate);
                    }
                }
                date = date.checked_add_signed(ChronoDuration::days(interval))?;
            }
            None
        }
        "weekly" => {
            let mut weekdays: Vec<i64> = rule
                .get("weekdays")
                .and_then(|v| v.as_array())
                .map(|a| a.iter().filter_map(|v| v.as_i64()).collect())
                .unwrap_or_default();
            if weekdays.is_empty() {
                weekdays.push(1);
            }
            weekdays.sort_unstable();
            let anchor_date = anchor_dt.date_naive();
            let monday = anchor_date
                - ChronoDuration::days(anchor_date.weekday().num_days_from_monday() as i64);
            for week in 0..5_220i64 {
                // Collect every selected weekday for this week and return the earliest one.
                // Returning the first enumerated weekday would prefer Sunday (0) over an
                // earlier Monday run in the same week.
                let mut best: Option<i64> = None;
                for wd in &weekdays {
                    // 0=Sunday in the rule; weekday() is 0=Monday.
                    let offset = (*wd + 6).rem_euclid(7);
                    let days = week
                        .checked_mul(7)?
                        .checked_mul(interval)?
                        .checked_add(offset)?;
                    let date = monday.checked_add_signed(ChronoDuration::days(days))?;
                    if let Some(candidate) = local_at(date, hour, minute) {
                        if candidate > after_ms
                            && best.map(|current| candidate < current).unwrap_or(true)
                        {
                            best = Some(candidate);
                        }
                    }
                }
                if let Some(candidate) = best {
                    return Some(candidate);
                }
            }
            None
        }
        "monthly" => {
            let mut month_days: Vec<i64> = rule
                .get("monthDays")
                .and_then(|v| v.as_array())
                .map(|a| a.iter().filter_map(|v| v.as_i64()).collect())
                .unwrap_or_default();
            let mode = rule
                .get("monthlyMode")
                .and_then(|v| v.as_str())
                .unwrap_or("date");
            // Absolute month index so adding huge intervals cannot loop and so
            // year/month normalization is a single division instead of a
            // `while month >= 12` walk.
            let mut abs_month = anchor_dt.year() as i64 * 12 + anchor_dt.month0() as i64;
            for _ in 0..1_200 {
                let year = abs_month.div_euclid(12) as i32;
                let month = abs_month.rem_euclid(12) as u32;
                if mode == "weekday" {
                    let wd = rule
                        .get("weekdays")
                        .and_then(|v| v.as_array())
                        .and_then(|a| a.first())
                        .and_then(|v| v.as_i64())
                        .unwrap_or(1);
                    let first = NaiveDate::from_ymd_opt(year, month + 1, 1)?;
                    let offset = (wd - first.weekday().num_days_from_sunday() as i64).rem_euclid(7);
                    let date = first + ChronoDuration::days(offset);
                    if let Some(candidate) = local_at(date, hour, minute) {
                        if candidate > after_ms {
                            return Some(candidate);
                        }
                    }
                } else {
                    if month_days.is_empty() {
                        month_days.push(1);
                    }
                    for day in &month_days {
                        if let Some(date) = NaiveDate::from_ymd_opt(year, month + 1, *day as u32) {
                            if let Some(candidate) = local_at(date, hour, minute) {
                                if candidate > after_ms {
                                    return Some(candidate);
                                }
                            }
                        }
                    }
                }
                abs_month = abs_month.checked_add(interval)?;
            }
            None
        }
        "yearly" => {
            let month = rule
                .get("months")
                .and_then(|v| v.as_array())
                .and_then(|a| a.first())
                .and_then(|v| v.as_i64())
                .unwrap_or(anchor_dt.month() as i64);
            let day = rule
                .get("monthDays")
                .and_then(|v| v.as_array())
                .and_then(|a| a.first())
                .and_then(|v| v.as_i64())
                .unwrap_or(anchor_dt.day() as i64);
            let mut year = anchor_dt.year() as i64;
            for _ in 0..400 {
                // Chrono only accepts i32 years; skip out-of-range steps instead
                // of letting `year as i32` wrap.
                if let Ok(y) = i32::try_from(year) {
                    if let Some(date) = NaiveDate::from_ymd_opt(y, month as u32, day as u32) {
                        if let Some(candidate) = local_at(date, hour, minute) {
                            if candidate > after_ms {
                                return Some(candidate);
                            }
                        }
                    }
                }
                year = year.checked_add(interval)?;
            }
            None
        }
        _ => None,
    }
}

fn next_after(automation: &J, after_ms: i64) -> Option<i64> {
    if let Some(rule) = automation.get("scheduleRule").filter(|v| v.is_object()) {
        return next_schedule_rule(rule, after_ms);
    }
    let cron = automation
        .get("cronExpr")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    if cron.trim().is_empty() {
        None
    } else {
        next_cron(cron, after_ms)
    }
}

/// Compute the next run and lifecycle status after the current run.
fn next_run_plan(automation: &J, now: i64) -> (Option<i64>, String) {
    let recurring = automation
        .get("recurring")
        .and_then(|v| v.as_bool())
        .unwrap_or(true);
    let run_count = automation
        .get("runCount")
        .and_then(|v| v.as_i64())
        .unwrap_or(0);
    let max_runs = automation.get("maxRuns").and_then(|v| v.as_i64());
    if !recurring || max_runs.map(|max| run_count + 1 >= max).unwrap_or(false) {
        return (None, "completed".into());
    }
    let next = next_after(automation, now);
    if let (Some(end_at), Some(next_at)) = (as_i64(automation, "endAt"), next) {
        if next_at > end_at {
            return (None, "completed".into());
        }
    }
    (
        next,
        if next.is_some() {
            "active"
        } else {
            "completed"
        }
        .into(),
    )
}

// ---------------------------------------------------------------------------
// Row mapping
// ---------------------------------------------------------------------------

fn row_to_automation(row: &rusqlite::Row<'_>) -> rusqlite::Result<J> {
    let get_str = |name: &str| row.get::<_, Option<String>>(name).unwrap_or(None);
    let get_i64 = |name: &str| row.get::<_, Option<i64>>(name).unwrap_or(None);
    let get_bool = |name: &str| row.get::<_, Option<i64>>(name).unwrap_or(None).unwrap_or(0) != 0;
    let mut out = Map::new();
    out.insert(
        "automationId".into(),
        json!(get_str("automation_id").unwrap_or_default()),
    );
    out.insert("title".into(), json!(get_str("title").unwrap_or_default()));
    out.insert(
        "cronExpr".into(),
        json!(get_str("cron_expr").unwrap_or_default()),
    );
    out.insert(
        "prompt".into(),
        json!(get_str("prompt").unwrap_or_default()),
    );
    out.insert(
        "workspaceKey".into(),
        json!(get_str("workspace_key").unwrap_or_default()),
    );
    out.insert(
        "workspacePath".into(),
        json!(get_str("workspace_path").unwrap_or_default()),
    );
    if let Some(identity) = get_str("workspace_identity") {
        out.insert("workspaceIdentity".into(), json!(identity));
    }
    if let Some(project_id) = get_str("project_id") {
        out.insert("projectId".into(), json!(project_id));
    }
    if let Some(host_id) = get_str("host_id") {
        out.insert("hostId".into(), json!(host_id));
    }
    if let Some(target) = get_str("target_task_id") {
        if !target.is_empty() {
            out.insert("targetTaskId".into(), json!(target));
        }
    }
    if let Some(raw) = get_str("additional_directories") {
        if let Some(parsed) = serde_json::from_str::<J>(&raw)
            .ok()
            .filter(|v| v.is_array())
        {
            out.insert("additionalDirectories".into(), parsed);
        }
    }
    out.insert(
        "locationKind".into(),
        json!(get_str("location_kind").unwrap_or_else(|| "local".into())),
    );
    out.insert("recurring".into(), json!(get_bool("recurring")));
    if let Some(max_runs) = get_i64("max_runs") {
        out.insert("maxRuns".into(), json!(max_runs));
    }
    if let Some(end_at) = get_i64("end_at") {
        out.insert("endAt".into(), json!(end_at));
    }
    if let Some(selection) = opt_parse_json(get_str("model_selection")) {
        out.insert("modelSelection".into(), selection);
    }
    if let Some(mode) = get_str("mode") {
        out.insert("mode".into(), json!(mode));
    }
    if let Some(rule) = opt_parse_json(get_str("schedule_rule")) {
        out.insert("scheduleRule".into(), rule);
    }
    if get_bool("schedule_edited_by_user") {
        out.insert("scheduleEditedByUser".into(), json!(true));
    }
    out.insert("runCount".into(), json!(get_i64("run_count").unwrap_or(0)));
    out.insert("enabled".into(), json!(get_bool("enabled")));
    out.insert(
        "lifecycleStatus".into(),
        json!(get_str("lifecycle_status").unwrap_or_else(|| "active".into())),
    );
    if let Some(next) = get_i64("next_run_at") {
        out.insert("nextRunAt".into(), json!(next));
    }
    if let Some(last) = get_i64("last_run_at") {
        out.insert("lastRunAt".into(), json!(last));
    }
    out.insert(
        "dispatchStatus".into(),
        json!(get_str("dispatch_status").unwrap_or_else(|| "idle".into())),
    );
    out.insert(
        "dispatchAttempts".into(),
        json!(get_i64("dispatch_attempts").unwrap_or(0)),
    );
    if let Some(retry) = get_i64("retry_at") {
        out.insert("retryAt".into(), json!(retry));
    }
    if let Some(error) = get_str("last_error") {
        out.insert("lastError".into(), json!(error));
    }
    out.insert(
        "createdAt".into(),
        json!(get_i64("created_at").unwrap_or(0)),
    );
    out.insert(
        "updatedAt".into(),
        json!(get_i64("updated_at").unwrap_or(0)),
    );
    Ok(J::Object(out))
}

fn row_to_run(row: &rusqlite::Row<'_>) -> rusqlite::Result<J> {
    let get_str = |name: &str| row.get::<_, Option<String>>(name).unwrap_or(None);
    let get_i64 = |name: &str| row.get::<_, Option<i64>>(name).unwrap_or(None);
    let mut out = Map::new();
    out.insert("runId".into(), json!(get_str("run_id").unwrap_or_default()));
    out.insert(
        "automationId".into(),
        json!(get_str("automation_id").unwrap_or_default()),
    );
    out.insert(
        "workspaceKey".into(),
        json!(get_str("workspace_key").unwrap_or_default()),
    );
    if let Some(scheduled) = get_i64("scheduled_at") {
        out.insert("scheduledAt".into(), json!(scheduled));
    }
    out.insert(
        "trigger".into(),
        json!(get_str("trigger").unwrap_or_else(|| "schedule".into())),
    );
    if let Some(selection) = opt_parse_json(get_str("model_selection")) {
        out.insert("modelSelection".into(), selection);
    }
    out.insert(
        "dispatchStatus".into(),
        json!(get_str("dispatch_status").unwrap_or_else(|| "claimed".into())),
    );
    if let Some(outcome) = get_str("outcome") {
        out.insert("outcome".into(), json!(outcome));
    }
    if let Some(session_id) = get_str("session_id") {
        out.insert("sessionId".into(), json!(session_id));
    }
    if let Some(error) = get_str("error") {
        out.insert("error".into(), json!(error));
    }
    out.insert("attempts".into(), json!(get_i64("attempts").unwrap_or(0)));
    out.insert(
        "createdAt".into(),
        json!(get_i64("created_at").unwrap_or(0)),
    );
    out.insert(
        "updatedAt".into(),
        json!(get_i64("updated_at").unwrap_or(0)),
    );
    Ok(J::Object(out))
}

fn open(home: &Path) -> Result<Connection, String> {
    let conn = hostdb::open(home)?;
    // Newer desktop builds add these columns to the base automation table.
    for (name, ty) in [
        ("project_id", "TEXT"),
        ("host_id", "TEXT"),
        ("additional_directories", "TEXT"),
    ] {
        let exists = conn
            .prepare("PRAGMA table_info(automations)")
            .ok()
            .and_then(|mut stmt| {
                stmt.query_map([], |r| r.get::<_, String>(1))
                    .ok()
                    .map(|rows| rows.flatten().any(|c| c == name))
            })
            .unwrap_or(false);
        if !exists {
            let _ = conn.execute(
                &format!("ALTER TABLE automations ADD COLUMN {name} {ty}"),
                [],
            );
        }
    }
    Ok(conn)
}

// ---------------------------------------------------------------------------
// Storage API
// ---------------------------------------------------------------------------

fn workspace_filter_ok(automation: &J, req: Option<&J>) -> bool {
    let Some(req) = req else { return true };
    let path = req.get("workspacePath").and_then(|v| v.as_str());
    match path {
        Some(path) if !path.is_empty() => {
            automation.get("workspacePath").and_then(|v| v.as_str()) == Some(path)
        }
        _ => true,
    }
}

pub fn list(home: &Path, req: Option<&J>) -> Result<Vec<J>, String> {
    let conn = open(home)?;
    let mut stmt = conn
        .prepare("SELECT * FROM automations ORDER BY created_at DESC")
        .map_err(|e| e.to_string())?;
    let rows = stmt
        .query_map([], row_to_automation)
        .map_err(|e| e.to_string())?;
    let mut out = Vec::new();
    for row in rows.flatten() {
        if workspace_filter_ok(&row, req) {
            out.push(row);
        }
    }
    Ok(out)
}

fn find_id(home: &Path, id: &str) -> Result<Option<J>, String> {
    let conn = open(home)?;
    let row = conn
        .query_row(
            "SELECT * FROM automations WHERE automation_id = ?1",
            [id],
            row_to_automation,
        )
        .optional()
        .map_err(|e| e.to_string())?;
    Ok(row)
}

pub fn create(home: &Path, req: &J, default_workspace: &Path) -> Result<J, String> {
    let conn = open(home)?;
    let count: i64 = conn
        .query_row("SELECT COUNT(*) FROM automations", [], |r| r.get(0))
        .unwrap_or(0);
    if count >= AUTOMATION_LIMIT {
        return Err(format!(
            "[automation-limit] At most {AUTOMATION_LIMIT} automations may be retained."
        ));
    }
    let now = now_ms();
    let workspace_path = as_str(req, "workspacePath")
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| default_workspace.to_string_lossy().to_string());
    let workspace_identity = as_str(req, "workspaceIdentity").filter(|s| !s.trim().is_empty());
    let workspace_key = workspace_identity
        .clone()
        .unwrap_or_else(|| workspace_path.clone());
    let recurring = as_bool(req, "recurring").unwrap_or(true);
    let relative_delay = as_i64(req, "relativeDelayMinutes");
    let mut schedule_rule_value = schedule_rule(req);
    let mut cron_expr = as_str(req, "cronExpr").unwrap_or_default();
    let mut next_run_at: Option<i64>;
    let mut lifecycle = "active".to_string();
    if let Some(delay) = relative_delay {
        if !(1..=525_600).contains(&delay) {
            return Err("delayMinutes must be an integer between 1 and 525600".into());
        }
        if recurring {
            return Err("Relative-delay automations must set recurring=false".into());
        }
        if as_i64(req, "maxRuns").is_some() {
            return Err("Relative-delay automations cannot set maxRuns".into());
        }
        if schedule_rule_value.is_some() {
            return Err("Cannot submit both delayMinutes and scheduleRule".into());
        }
        let anchor = Local
            .timestamp_millis_opt(now)
            .single()
            .unwrap_or_else(Local::now);
        schedule_rule_value = Some(json!({
            "unit": "minute",
            "interval": delay,
            "hour": anchor.hour(),
            "minute": anchor.minute(),
            "anchorAt": now,
        }));
        cron_expr = format!("{} {} * * *", anchor.minute(), anchor.hour());
        next_run_at = Some(now + delay * 60_000);
    } else {
        if let Some(rule) = schedule_rule_value.as_mut() {
            if rule.get("anchorAt").and_then(|v| v.as_i64()).is_none() {
                rule["anchorAt"] = json!(now);
            }
            if next_schedule_rule(rule, now).is_none() {
                return Err("Invalid schedule rule".into());
            }
        }
        if schedule_rule_value.is_none() {
            if cron_expr.trim().is_empty() {
                cron_expr = "* * * * *".into();
            }
            if next_cron(&cron_expr, now).is_none() {
                return Err(format!("Invalid cron expression: {cron_expr}"));
            }
        }
        next_run_at = next_after(
            &json!({"cronExpr": cron_expr, "scheduleRule": schedule_rule_value}),
            now,
        );
    }
    if let (Some(end_at), Some(next_at)) = (as_i64(req, "endAt"), next_run_at) {
        if next_at > end_at {
            next_run_at = None;
            lifecycle = "completed".into();
        }
    }
    let id = gen_id("automation");
    let title = as_str(req, "title").unwrap_or_default();
    let prompt = as_str(req, "prompt").unwrap_or_default();
    let mode = as_str(req, "mode");
    let model_selection = opt_json_string(req.get("modelSelection"));
    let schedule_rule_json = schedule_rule_value
        .as_ref()
        .and_then(|v| serde_json::to_string(v).ok());
    conn.execute(
        "INSERT INTO automations (
          automation_id,title,cron_expr,prompt,mode,model_selection,
          workspace_key,workspace_path,workspace_identity,project_id,host_id,
          additional_directories,location_kind,recurring,max_runs,end_at,schedule_rule,
          schedule_edited_by_user,run_count,scheduled_run_count,enabled,lifecycle_status,
          next_run_at,running,dispatch_status,dispatch_attempts,created_at,updated_at
        ) VALUES (
          @id,@title,@cron,@prompt,@mode,@selection,
          @workspace_key,@workspace_path,@workspace_identity,@project_id,@host_id,
          @additional_directories,'local',@recurring,@max_runs,@end_at,@rule,
          @edited,0,0,@enabled,@lifecycle,
          @next_run,0,'idle',0,@now,@now
        )",
        named_params! {
            "@id": id,
            "@title": title,
            "@cron": cron_expr,
            "@prompt": prompt,
            "@mode": mode,
            "@selection": model_selection,
            "@workspace_key": workspace_key,
            "@workspace_path": workspace_path,
            "@workspace_identity": workspace_identity,
            "@project_id": as_str(req, "projectId"),
            "@host_id": as_str(req, "hostId"),
            "@additional_directories": opt_json_string(req.get("additionalDirectories")),
            "@recurring": if recurring { 1 } else { 0 },
            "@max_runs": as_i64(req, "maxRuns"),
            "@end_at": as_i64(req, "endAt"),
            "@rule": schedule_rule_json,
            "@edited": if as_bool(req, "scheduleEditedByUser").unwrap_or(false) { 1 } else { 0 },
            "@enabled": if lifecycle == "active" { 1 } else { 0 },
            "@lifecycle": lifecycle,
            "@next_run": next_run_at,
            "@now": now,
        },
    )
    .map_err(|e| e.to_string())?;
    find_id(home, &id)?.ok_or_else(|| "automation.create: row missing".into())
}

pub fn update(home: &Path, req: &J) -> Result<Option<J>, String> {
    let id = as_str(req, "automationId").ok_or("automation.not-found")?;
    let Some(mut current) = find_id(home, &id)? else {
        return Ok(None);
    };
    let now = now_ms();
    for key in [
        "title",
        "prompt",
        "cronExpr",
        "mode",
        "workspacePath",
        "workspaceIdentity",
    ] {
        if let Some(value) = req.get(key) {
            current[key] = value.clone();
        }
    }
    if req.get("mode").map(|v| v.is_null()).unwrap_or(false) {
        current.as_object_mut().map(|o| o.remove("mode"));
    }
    if let Some(value) = req.get("modelSelection") {
        current["modelSelection"] = value.clone();
    }
    if let Some(value) = req.get("recurring") {
        current["recurring"] = value.clone();
    }
    if let Some(value) = req.get("maxRuns") {
        if value.is_null() {
            current.as_object_mut().map(|o| o.remove("maxRuns"));
        } else {
            current["maxRuns"] = value.clone();
        }
    }
    if let Some(value) = req.get("endAt") {
        if value.is_null() {
            current.as_object_mut().map(|o| o.remove("endAt"));
        } else {
            current["endAt"] = value.clone();
        }
    }
    if let Some(value) = req.get("scheduleRule") {
        if value.is_null() {
            current.as_object_mut().map(|o| o.remove("scheduleRule"));
        } else if value.is_object() {
            let mut rule = value.clone();
            if rule.get("anchorAt").and_then(|v| v.as_i64()).is_none() {
                rule["anchorAt"] = json!(now);
            }
            if next_schedule_rule(&rule, now).is_none() {
                return Err("Invalid schedule rule".into());
            }
            current["scheduleRule"] = rule;
        }
    }
    if let Some(value) = req.get("scheduleEditedByUser") {
        current["scheduleEditedByUser"] = value.clone();
    }
    if let Some(cron) = current.get("cronExpr").and_then(|v| v.as_str()) {
        if current.get("scheduleRule").is_none()
            && !cron.trim().is_empty()
            && next_cron(cron, now).is_none()
        {
            return Err(format!("Invalid cron expression: {cron}"));
        }
    }
    let run_count = current
        .get("runCount")
        .and_then(|v| v.as_i64())
        .unwrap_or(0);
    let (next_run, lifecycle) = if current
        .get("recurring")
        .and_then(|v| v.as_bool())
        .unwrap_or(true)
        || run_count == 0
    {
        next_run_plan(&current, now)
    } else {
        (None, "completed".into())
    };
    // Preserve an active schedule when the update is only a title/prompt change.
    let schedule_changed = req.get("cronExpr").is_some()
        || req.get("scheduleRule").is_some()
        || req.get("recurring").is_some()
        || req.get("maxRuns").is_some()
        || req.get("endAt").is_some();
    let (next_run, lifecycle) = if schedule_changed {
        (next_run, lifecycle)
    } else {
        (
            as_i64(&current, "nextRunAt"),
            as_str(&current, "lifecycleStatus").unwrap_or_else(|| "active".into()),
        )
    };
    let enabled = if lifecycle == "active" {
        current
            .get("enabled")
            .and_then(|v| v.as_bool())
            .unwrap_or(true)
    } else {
        false
    };
    let workspace_key = current
        .get("workspaceIdentity")
        .and_then(|v| v.as_str())
        .map(String::from)
        .or_else(|| as_str(&current, "workspacePath"))
        .unwrap_or_default();
    conn_execute_update(
        home,
        &current,
        &workspace_key,
        next_run,
        &lifecycle,
        enabled,
        now,
    )?;
    find_id(home, &id)
}

fn conn_execute_update(
    home: &Path,
    a: &J,
    workspace_key: &str,
    next_run: Option<i64>,
    lifecycle: &str,
    enabled: bool,
    now: i64,
) -> Result<(), String> {
    let conn = open(home)?;
    conn.execute(
        "UPDATE automations SET
          title=@title,cron_expr=@cron,prompt=@prompt,mode=@mode,model_selection=@selection,
          workspace_key=@workspace_key,workspace_path=@workspace_path,
          workspace_identity=@workspace_identity,project_id=@project_id,host_id=@host_id,
          additional_directories=@additional_directories,recurring=@recurring,
          max_runs=@max_runs,end_at=@end_at,schedule_rule=@rule,
          schedule_edited_by_user=@edited,enabled=@enabled,lifecycle_status=@lifecycle,
          next_run_at=@next_run,updated_at=@now
        WHERE automation_id=@id",
        named_params! {
            "@id": as_str(a, "automationId").unwrap_or_default(),
            "@title": as_str(a, "title").unwrap_or_default(),
            "@cron": as_str(a, "cronExpr").unwrap_or_default(),
            "@prompt": as_str(a, "prompt").unwrap_or_default(),
            "@mode": as_str(a, "mode"),
            "@selection": opt_json_string(a.get("modelSelection")),
            "@workspace_key": workspace_key,
            "@workspace_path": as_str(a, "workspacePath").unwrap_or_default(),
            "@workspace_identity": as_str(a, "workspaceIdentity"),
            "@project_id": as_str(a, "projectId"),
            "@host_id": as_str(a, "hostId"),
            "@additional_directories": opt_json_string(a.get("additionalDirectories")),
            "@recurring": if a.get("recurring").and_then(|v| v.as_bool()).unwrap_or(true) { 1 } else { 0 },
            "@max_runs": as_i64(a, "maxRuns"),
            "@end_at": as_i64(a, "endAt"),
            "@rule": opt_json_string(a.get("scheduleRule")),
            "@edited": if a.get("scheduleEditedByUser").and_then(|v| v.as_bool()).unwrap_or(false) { 1 } else { 0 },
            "@enabled": if enabled { 1 } else { 0 },
            "@lifecycle": lifecycle,
            "@next_run": next_run,
            "@now": now,
        },
    )
    .map_err(|e| e.to_string())?;
    Ok(())
}

pub fn delete(home: &Path, id: &str, req: Option<&J>) -> Result<bool, String> {
    let Some(current) = find_id(home, id)? else {
        return Ok(false);
    };
    if !workspace_filter_ok(&current, req) {
        return Ok(false);
    }
    let conn = open(home)?;
    conn.execute("DELETE FROM automation_runs WHERE automation_id = ?1", [id])
        .map_err(|e| e.to_string())?;
    let changed = conn
        .execute("DELETE FROM automations WHERE automation_id = ?1", [id])
        .map_err(|e| e.to_string())?;
    Ok(changed > 0)
}

pub fn set_enabled(
    home: &Path,
    id: &str,
    enabled: bool,
    req: Option<&J>,
) -> Result<Option<J>, String> {
    let Some(current) = find_id(home, id)? else {
        return Ok(None);
    };
    if !workspace_filter_ok(&current, req) {
        return Ok(None);
    }
    let now = now_ms();
    let (next_run, lifecycle) = if enabled {
        next_run_plan(&current, now)
    } else {
        (as_i64(&current, "nextRunAt"), "paused".into())
    };
    let conn = open(home)?;
    conn.execute(
        "UPDATE automations SET enabled=@enabled,lifecycle_status=@lifecycle,
          next_run_at=@next,retry_at=NULL,updated_at=@now WHERE automation_id=@id",
        named_params! {
            "@id": id,
            "@enabled": if enabled { 1 } else { 0 },
            "@lifecycle": lifecycle,
            "@next": next_run,
            "@now": now,
        },
    )
    .map_err(|e| e.to_string())?;
    find_id(home, id)
}

pub fn restart(home: &Path, id: &str, req: Option<&J>) -> Result<Option<J>, String> {
    let Some(current) = find_id(home, id)? else {
        return Ok(None);
    };
    if !workspace_filter_ok(&current, req) {
        return Ok(None);
    }
    let now = now_ms();
    let next = next_after(&current, now);
    let conn = open(home)?;
    conn.execute(
        "UPDATE automations SET lifecycle_status='active',enabled=1,run_count=0,
          scheduled_run_count=0,dispatch_attempts=0,retry_at=NULL,dispatch_status='idle',
          running=0,claimed_at=NULL,next_run_at=@next,last_error=NULL,updated_at=@now
        WHERE automation_id=@id",
        named_params! { "@id": id, "@next": next, "@now": now },
    )
    .map_err(|e| e.to_string())?;
    find_id(home, id)
}

fn claim_automation(
    conn: &Connection,
    a: &J,
    now: i64,
    trigger: &str,
    scheduled_at: Option<i64>,
) -> Result<Option<J>, String> {
    let id = as_str(a, "automationId").unwrap_or_default();
    let changed = conn
        .execute(
            "UPDATE automations SET running=1,claimed_at=@now,dispatch_status='claimed',
              updated_at=@now
             WHERE automation_id=@id AND running=0",
            named_params! { "@id": id, "@now": now },
        )
        .map_err(|e| e.to_string())?;
    if changed != 1 {
        return Ok(None);
    }
    let run_id = gen_id("automation-run");
    let workspace_key = as_str(a, "workspaceKey").unwrap_or_default();
    let selection = opt_json_string(a.get("modelSelection"));
    conn.execute(
        "INSERT INTO automation_runs (
          run_id,automation_id,workspace_key,scheduled_at,trigger,model_selection,
          dispatch_status,attempts,created_at,updated_at
        ) VALUES (@run_id,@automation_id,@workspace_key,@scheduled_at,@trigger,@selection,
          'claimed',1,@now,@now)",
        named_params! {
            "@run_id": run_id,
            "@automation_id": id,
            "@workspace_key": workspace_key,
            "@scheduled_at": scheduled_at,
            "@trigger": trigger,
            "@selection": selection,
            "@now": now,
        },
    )
    .map_err(|e| e.to_string())?;
    Ok(Some(json!({
        "runId": run_id,
        "automationId": id,
        "workspaceKey": workspace_key,
        "scheduledAt": scheduled_at,
        "trigger": trigger,
        "dispatchStatus": "claimed",
        "attempts": 1,
        "createdAt": now,
        "updatedAt": now,
    })))
}

pub fn claim_manual(
    home: &Path,
    id: &str,
    req: Option<&J>,
    now: i64,
) -> Result<Option<(J, J)>, String> {
    let Some(current) = find_id(home, id)? else {
        return Ok(None);
    };
    if !workspace_filter_ok(&current, req) {
        return Ok(None);
    }
    let mut conn = open(home)?;
    let tx = conn.transaction().map_err(|e| e.to_string())?;
    let stale = now - STALE_CLAIM_MS;
    let _ = tx.execute(
        "UPDATE automations SET running=0,claimed_at=NULL WHERE running=1 AND claimed_at<=?1",
        [stale],
    );
    let tx = tx;
    let run = claim_automation(&tx, &current, now, "manual", None)?;
    tx.commit().map_err(|e| e.to_string())?;
    match run {
        Some(run) => Ok(Some((current, run))),
        None => Ok(None),
    }
}

pub fn claim_due(home: &Path, now: i64) -> Result<Vec<(J, J)>, String> {
    let mut conn = open(home)?;
    let tx = conn.transaction().map_err(|e| e.to_string())?;
    let stale = now - STALE_CLAIM_MS;
    let _ = tx.execute(
        "UPDATE automations SET lifecycle_status='completed',enabled=0,next_run_at=NULL,
           retry_at=NULL,running=0,claimed_at=NULL,updated_at=?1
         WHERE enabled=1 AND end_at IS NOT NULL AND end_at<?1",
        [now],
    );
    let _ = tx.execute(
        "UPDATE automations SET running=0,claimed_at=NULL WHERE running=1 AND claimed_at<=?1",
        [stale],
    );
    let rows = {
        let mut stmt = tx
            .prepare(
                "SELECT * FROM automations
                 WHERE enabled=1 AND running=0
                   AND ((retry_at IS NOT NULL AND retry_at<=@now)
                     OR (retry_at IS NULL AND next_run_at IS NOT NULL AND next_run_at<=@now))
                 ORDER BY COALESCE(retry_at,next_run_at),created_at",
            )
            .map_err(|e| e.to_string())?;
        let mapped = stmt
            .query_map(named_params! { "@now": now }, row_to_automation)
            .map_err(|e| e.to_string())?;
        mapped.flatten().collect::<Vec<_>>()
    };
    let tx = tx;
    let mut out = Vec::new();
    for row in rows {
        let scheduled = as_i64(&row, "retryAt").or_else(|| as_i64(&row, "nextRunAt"));
        if let Some(run) = claim_automation(&tx, &row, now, "schedule", scheduled)? {
            out.push((row, run));
        }
    }
    tx.commit().map_err(|e| e.to_string())?;
    Ok(out)
}

pub fn list_runs(home: &Path, id: &str, req: Option<&J>) -> Result<Vec<J>, String> {
    let Some(current) = find_id(home, id)? else {
        return Ok(Vec::new());
    };
    if !workspace_filter_ok(&current, req) {
        return Ok(Vec::new());
    }
    let conn = open(home)?;
    let mut stmt = conn
        .prepare("SELECT * FROM automation_runs WHERE automation_id=?1 ORDER BY created_at DESC")
        .map_err(|e| e.to_string())?;
    let rows = stmt
        .query_map([id], row_to_run)
        .map_err(|e| e.to_string())?;
    Ok(rows.flatten().collect())
}

pub fn delete_run(home: &Path, run_id: &str) -> Result<(), String> {
    let conn = open(home)?;
    conn.execute("DELETE FROM automation_runs WHERE run_id=?1", [run_id])
        .map_err(|e| e.to_string())?;
    Ok(())
}

pub fn get_run(home: &Path, run_id: &str) -> Result<Option<J>, String> {
    let conn = open(home)?;
    conn.query_row(
        "SELECT * FROM automation_runs WHERE run_id = ?1",
        [run_id],
        row_to_run,
    )
    .optional()
    .map_err(|e| e.to_string())
}

/// Drop claims left behind by a previous host process.
///
/// A claim (`running=1`) is owned by exactly one in-flight dispatcher. hostd holds the profile
/// instance lock, so at startup no dispatch of ours can be in flight: every `running` row and
/// every `claimed`/`running` run row belongs to a process that is gone. Resetting them here keeps
/// a restart from parking an automation in a stale `running` state until `STALE_CLAIM_MS`
/// elapses (and never at all for manual runs, which have no retry).
pub fn recover_stale_runs(home: &Path) -> Result<usize, String> {
    let conn = open(home)?;
    let now = now_ms();
    let recovered = conn
        .execute(
            "UPDATE automations SET running=0,claimed_at=NULL,
               dispatch_status=CASE WHEN dispatch_status='claimed' THEN 'interrupted'
                                    ELSE dispatch_status END,
               updated_at=@now
             WHERE running=1",
            named_params! { "@now": now },
        )
        .map_err(|e| e.to_string())?;
    conn.execute(
        "UPDATE automation_runs SET dispatch_status='interrupted',
           outcome=CASE WHEN outcome IS NULL OR outcome='running' THEN 'interrupted'
                        ELSE outcome END,
           updated_at=@now
         WHERE dispatch_status IN ('claimed','dispatched')
           AND (outcome IS NULL OR outcome='running')",
        named_params! { "@now": now },
    )
    .map_err(|e| e.to_string())?;
    Ok(recovered)
}

// ---------------------------------------------------------------------------
// Dispatch
// ---------------------------------------------------------------------------

fn mark_run(
    home: &Path,
    run_id: &str,
    dispatch_status: &str,
    outcome: Option<&str>,
    session_id: Option<&str>,
    error: Option<&str>,
) {
    if let Ok(conn) = open(home) {
        let _ = conn.execute(
            "UPDATE automation_runs SET dispatch_status=@status,
               outcome=COALESCE(@outcome,outcome),session_id=COALESCE(@session_id,session_id),
               error=COALESCE(@error,error),updated_at=@now
             WHERE run_id=@run_id",
            named_params! {
                "@run_id": run_id,
                "@status": dispatch_status,
                "@outcome": outcome,
                "@session_id": session_id,
                "@error": error,
                "@now": now_ms(),
            },
        );
    }
}

fn finish_automation(
    home: &Path,
    automation_id: &str,
    trigger: &str,
    success: bool,
    error: Option<&str>,
) {
    let Ok(conn) = open(home) else { return };
    let Some(current) = find_id(home, automation_id).ok().flatten() else {
        return;
    };
    let now = now_ms();
    if success {
        let run_count = current
            .get("runCount")
            .and_then(|v| v.as_i64())
            .unwrap_or(0)
            + 1;
        let (next, lifecycle) = if trigger == "manual" {
            (
                as_i64(&current, "nextRunAt"),
                as_str(&current, "lifecycleStatus").unwrap_or_else(|| "active".into()),
            )
        } else {
            let mut counted = current.clone();
            counted["runCount"] = json!(run_count);
            next_run_plan(&counted, now)
        };
        let _ = conn.execute(
            "UPDATE automations SET run_count=@run_count,
               scheduled_run_count=scheduled_run_count+CASE WHEN @trigger='schedule' THEN 1 ELSE 0 END,
               last_run_at=@now,running=0,claimed_at=NULL,dispatch_status='idle',
               dispatch_attempts=0,retry_at=NULL,last_error=NULL,
               next_run_at=@next,lifecycle_status=@lifecycle,
               enabled=CASE WHEN @lifecycle='active' THEN enabled ELSE 0 END,
               updated_at=@now
             WHERE automation_id=@id",
            named_params! {
                "@id": automation_id,
                "@run_count": run_count,
                "@trigger": trigger,
                "@next": next,
                "@lifecycle": lifecycle,
                "@now": now,
            },
        );
    } else {
        let attempts: i64 = current
            .get("dispatchAttempts")
            .and_then(|v| v.as_i64())
            .unwrap_or(0)
            + 1;
        let retry = if trigger == "schedule" {
            let backoff =
                (30_000i64 * 2i64.pow((attempts - 1).clamp(0, 5) as u32)).min(15 * 60 * 1000);
            Some(now + backoff)
        } else {
            None
        };
        let _ = conn.execute(
            "UPDATE automations SET running=0,claimed_at=NULL,dispatch_status='failed',
               dispatch_attempts=@attempts,retry_at=@retry,last_error=@error,updated_at=@now
             WHERE automation_id=@id",
            named_params! {
                "@id": automation_id,
                "@attempts": attempts,
                "@retry": retry,
                "@error": error.unwrap_or("automation dispatch failed"),
                "@now": now,
            },
        );
    }
}

fn workspace_shape(automation: &J) -> J {
    let path = as_str(automation, "workspacePath").unwrap_or_default();
    let mut ws = json!({"workspacePath": path, "workspaceKey": path});
    if let Some(identity) = as_str(automation, "workspaceIdentity") {
        ws["workspaceIdentity"] = json!(identity);
    }
    ws
}

/// `session/create` params for a claimed automation. The saved permission mode and model are
/// passed at creation time (the agent validates them); a failure aborts the dispatch instead of
/// silently running the prompt with runtime defaults.
fn dispatch_create_params(automation: &J, workspace: &J) -> J {
    let workspace_id = workspace
        .get("workspacePath")
        .and_then(|v| v.as_str())
        .unwrap_or_default()
        .to_string();
    let mut config = J::Object(Map::new());
    if let Some(mode) = automation
        .get("mode")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|mode| !mode.is_empty())
    {
        config["mode"] = json!(mode);
    }
    if let Some(model) = automation
        .get("modelSelection")
        .filter(|v| v.is_object())
        .cloned()
    {
        config["modelSelection"] = model;
    }
    let mut params = json!({ "workspaceId": workspace_id });
    if config.as_object().map(|object| !object.is_empty()).unwrap_or(false) {
        params["config"] = config;
    }
    params
}

/// v4 command envelope. Mirrors `zcode-hostd`'s `Host::command_envelope`; the automation path
/// must use commands (not the daemon<->cli `session/*` requests) so dispatch behaves exactly like
/// an interactive create/send.
fn command_envelope(agent: &AgentHandle, workspace: &J, session_id: J, kind: &str, payload: J) -> J {
    json!({
        "commandId": format!("automation-{}-{}", kind.to_ascii_lowercase(), uuid::Uuid::new_v4().simple()),
        "clientId": agent.client_id(),
        "sessionId": session_id,
        "type": kind,
        "payload": payload,
        "workspace": workspace,
        "issuedAt": now_ms(),
    })
}

/// Turn a v4 ACK into an error string for run bookkeeping.
fn ack_status(ack: &J) -> Result<(), String> {
    let status = ack
        .get("status")
        .and_then(|v| v.as_str())
        .unwrap_or("accepted");
    if matches!(status, "accepted" | "noop" | "duplicate") {
        return Ok(());
    }
    let reason = ack
        .get("reasonCode")
        .and_then(|v| v.as_str())
        .unwrap_or("automation.command-rejected");
    let message = ack
        .get("message")
        .and_then(|v| v.as_str())
        .unwrap_or("agent rejected the automation command");
    Err(format!("{reason}: {message}"))
}

/// Release a claim that could not be dispatched (agent start failure, missing handle). Marks the
/// run failed and applies the normal retry/backoff policy so the next tick can try again.
pub fn abandon_run(
    home: &Path,
    automation_id: &str,
    run_id: &str,
    trigger: &str,
    error: &str,
) {
    mark_run(
        home,
        run_id,
        "failed_to_dispatch",
        Some("failed"),
        None,
        Some(error),
    );
    finish_automation(home, automation_id, trigger, false, Some(error));
}

/// Record the terminal outcome of a dispatched turn.
fn settle_run(
    home: &Path,
    run_id: &str,
    automation_id: &str,
    session_id: &str,
    outcome: Result<(), String>,
) {
    match outcome {
        Ok(()) => mark_run(
            home,
            run_id,
            "dispatched",
            Some("succeeded"),
            Some(session_id),
            None,
        ),
        Err(error) => {
            mark_run(
                home,
                run_id,
                "failed_to_dispatch",
                Some("failed"),
                Some(session_id),
                Some(&error),
            );
            if let Ok(conn) = open(home) {
                let _ = conn.execute(
                    "UPDATE automations SET last_error=?1,updated_at=?2 WHERE automation_id=?3",
                    rusqlite::params![error, now_ms(), automation_id],
                );
            }
        }
    }
}

/// Dispatch one claimed run through the agent. Safe to call from a background task.
pub async fn dispatch_run(
    agent: Arc<AgentHandle>,
    home: PathBuf,
    automation: J,
    run_id: String,
    trigger: String,
) {
    let automation_id = as_str(&automation, "automationId").unwrap_or_default();
    let prompt = as_str(&automation, "prompt").unwrap_or_default();
    let mut rx = agent.subscribe();
    let workspace = workspace_shape(&automation);
    // Create and send through the v4 command envelope, the same path hostd's `session.create` /
    // `session.send` use. The legacy `session/*` requests are daemon<->cli compatibility only.
    let create_envelope = command_envelope(
        &agent,
        &workspace,
        J::Null,
        "createSession",
        dispatch_create_params(&automation, &workspace),
    );
    let created = agent.command(&create_envelope).await;
    let session_id = match created {
        Ok(ack) => match ack_status(&ack) {
            Ok(()) => ack
                .pointer("/result/sessionId")
                .and_then(|v| v.as_str())
                .map(String::from),
            Err(error) => {
                mark_run(
                    &home,
                    &run_id,
                    "failed_to_dispatch",
                    Some("failed"),
                    None,
                    Some(&error),
                );
                finish_automation(&home, &automation_id, &trigger, false, Some(&error));
                return;
            }
        },
        Err(e) => {
            let error = e.to_string();
            mark_run(
                &home,
                &run_id,
                "failed_to_dispatch",
                Some("failed"),
                None,
                Some(&error),
            );
            finish_automation(&home, &automation_id, &trigger, false, Some(&error));
            return;
        }
    };
    let Some(session_id) = session_id else {
        let error = "createSession accepted without a sessionId";
        mark_run(
            &home,
            &run_id,
            "failed_to_dispatch",
            Some("failed"),
            None,
            Some(error),
        );
        finish_automation(&home, &automation_id, &trigger, false, Some(error));
        return;
    };
    // Subscribe before sending: the agent only emits turn/model events to subscribed sessions.
    let _ = agent
        .conversation_subscribe(&format!("conversation/{session_id}"), None)
        .await;
    let mut send_payload = json!({"text": prompt});
    if let Some(selection) = automation
        .get("modelSelection")
        .filter(|value| value.is_object())
        .cloned()
    {
        send_payload["modelSelection"] = selection;
    }
    let send_envelope = command_envelope(
        &agent,
        &workspace,
        json!(session_id),
        "sendText",
        send_payload,
    );
    let sent = agent.command(&send_envelope).await;
    let sent = match sent {
        Ok(ack) => ack_status(&ack),
        Err(e) => Err(e.to_string()),
    };
    if let Err(error) = sent {
        mark_run(
            &home,
            &run_id,
            "failed_to_dispatch",
            Some("failed"),
            Some(&session_id),
            Some(&error),
        );
        finish_automation(&home, &automation_id, &trigger, false, Some(&error));
        return;
    }
    mark_run(
        &home,
        &run_id,
        "dispatched",
        Some("running"),
        Some(&session_id),
        None,
    );
    finish_automation(&home, &automation_id, &trigger, true, None);

    // Watch the session until the turn settles (max 2h). The agent broadcasts every
    // notification; only session/event for this session matters here.
    let deadline = tokio::time::Instant::now() + std::time::Duration::from_secs(2 * 60 * 60);
    loop {
        let remaining = deadline.saturating_duration_since(tokio::time::Instant::now());
        if remaining.is_zero() {
            break;
        }
        match tokio::time::timeout(
            remaining.min(std::time::Duration::from_secs(300)),
            rx.recv(),
        )
        .await
        {
            Ok(Ok(msg)) => {
                if msg.get("method").and_then(|v| v.as_str()) == Some("agent/exited") {
                    mark_run(
                        &home,
                        &run_id,
                        "failed_to_dispatch",
                        Some("stopped"),
                        Some(&session_id),
                        Some("agent exited"),
                    );
                    break;
                }
                let method = msg.get("method").and_then(|v| v.as_str()).unwrap_or("");
                let Some(params) = msg.get("params") else {
                    continue;
                };
                // v4 subscription frames carry the authoritative turn phase.
                if method == "v4/conversation/frame" {
                    let topic = params.get("topic").and_then(|v| v.as_str()).unwrap_or("");
                    if topic != format!("conversation/{session_id}") {
                        continue;
                    }
                    let frame = params.get("frame").unwrap_or(params);
                    let Some(deltas) = frame
                        .pointer("/payload/deltas")
                        .and_then(|v| v.as_array())
                    else {
                        continue;
                    };
                    let mut settled = None;
                    for op in deltas {
                        if op.get("op").and_then(|v| v.as_str()) != Some("state.updated") {
                            continue;
                        }
                        let phase = op
                            .pointer("/patch/control/phase")
                            .and_then(|v| v.as_str())
                            .unwrap_or("");
                        match phase {
                            "" | "draft" | "running" => {}
                            "completedSuccess" => settled = Some(Ok(())),
                            "completedInterrupted" => {
                                settled = Some(Err("turn interrupted".to_string()))
                            }
                            other => {
                                // v4 terminal failures use "error" (with control.lastError) or
                                // "failed"; both must settle the run instead of leaving it running.
                                let message = op
                                    .pointer("/patch/control/lastError/message")
                                    .and_then(|v| v.as_str())
                                    .unwrap_or(other);
                                settled = Some(Err(format!("turn {other}: {message}")));
                            }
                        }
                    }
                    if let Some(outcome) = settled {
                        settle_run(
                            &home,
                            &run_id,
                            &automation_id,
                            &session_id,
                            outcome,
                        );
                        break;
                    }
                    continue;
                }
                // Legacy `session/event` notifications stay supported for older agents.
                if method == "session/event" {
                    if params.get("sessionId").and_then(|v| v.as_str())
                        != Some(session_id.as_str())
                    {
                        continue;
                    }
                    match params.get("type").and_then(|v| v.as_str()) {
                        Some("turn.completed") => {
                            settle_run(
                                &home,
                                &run_id,
                                &automation_id,
                                &session_id,
                                Ok(()),
                            );
                            break;
                        }
                        Some("turn.failed") => {
                            let error = params
                                .get("payload")
                                .and_then(|p| p.get("error"))
                                .and_then(|v| v.as_str())
                                .unwrap_or("turn failed");
                            settle_run(
                                &home,
                                &run_id,
                                &automation_id,
                                &session_id,
                                Err(error.to_string()),
                            );
                            break;
                        }
                        _ => {}
                    }
                }
            }
            Ok(Err(_)) => break,
            Err(_) => continue,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_home(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "zcode-automation-{tag}-{}-{}",
            std::process::id(),
            now_ms()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn cron_next_minute_is_soon() {
        let now = now_ms();
        let next = next_cron("* * * * *", now).unwrap();
        assert!(next > now);
        assert!(next - now <= 60_000);
        let dt = Local.timestamp_millis_opt(next).single().unwrap();
        assert_eq!(dt.second(), 0);
    }

    #[test]
    fn cron_daily_uses_local_hour() {
        let now = now_ms();
        let next = next_cron("30 9 * * *", now).unwrap();
        let dt = Local.timestamp_millis_opt(next).single().unwrap();
        assert_eq!(dt.hour(), 9);
        assert_eq!(dt.minute(), 30);
        assert!(next > now);
    }

    #[test]
    fn schedule_rule_minute_interval() {
        let anchor = now_ms();
        let rule = json!({"unit": "minute", "interval": 5, "anchorAt": anchor});
        let next = next_schedule_rule(&rule, anchor + 1000).unwrap();
        assert_eq!(next, anchor + 5 * 60_000);
    }

    #[test]
    fn schedule_rule_minute_clamps_interval() {
        let anchor = 1_700_000_000_000i64;
        for (interval, step) in [
            (0i64, 60_000i64),
            (-7, 60_000),
            (5, 5 * 60_000),
            (1_000_000_000_000, MAX_MINUTE_SCHEDULE_INTERVAL * 60_000),
            (1i64 << 59, MAX_MINUTE_SCHEDULE_INTERVAL * 60_000),
            (i64::MAX, MAX_MINUTE_SCHEDULE_INTERVAL * 60_000),
        ] {
            let rule = json!({"unit": "minute", "interval": interval, "anchorAt": anchor});
            assert_eq!(
                next_schedule_rule(&rule, anchor).unwrap(),
                anchor + step,
                "interval {interval}"
            );
        }
    }

    /// A `delayMinutes`-derived minute interval (create() accepts up to 525_600)
    /// must survive recomputation unchanged: restart/update re-derive the next run
    /// from the stored rule and must not clamp it down to MAX_SCHEDULE_INTERVAL.
    #[test]
    fn schedule_rule_minute_delay_interval_is_not_shortened() {
        let anchor = 1_700_000_000_000i64;
        for delay in [10_001i64, 43_200, 525_600] {
            let rule = json!({"unit": "minute", "interval": delay, "anchorAt": anchor});
            // Anchor + delay is the first run, matching create()'s now + delay*60_000.
            assert_eq!(
                next_schedule_rule(&rule, anchor).unwrap(),
                anchor + delay * 60_000,
                "delay {delay}"
            );
            // One step later the next occurrence must be exactly one interval
            // further, not a clamped-down earlier timestamp.
            assert_eq!(
                next_schedule_rule(&rule, anchor + delay * 60_000).unwrap(),
                anchor + 2 * delay * 60_000,
                "delay {delay}"
            );
        }
    }

    /// End-to-end check of the reported bug: a `delayMinutes` beyond the old
    /// 10_000-minute cap must keep the same next run after a restart.
    #[test]
    fn relative_delay_beyond_interval_cap_survives_restart() {
        let home = temp_home("delay-restart");
        let workspace = home.join("ws");
        std::fs::create_dir_all(&workspace).unwrap();
        let delay = 43_200i64; // 30 days
        let created = create(
            &home,
            &json!({
                "title": "Later",
                "prompt": "ping",
                "relativeDelayMinutes": delay,
                "recurring": false,
                "workspacePath": workspace.to_string_lossy(),
            }),
            &workspace,
        )
        .unwrap();
        let id = created["automationId"].as_str().unwrap().to_string();
        let anchor = created["scheduleRule"]["anchorAt"].as_i64().unwrap();
        assert_eq!(
            created["nextRunAt"].as_i64().unwrap(),
            anchor + delay * 60_000
        );
        let restarted = restart(&home, &id, None).unwrap().unwrap();
        assert_eq!(
            restarted["nextRunAt"].as_i64().unwrap(),
            anchor + delay * 60_000
        );
    }

    #[test]
    fn schedule_rule_extreme_interval_does_not_panic() {
        let anchor = 1_700_000_000_000i64;
        let dt = Local.timestamp_millis_opt(anchor).single().unwrap();
        let hour = dt.hour();
        let minute = dt.minute();
        for unit in ["minute", "hourly", "daily", "weekly", "monthly", "yearly"] {
            for interval in [0i64, -1, 1i64 << 59, 1_000_000_000_000, i64::MAX] {
                let rule = json!({
                    "unit": unit,
                    "interval": interval,
                    "hour": hour,
                    "minute": minute,
                    "anchorAt": anchor,
                });
                // Clamped intervals must yield the next occurrence without
                // panicking or overflowing the step arithmetic.
                let next = next_schedule_rule(&rule, anchor + 1_000)
                    .unwrap_or_else(|| panic!("{unit} interval {interval} returned None"));
                assert!(next > anchor + 1_000, "{unit} interval {interval}: {next}");
            }
        }
    }

    #[test]
    fn create_list_update_delete_automation() {
        let home = temp_home("crud");
        let workspace = home.join("ws");
        std::fs::create_dir_all(&workspace).unwrap();
        let created = create(
            &home,
            &json!({
                "title": "Morning",
                "prompt": "say hi",
                "cronExpr": "0 9 * * *",
                "workspacePath": workspace.to_string_lossy(),
                "recurring": true,
            }),
            &workspace,
        )
        .unwrap();
        let id = created["automationId"].as_str().unwrap().to_string();
        assert_eq!(created["title"], "Morning");
        assert!(created["nextRunAt"].as_i64().is_some());
        assert_eq!(list(&home, None).unwrap().len(), 1);

        let updated = update(
            &home,
            &json!({
                "automationId": id,
                "title": "Renamed",
                "prompt": "say hello",
            }),
        )
        .unwrap()
        .unwrap();
        assert_eq!(updated["title"], "Renamed");
        assert_eq!(updated["prompt"], "say hello");

        let run = claim_manual(&home, &id, None, now_ms()).unwrap();
        assert!(run.is_some());
        // A second claim while running is a duplicate.
        assert!(claim_manual(&home, &id, None, now_ms()).unwrap().is_none());
        // Clear the claim so delete/list logic is not affected.
        let conn = open(&home).unwrap();
        conn.execute(
            "UPDATE automations SET running=0,claimed_at=NULL WHERE automation_id=?1",
            [&id],
        )
        .unwrap();
        assert_eq!(list_runs(&home, &id, None).unwrap().len(), 1);
        assert!(delete(&home, &id, None).unwrap());
        assert!(list(&home, None).unwrap().is_empty());
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn due_automation_is_claimed_once() {
        let home = temp_home("due");
        let workspace = home.join("ws");
        std::fs::create_dir_all(&workspace).unwrap();
        let created = create(
            &home,
            &json!({
                "title": "Due",
                "prompt": "run",
                "cronExpr": "* * * * *",
                "workspacePath": workspace.to_string_lossy(),
            }),
            &workspace,
        )
        .unwrap();
        let id = created["automationId"].as_str().unwrap().to_string();
        let conn = open(&home).unwrap();
        conn.execute(
            "UPDATE automations SET next_run_at=?1 WHERE automation_id=?2",
            rusqlite::params![now_ms() - 1000, &id],
        )
        .unwrap();
        let due = claim_due(&home, now_ms()).unwrap();
        assert_eq!(due.len(), 1);
        assert_eq!(due[0].0["automationId"], id);
        assert!(claim_due(&home, now_ms()).unwrap().is_empty());
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn stale_claim_is_reclaimed() {
        let home = temp_home("stale");
        let workspace = home.join("ws");
        std::fs::create_dir_all(&workspace).unwrap();
        let created = create(
            &home,
            &json!({
                "title": "Stale",
                "prompt": "run",
                "cronExpr": "* * * * *",
                "workspacePath": workspace.to_string_lossy(),
            }),
            &workspace,
        )
        .unwrap();
        let id = created["automationId"].as_str().unwrap().to_string();
        let now = now_ms();
        let conn = open(&home).unwrap();
        // Simulate a crash after claiming: running=1 with an ancient claimed_at.
        conn.execute(
            "UPDATE automations SET next_run_at=?1, running=1, claimed_at=?2 WHERE automation_id=?3",
            rusqlite::params![now - 60_000, now - STALE_CLAIM_MS - 1_000, &id],
        )
        .unwrap();
        drop(conn);
        let due = claim_due(&home, now).unwrap();
        assert_eq!(due.len(), 1, "a stale claim must be reclaimable");
        let conn = open(&home).unwrap();
        let (running, claimed_at): (i64, Option<i64>) = conn
            .query_row(
                "SELECT running, claimed_at FROM automations WHERE automation_id=?1",
                [&id],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(running, 1);
        assert!(
            claimed_at.map(|value| value >= now).unwrap_or(false),
            "the new claim must carry a fresh timestamp"
        );
        std::fs::remove_dir_all(home).ok();
    }

    /// A restart must not park an automation in `running`: hostd owns the profile lock, so any
    /// claim found at startup belongs to a process that is gone (see recover_stale_runs).
    #[test]
    fn recover_stale_runs_clears_claims_and_marks_the_run_interrupted() {
        let home = temp_home("recover");
        let workspace = home.join("ws");
        std::fs::create_dir_all(&workspace).unwrap();
        let created = create(
            &home,
            &json!({
                "title": "Recover",
                "prompt": "run",
                "cronExpr": "* * * * *",
                "workspacePath": workspace.to_string_lossy(),
            }),
            &workspace,
        )
        .unwrap();
        let id = created["automationId"].as_str().unwrap().to_string();
        let (_, run) = claim_manual(&home, &id, None, now_ms()).unwrap().unwrap();
        let run_id = run["runId"].as_str().unwrap().to_string();

        assert_eq!(recover_stale_runs(&home).unwrap(), 1);

        let conn = open(&home).unwrap();
        let (running, claimed_at, dispatch): (i64, Option<i64>, String) = conn
            .query_row(
                "SELECT running, claimed_at, dispatch_status FROM automations WHERE automation_id=?1",
                [&id],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .unwrap();
        assert_eq!(running, 0);
        assert!(claimed_at.is_none());
        assert_eq!(dispatch, "interrupted");
        drop(conn);

        let run = get_run(&home, &run_id).unwrap().unwrap();
        assert_eq!(run["dispatchStatus"], "interrupted");
        assert_eq!(run["outcome"], "interrupted");
        // A recovered manual claim can be retried immediately instead of waiting 10 minutes.
        assert!(claim_manual(&home, &id, None, now_ms()).unwrap().is_some());
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn end_at_disables_automation() {
        let home = temp_home("end-at");
        let workspace = home.join("ws");
        std::fs::create_dir_all(&workspace).unwrap();
        let created = create(
            &home,
            &json!({
                "title": "Expired",
                "prompt": "run",
                "cronExpr": "* * * * *",
                "workspacePath": workspace.to_string_lossy(),
            }),
            &workspace,
        )
        .unwrap();
        let id = created["automationId"].as_str().unwrap().to_string();
        let now = now_ms();
        let conn = open(&home).unwrap();
        conn.execute(
            "UPDATE automations SET next_run_at=?1, end_at=?2, enabled=1 WHERE automation_id=?3",
            rusqlite::params![now - 60_000, now - 1_000, &id],
        )
        .unwrap();
        drop(conn);
        assert!(claim_due(&home, now).unwrap().is_empty());
        let conn = open(&home).unwrap();
        let (enabled, status): (i64, String) = conn
            .query_row(
                "SELECT enabled, lifecycle_status FROM automations WHERE automation_id=?1",
                [&id],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(enabled, 0);
        assert_eq!(status, "completed");
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn dispatch_create_params_carries_mode_and_model() {
        let automation = json!({
            "workspacePath": "/tmp/ws",
            "mode": "plan",
            "modelSelection": {
                "providerId": "provider-a",
                "modelId": "model-b",
                "options": {"reasoningLevel": "high"}
            }
        });
        let workspace = workspace_shape(&automation);
        let params = dispatch_create_params(&automation, &workspace);
        assert_eq!(params["workspaceId"], "/tmp/ws");
        assert_eq!(params["config"]["mode"], "plan");
        assert_eq!(params["config"]["modelSelection"]["providerId"], "provider-a");
        assert_eq!(params["config"]["modelSelection"]["modelId"], "model-b");
        assert!(params.get("model").is_none(), "v4 config carries the selection");
    }

    #[test]
    fn weekly_schedule_prefers_earlier_monday_over_sunday() {
        use chrono::TimeZone;
        let monday_at_eight = chrono::Local
            .with_ymd_and_hms(2026, 12, 7, 8, 0, 0)
            .single()
            .expect("unambiguous local time");
        let rule = json!({
            "unit": "weekly",
            "weekdays": [0, 1],
            "hour": 9,
            "minute": 0,
            "anchorAt": monday_at_eight.timestamp_millis()
        });
        let next = next_schedule_rule(&rule, monday_at_eight.timestamp_millis()).unwrap();
        let expected = chrono::Local
            .with_ymd_and_hms(2026, 12, 7, 9, 0, 0)
            .single()
            .unwrap()
            .timestamp_millis();
        assert_eq!(
            next, expected,
            "today's Monday run must beat next Sunday's later run"
        );
    }
}
