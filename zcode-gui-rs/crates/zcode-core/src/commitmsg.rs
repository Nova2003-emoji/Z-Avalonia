//! Git commit message generation, ported from the official `GitCommitMessageGenerator`.
//!
//! The official desktop asks the agent to generate text with the current model; this host does
//! the same through `workspace/generateText` (the same call the desktop's text generator uses).

use crate::agent::AgentHandle;
use crate::hostsvc::HostState;
use serde_json::{json, Value as J};
use std::sync::Arc;

const MAX_PROMPT_FILES: usize = 20;
const MAX_DIFF_FILES: usize = 8;
const MAX_DIFF_CHARS: usize = 12_000;
const MAX_DIFF_CHARS_PER_FILE: usize = 2_000;
const MAX_CONVERSATION_CONTEXT_MESSAGES: usize = 12;
const MAX_CONVERSATION_CONTEXT_CHARS: usize = 4_000;
const MAX_CONVERSATION_CONTEXT_CHARS_PER_MESSAGE: usize = 600;
const MAX_COMMIT_MESSAGE_CHARS: usize = 1_000;
const QUERY_SOURCE: &str = "git_commit_message";

const COMMIT_TYPES: [&str; 11] = [
    "feat", "fix", "docs", "style", "refactor", "perf", "test", "build", "ci", "chore", "revert",
];

fn clip_text(value: &str, max_chars: usize, marker: &str) -> String {
    if value.chars().count() <= max_chars {
        return value.to_string();
    }
    let keep = max_chars.saturating_sub(marker.chars().count() + 1);
    let head: String = value.chars().take(keep).collect();
    format!("{}\n{}", head.trim_end(), marker)
}

fn normalize_conversation_text(value: &str) -> String {
    let normalized = value.replace("\r\n", "\n").replace('\r', "\n");
    let mut collapsed = String::new();
    let mut newlines = 0;
    for line in normalized.lines() {
        let line = line.trim_end();
        if line.is_empty() {
            newlines += 1;
            if newlines > 1 {
                continue;
            }
        } else {
            newlines = 0;
        }
        if !collapsed.is_empty() {
            collapsed.push('\n');
        }
        collapsed.push_str(line);
    }
    collapsed.trim().to_string()
}

fn conversation_summary(context: Option<&J>) -> String {
    let Some(context) = context else {
        return String::new();
    };
    let messages = context
        .get("messages")
        .and_then(|v| v.as_array())
        .cloned()
        .unwrap_or_default();
    if messages.is_empty() {
        return String::new();
    }
    let mut chunks: Vec<String> = Vec::new();
    let omitted = context
        .get("omittedMessageCount")
        .and_then(|v| v.as_u64())
        .unwrap_or(0) as usize
        + messages
            .len()
            .saturating_sub(MAX_CONVERSATION_CONTEXT_MESSAGES);
    if omitted > 0 {
        chunks.push(format!("- {omitted} earlier messages omitted"));
    }
    let mut total = 0usize;
    for message in messages
        .iter()
        .rev()
        .take(MAX_CONVERSATION_CONTEXT_MESSAGES)
        .collect::<Vec<_>>()
        .into_iter()
        .rev()
    {
        let content = message
            .get("content")
            .and_then(|v| v.as_str())
            .map(normalize_conversation_text)
            .unwrap_or_default();
        if content.is_empty() {
            continue;
        }
        let role = if message.get("role").and_then(|v| v.as_str()) == Some("assistant") {
            "Assistant"
        } else {
            "User"
        };
        let clipped = clip_text(
            &content,
            MAX_CONVERSATION_CONTEXT_CHARS_PER_MESSAGE,
            "...message truncated...",
        );
        let chunk = format!("{role}: {clipped}");
        let remaining = MAX_CONVERSATION_CONTEXT_CHARS.saturating_sub(total);
        if remaining == 0 {
            break;
        }
        let chunk = clip_text(&chunk, remaining, "...conversation truncated...");
        total += chunk.chars().count() + 1;
        chunks.push(chunk);
    }
    chunks.join("\n")
}

fn diff_summary(diffs: &[J]) -> String {
    let mut total = 0usize;
    let mut chunks = Vec::new();
    for diff in diffs.iter().take(MAX_DIFF_FILES) {
        let remaining = MAX_DIFF_CHARS.saturating_sub(total);
        if remaining == 0 {
            break;
        }
        let header = format!(
            "--- {}",
            diff.get("path").and_then(|v| v.as_str()).unwrap_or("")
        );
        let body = diff
            .get("patch")
            .and_then(|v| v.as_str())
            .filter(|v| !v.trim().is_empty())
            .or_else(|| diff.get("summary").and_then(|v| v.as_str()))
            .map(str::trim)
            .filter(|v| !v.is_empty())
            .unwrap_or("(diff unavailable)");
        let clipped = clip_text(
            body,
            MAX_DIFF_CHARS_PER_FILE.min(remaining),
            "...diff truncated...",
        );
        let chunk = format!("{header}\n{clipped}");
        total += chunk.chars().count();
        chunks.push(chunk);
    }
    chunks.join("\n\n")
}

pub fn build_prompt(context: &J, locale: Option<&str>) -> String {
    let branch = context
        .get("branchName")
        .and_then(|v| v.as_str())
        .filter(|v| !v.trim().is_empty())
        .unwrap_or("(detached or unknown)");
    let language = if locale.unwrap_or("").to_lowercase().starts_with("zh") {
        "Chinese"
    } else {
        "English"
    };
    let files = context
        .get("files")
        .and_then(|v| v.as_array())
        .cloned()
        .unwrap_or_default();
    let visible = files.len().min(MAX_PROMPT_FILES);
    let mut file_lines = Vec::new();
    for file in files.iter().take(MAX_PROMPT_FILES) {
        file_lines.push(format!(
            "- {} {} (+{}/-{})",
            file.get("kind")
                .and_then(|v| v.as_str())
                .unwrap_or("modified"),
            file.get("repoRelativePath")
                .and_then(|v| v.as_str())
                .unwrap_or(""),
            file.get("added").and_then(|v| v.as_i64()).unwrap_or(0),
            file.get("removed").and_then(|v| v.as_i64()).unwrap_or(0),
        ));
    }
    if files.len() > visible {
        file_lines.push(format!("- ... {} more files", files.len() - visible));
    }
    let diffs = context
        .get("diffs")
        .and_then(|v| v.as_array())
        .cloned()
        .unwrap_or_default();
    let conversation = conversation_summary(context.get("conversationContext"));
    let parts = [
        "Write exactly one Git commit message for the workspace changes below.".to_string(),
        "Return only the commit message text.".to_string(),
        String::new(),
        "Hard requirements:".to_string(),
        "- The first line must be a valid Conventional Commit subject.".to_string(),
        "- Use one of: feat, fix, docs, style, refactor, perf, test, build, ci, chore, revert."
            .to_string(),
        "- Keep the Conventional Commit type and optional scope in English.".to_string(),
        "- Write the subject and any body in the current language.".to_string(),
        "- Keep the subject under 72 characters.".to_string(),
        "- Use the current session conversation context only to infer user intent.".to_string(),
        "- Do not mention the conversation, chat, prompt, or user request explicitly.".to_string(),
        "- Do not explain your reasoning.".to_string(),
        "- Do not repeat these instructions.".to_string(),
        String::new(),
        format!("Current branch: {branch}"),
        format!("Current language: {language}"),
        String::new(),
        "Current session conversation context:".to_string(),
        if conversation.is_empty() {
            "(not provided)".to_string()
        } else {
            conversation
        },
        String::new(),
        "Changed files:".to_string(),
        if file_lines.is_empty() {
            "- (no file summary available)".to_string()
        } else {
            file_lines.join("\n")
        },
        String::new(),
        "Diff excerpts:".to_string(),
        {
            let summary = diff_summary(&diffs);
            if summary.is_empty() {
                "(diff unavailable; infer only from the changed file summary)".to_string()
            } else {
                summary
            }
        },
    ];
    parts
        .into_iter()
        .filter(|line| !line.is_empty())
        .collect::<Vec<_>>()
        .join("\n")
}

fn strip_decorations(value: &str) -> String {
    let trimmed = value.trim();
    let without_fence = if trimmed.starts_with("```") && trimmed.ends_with("```") {
        let inner = trimmed.trim_start_matches("```");
        let inner = inner
            .split_once('\n')
            .map(|(_, rest)| rest)
            .unwrap_or(inner);
        inner.trim_end_matches("```").trim()
    } else {
        trimmed
    };
    let without_prefix = without_fence
        .strip_prefix("Commit message:")
        .or_else(|| without_fence.strip_prefix("commit message:"))
        .map(str::trim)
        .unwrap_or(without_fence);
    if without_prefix.len() >= 2 {
        let bytes = without_prefix.as_bytes();
        let quoted = (bytes[0] == b'"' && bytes[bytes.len() - 1] == b'"')
            || (bytes[0] == b'\'' && bytes[bytes.len() - 1] == b'\'');
        if quoted {
            return without_prefix[1..without_prefix.len() - 1].to_string();
        }
    }
    without_prefix.to_string()
}

/// Returns the accepted message or an error string matching the official generator's reasons.
pub fn validate(raw: &str) -> Result<String, String> {
    let message: String = strip_decorations(raw)
        .trim()
        .chars()
        .take(MAX_COMMIT_MESSAGE_CHARS)
        .collect();
    if message.is_empty() {
        return Err("模型没有返回可用的 Conventional Commit 提交消息。(empty)".into());
    }
    let subject = message.lines().next().unwrap_or("").trim();
    let Some((head, body)) = subject.split_once(':') else {
        return Err(format!(
            "模型没有返回可用的 Conventional Commit 提交消息。({subject})"
        ));
    };
    let head = head.trim_end_matches('!');
    let (kind, scope) = match head.split_once('(') {
        Some((kind, scope)) => match scope.strip_suffix(')') {
            Some(scope) => (kind, Some(scope)),
            None => (head, None),
        },
        None => (head, None),
    };
    if !COMMIT_TYPES.contains(&kind)
        || scope.is_some_and(|scope| scope.is_empty() || scope.contains(')'))
        || body.trim().is_empty()
        || body.trim().chars().count() > 100
    {
        return Err(format!(
            "模型没有返回可用的 Conventional Commit 提交消息。({subject})"
        ));
    }
    Ok(message)
}

pub async fn generate(
    agent: &Arc<AgentHandle>,
    host: Option<&Arc<HostState>>,
    workspace_path: &str,
    params: &J,
) -> Result<J, String> {
    let mut query = params.clone();
    if query
        .get("workspacePath")
        .and_then(|v| v.as_str())
        .is_none_or(|v| v.is_empty())
    {
        query["workspacePath"] = json!(workspace_path);
    }
    let context = crate::git::commit_message_context(&query).await?;
    let selection = host
        .map(|host| {
            host.model_view(&agent.model_settings(), None)
                .get("effectiveSelection")
                .cloned()
                .unwrap_or(J::Null)
        })
        .unwrap_or(J::Null);
    if selection.is_null() {
        return Err("未读取到当前模型。".into());
    }
    let provider_id = selection
        .get("providerId")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let model = selection
        .get("modelId")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let prompt = build_prompt(&context, params.get("locale").and_then(|v| v.as_str()));
    let workspace_identity = params
        .get("workspaceIdentity")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|v| !v.is_empty());
    let mut workspace = json!({
        "workspacePath": workspace_path,
        "workspaceKey": workspace_identity.unwrap_or(workspace_path),
    });
    if let Some(identity) = workspace_identity {
        workspace["workspaceIdentity"] = json!(identity);
    }
    let request = json!({
        "workspace": workspace,
        "selection": selection,
        "prompt": prompt,
        "querySource": QUERY_SOURCE,
    });
    let result = agent
        .request_timeout("workspace/generateText", request, 180)
        .await
        .map_err(|error| format!("模型请求失败。({error})"))?;
    let text = result
        .get("text")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .unwrap_or("");
    if text.is_empty() {
        return Err("模型响应缺少文本内容。".into());
    }
    let message = validate(text)?;
    Ok(json!({
        "message": message,
        "providerId": provider_id,
        "model": model,
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn prompt_contains_files_and_diff_excerpts() {
        let context = json!({
            "branchName": "main",
            "files": [
                {"kind": "modified", "repoRelativePath": "src/lib.rs", "added": 3, "removed": 1},
                {"kind": "added", "repoRelativePath": "docs/x.md", "added": 10, "removed": 0},
            ],
            "diffs": [{"path": "src/lib.rs", "patch": "+let x = 1;"}],
            "conversationContext": {"messages": [{"role": "user", "content": "add feature"}]},
        });
        let prompt = build_prompt(&context, Some("zh-CN"));
        assert!(prompt.contains("- modified src/lib.rs (+3/-1)"));
        assert!(prompt.contains("Current language: Chinese"));
        assert!(prompt.contains("User: add feature"));
        assert!(prompt.contains("+let x = 1;"));
    }

    #[test]
    fn validates_conventional_commit_and_rejects_chatter() {
        assert_eq!(
            validate("feat(git): add commit message generation\n\nbody").unwrap(),
            "feat(git): add commit message generation\n\nbody"
        );
        assert_eq!(
            validate("```\nfix: repair lock\n```").unwrap(),
            "fix: repair lock"
        );
        assert!(validate("here is a commit message").is_err());
        assert!(validate("docs: ").is_err());
        assert!(validate("unknown: nope").is_err());
        assert!(validate("fix!: breaking change").is_ok());
    }
}
