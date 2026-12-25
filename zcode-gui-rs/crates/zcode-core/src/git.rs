//! Host-side Git service, ported from the official `packages/services/src/git` contract.
//!
//! The renderer talks to the `git` service channel; until now the host answered only
//! `getWorkspaceRepositoryInfo` and a static empty `refresh`, so the Git side pane, branch
//! switcher and graph stayed inert. This module executes the local `git` CLI (the official
//! window host does the same) and returns the exact shapes declared in `@zcode/shared`.

use serde_json::{json, Value as J};
use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::sync::OnceLock;
use std::time::Duration;

/// `CREATE_NO_WINDOW` — a console child spawned by the GUI/hostd must not flash a console
/// window on Windows (and must not attach to a console that could own the stdin handle).
#[cfg(windows)]
const CREATE_NO_WINDOW: u32 = 0x0800_0000;

const TIMEOUT: Duration = Duration::from_secs(15);
const DIFF_TIMEOUT: Duration = Duration::from_secs(20);
const PUSH_TIMEOUT: Duration = Duration::from_secs(10 * 60);
const MAX_PREVIEW_BYTES: usize = 1024 * 1024;
const UNTRACKED_STAT_MAX_BYTES: u64 = 1024 * 1024;

const GIT_LOCAL_ENV: [&str; 16] = [
    "GIT_ALTERNATE_OBJECT_DIRECTORIES",
    "GIT_COMMON_DIR",
    "GIT_CONFIG",
    "GIT_CONFIG_COUNT",
    "GIT_CONFIG_PARAMETERS",
    "GIT_DIR",
    "GIT_GRAFT_FILE",
    "GIT_IMPLICIT_WORK_TREE",
    "GIT_INDEX_FILE",
    "GIT_INTERNAL_SUPER_PREFIX",
    "GIT_NAMESPACE",
    "GIT_OBJECT_DIRECTORY",
    "GIT_PREFIX",
    "GIT_REPLACE_REF_BASE",
    "GIT_SHALLOW_FILE",
    "GIT_WORK_TREE",
];

enum GitError {
    NotAvailable,
    Failed(String),
}

impl From<GitError> for String {
    fn from(value: GitError) -> Self {
        match value {
            GitError::NotAvailable => {
                "Git binary is not available in the current environment.".into()
            }
            GitError::Failed(message) => message,
        }
    }
}

struct GitOutput {
    code: i32,
    stdout: String,
    stderr: String,
}

fn git_candidates() -> Vec<String> {
    let mut candidates = Vec::new();
    if let Ok(value) = std::env::var("ZCODE_GIT_BINARY") {
        if !value.trim().is_empty() {
            candidates.push(value);
        }
    }
    candidates.push("git".to_string());
    #[cfg(target_os = "windows")]
    {
        for base in [
            std::env::var("ProgramW6432").ok(),
            std::env::var("ProgramFiles").ok(),
        ]
        .into_iter()
        .flatten()
        {
            candidates.push(format!("{base}\\Git\\cmd\\git.exe"));
            candidates.push(format!("{base}\\Git\\bin\\git.exe"));
        }
        if let Ok(base) = std::env::var("ProgramFiles(x86)") {
            candidates.push(format!("{base}\\Git\\cmd\\git.exe"));
            candidates.push(format!("{base}\\Git\\bin\\git.exe"));
        }
    }
    candidates
}

fn git_command(
    binary: &str,
    cwd: &Path,
    args: &[String],
    extra_env: &[(&str, &str)],
) -> tokio::process::Command {
    let mut command = tokio::process::Command::new(binary);
    command
        .arg("-c")
        .arg("core.quotepath=false")
        .arg("-c")
        .arg("core.fsmonitor=")
        .args(args)
        .current_dir(cwd)
        // Never inherit the host's stdin. Under `zcode-hostd` stdin is the JSON-RPC pipe; a
        // Windows child that inherits it keeps a handle on the same pipe and any git helper
        // that probes stdin can block the host read loop (W1: git.status/worktree.list hung).
        // `Stdio::null()` gives every child an immediate EOF instead.
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .kill_on_drop(true);
    #[cfg(windows)]
    command.creation_flags(CREATE_NO_WINDOW);
    for name in GIT_LOCAL_ENV {
        command.env_remove(name);
    }
    command
        .env("GIT_TERMINAL_PROMPT", "0")
        .env("GIT_OPTIONAL_LOCKS", "0")
        .env("GIT_PAGER", "cat")
        .env("PAGER", "cat")
        .env("TERM", "dumb")
        .env("LC_ALL", "C")
        .env("LANG", "C");
    for (key, value) in extra_env {
        command.env(key, value);
    }
    command
}

async fn git_with_env(
    cwd: &Path,
    args: &[String],
    extra_env: &[(&str, &str)],
    timeout: Duration,
) -> Result<GitOutput, GitError> {
    for binary in git_candidates() {
        let mut command = git_command(&binary, cwd, args, extra_env);
        let child = match command.spawn() {
            Ok(child) => child,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => continue,
            Err(error) => return Err(GitError::Failed(format!("spawn git: {error}"))),
        };

        return match tokio::time::timeout(timeout, child.wait_with_output()).await {
            Err(_) => Err(GitError::Failed(format!(
                "git {} timed out after {}s",
                args.first().map(String::as_str).unwrap_or(""),
                timeout.as_secs()
            ))),
            Ok(Err(error)) => Err(GitError::Failed(format!("git wait: {error}"))),
            Ok(Ok(output)) => Ok(GitOutput {
                code: output.status.code().unwrap_or(-1),
                stdout: String::from_utf8_lossy(&output.stdout).into_owned(),
                stderr: String::from_utf8_lossy(&output.stderr).into_owned(),
            }),
        };
    }

    Err(GitError::NotAvailable)
}

/// Read at most `limit + 1` bytes so callers can tell "too large" from "empty".
async fn read_capped<R: tokio::io::AsyncRead + Unpin>(
    reader: Option<R>,
    limit: usize,
) -> std::io::Result<(Vec<u8>, bool)> {
    use tokio::io::AsyncReadExt;
    let Some(mut reader) = reader else {
        return Ok((Vec::new(), false));
    };
    let mut out = Vec::with_capacity(limit.min(64 * 1024));
    let mut chunk = vec![0u8; 16 * 1024];
    loop {
        let read = reader.read(&mut chunk).await?;
        if read == 0 {
            return Ok((out, false));
        }
        let take = (limit + 1).saturating_sub(out.len()).min(read);
        out.extend_from_slice(&chunk[..take]);
        if out.len() > limit {
            return Ok((out, true));
        }
    }
}

/// Like [`git`], but stops reading once stdout exceeds `limit` and kills the child. Diff/show
/// output can be arbitrarily large; `wait_with_output` would otherwise buffer it all in memory
/// before the caller checks `MAX_PREVIEW_BYTES`.
async fn git_capped(
    cwd: &Path,
    args: &[String],
    timeout: Duration,
    limit: usize,
) -> Result<GitOutput, GitError> {
    for binary in git_candidates() {
        let mut command = git_command(&binary, cwd, args, &[]);
        let mut child = match command.spawn() {
            Ok(child) => child,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => continue,
            Err(error) => return Err(GitError::Failed(format!("spawn git: {error}"))),
        };
        let stdout = read_capped(child.stdout.take(), limit);
        let stderr = read_capped(child.stderr.take(), 64 * 1024);
        let read = async { tokio::join!(stdout, stderr) };
        let (stdout, stderr) = match tokio::time::timeout(timeout, read).await {
            Err(_) => {
                let _ = child.kill().await;
                return Err(GitError::Failed(format!(
                    "git {} timed out after {}s",
                    args.first().map(String::as_str).unwrap_or(""),
                    timeout.as_secs()
                )));
            }
            Ok((stdout, stderr)) => (
                stdout.map_err(|error| GitError::Failed(format!("git stdout: {error}")))?,
                stderr.map_err(|error| GitError::Failed(format!("git stderr: {error}")))?,
            ),
        };
        if stdout.1 {
            let _ = child.kill().await;
        }
        let status = tokio::time::timeout(timeout, child.wait())
            .await
            .map_err(|_| GitError::Failed("git wait timed out".to_string()))?
            .map_err(|error| GitError::Failed(format!("git wait: {error}")))?;
        return Ok(GitOutput {
            code: status.code().unwrap_or(-1),
            stdout: String::from_utf8_lossy(&stdout.0).into_owned(),
            stderr: String::from_utf8_lossy(&stderr.0).into_owned(),
        });
    }

    Err(GitError::NotAvailable)
}

async fn git(cwd: &Path, args: &[String], timeout: Duration) -> Result<GitOutput, GitError> {
    git_with_env(cwd, args, &[], timeout).await
}

async fn git_ok(
    cwd: &Path,
    args: &[String],
    label: &str,
    timeout: Duration,
) -> Result<String, String> {
    match git(cwd, args, timeout).await {
        Ok(output) if output.code == 0 => Ok(output.stdout),
        Ok(output) => Err(format_git_failure(label, &output)),
        Err(error) => Err(error.into()),
    }
}

fn format_git_failure(label: &str, output: &GitOutput) -> String {
    let detail = output.stderr.trim();
    if detail.is_empty() {
        format!("{label}: git exited with code {}", output.code)
    } else {
        format!("{label}: {detail}")
    }
}

fn args(values: &[&str]) -> Vec<String> {
    values.iter().map(|value| value.to_string()).collect()
}

/// First `major.minor` pair in a `git version` line, e.g. `git version 2.47.3`
/// or `git version 2.24.0.windows.1`.
fn parse_git_version(stdout: &str) -> Option<(u32, u32)> {
    let line = stdout.lines().next()?.trim();
    let rest = line.strip_prefix("git version ")?;
    let mut parts = rest.split('.');
    let major = parts.next()?.trim().parse().ok()?;
    let minor = parts.next()?.trim().parse().ok()?;
    Some((major, minor))
}

/// `--end-of-options` was added to the command line parser in Git 2.24.
/// Older binaries reject it outright (`git show`/`git diff`/`git merge-base`
/// all fail), which used to surface as empty diffs and comparisons. Probe the
/// binary once per process and only pass the separator when it is understood.
/// The probe is conservative: an unparsable version means "not supported".
fn git_version_supports_end_of_options(stdout: &str) -> bool {
    matches!(parse_git_version(stdout), Some((major, minor)) if (major, minor) >= (2, 24))
}

static END_OF_OPTIONS_SUPPORT: OnceLock<bool> = OnceLock::new();

async fn git_supports_end_of_options(cwd: &Path) -> bool {
    if let Some(supported) = END_OF_OPTIONS_SUPPORT.get() {
        return *supported;
    }
    let supported = match git(cwd, &args(&["version"]), TIMEOUT).await {
        Ok(output) if output.code == 0 => git_version_supports_end_of_options(&output.stdout),
        _ => false,
    };
    *END_OF_OPTIONS_SUPPORT.get_or_init(|| supported)
}

/// Append the `--end-of-options` separator only when the detected Git binary
/// understands it, so reference/path arguments still cannot be mistaken for
/// options on modern Git without breaking older installations.
fn push_end_of_options(arguments: &mut Vec<&str>, supported: bool) {
    if supported {
        arguments.push("--end-of-options");
    }
}

/// Option-injection guard for names that come from repository configuration
/// (`branch.*.merge`) or from `git remote`/`git status` output: such names are passed to git
/// as positional arguments, and a leading `-` would be parsed as an option (`--mirror`,
/// `--output=<file>`, ...).
///
/// This is **not** a ref-name validator. At the byte level git only forbids bytes `<= 0x20`
/// and `0x7f` in a ref (`refs.c`'s disposition table is indexed by `*cp & 255`), so
/// non-ASCII bytes — including Unicode whitespace such as U+00A0 or U+3000 — are legal; the
/// check therefore has to stay byte-oriented (`is_whitespace`/`is_control` would reject valid
/// branch names such as `refs/heads/a<U+00A0>b`). But git also forbids `~ ^ : ? * [ \`, `..`,
/// `@{`, leading/trailing `.` in a component and a `.lock` suffix, none of which this
/// function checks. Do not use it as a replacement for `git check-ref-format`.
fn is_safe_git_name(name: &str) -> bool {
    !name.is_empty()
        && !name.starts_with('-')
        && !name.bytes().any(|byte| byte <= b' ' || byte == 0x7f)
}

/// Positional-argument check that keeps the byte-level rule of [`is_safe_git_name`] but
/// permits a leading `-`, because callers place the value after `--end-of-options` (only
/// when [`git_supports_end_of_options`] is true). A name that git itself would accept, such
/// as `-x/main`, is thus no longer silently dropped.
fn is_safe_git_positional(name: &str) -> bool {
    !name.is_empty() && !name.bytes().any(|byte| byte <= b' ' || byte == 0x7f)
}

fn validate_git_positional(kind: &str, name: &str) -> Result<(), String> {
    if is_safe_git_positional(name) {
        Ok(())
    } else {
        Err(format!("Refusing to use unsafe Git {kind} name: {name:?}"))
    }
}

fn push_command(
    has_tracking: bool,
    remote: Option<&str>,
    branch: &str,
) -> Result<Vec<String>, String> {
    if has_tracking {
        return Ok(args(&["push"]));
    }
    let remote = remote.unwrap_or("origin");
    // `--` below terminates option parsing, so a leading `-` is a positional value here and
    // does not need the option-injection guard that `is_safe_git_name` provides.
    validate_git_positional("remote", remote)?;
    validate_git_positional("branch", branch)?;
    Ok(vec![
        "push".to_string(),
        "--set-upstream".to_string(),
        "--".to_string(),
        remote.to_string(),
        branch.to_string(),
    ])
}

fn normalize_git_path(path: &str) -> String {
    path.replace('\\', "/")
}

fn normalize_workspace_in_repo_path(path: &str) -> String {
    let mut normalized = normalize_git_path(path);
    if let Some(rest) = normalized.strip_prefix("./") {
        normalized = rest.to_string();
    } else if let Some(rest) = normalized.strip_prefix('/') {
        normalized = rest.to_string();
    }
    while normalized.ends_with('/') {
        normalized.pop();
    }
    if normalized.is_empty() {
        ".".to_string()
    } else {
        normalized
    }
}

fn is_path_in_workspace_scope(repo_relative_path: &str, workspace_in_repo_path: &str) -> bool {
    let path = repo_relative_path.trim_start_matches("./");
    let workspace = normalize_workspace_in_repo_path(workspace_in_repo_path);
    if workspace == "." {
        return true;
    }
    path == workspace || path.starts_with(&format!("{workspace}/"))
}

fn to_workspace_relative_git_path(
    repo_relative_path: &str,
    workspace_in_repo_path: &str,
) -> String {
    let path = repo_relative_path.trim_start_matches("./");
    let workspace = normalize_workspace_in_repo_path(workspace_in_repo_path);
    if workspace == "." {
        return path.to_string();
    }
    if path == workspace {
        return ".".to_string();
    }
    path.strip_prefix(&format!("{workspace}/"))
        .unwrap_or(path)
        .to_string()
}

struct Repo {
    workspace: PathBuf,
    workspace_path: String,
    root: PathBuf,
    in_repo: String,
    git_dir: PathBuf,
    common_dir: PathBuf,
    watch_paths: Vec<J>,
    available: bool,
    is_repository: bool,
    supports_end_of_options: bool,
}

impl Repo {
    fn empty(workspace: &str, available: bool) -> Self {
        Repo {
            workspace: PathBuf::from(workspace),
            workspace_path: workspace.to_string(),
            root: PathBuf::from(workspace),
            in_repo: ".".to_string(),
            git_dir: PathBuf::new(),
            common_dir: PathBuf::new(),
            watch_paths: Vec::new(),
            available,
            is_repository: false,
            supports_end_of_options: false,
        }
    }
}

fn dedup_watch_paths(git_dir: &str, common_dir: &str, workspace: &Path) -> Vec<J> {
    let mut paths: Vec<J> = Vec::new();
    let mut seen: BTreeSet<String> = BTreeSet::new();
    let common = if common_dir.is_empty() {
        git_dir.to_string()
    } else if Path::new(common_dir).is_absolute() {
        common_dir.to_string()
    } else {
        workspace.join(common_dir).to_string_lossy().to_string()
    };
    for raw in [git_dir, common.as_str()] {
        let trimmed = if raw == "/" || raw.ends_with(":\\") || raw.ends_with(":/") {
            raw.to_string()
        } else {
            raw.trim_end_matches(['/', '\\']).to_string()
        };
        if trimmed.is_empty() || !seen.insert(trimmed.clone()) {
            continue;
        }
        paths.push(json!({"path": trimmed, "recursive": true}));
    }
    paths
}

async fn resolve(workspace: &str) -> Result<Repo, String> {
    let cwd = Path::new(workspace);
    let output = match git(
        cwd,
        &args(&[
            "rev-parse",
            "--show-toplevel",
            "--show-prefix",
            "--absolute-git-dir",
            "--git-common-dir",
        ]),
        TIMEOUT,
    )
    .await
    {
        Ok(output) => output,
        Err(GitError::NotAvailable) => return Ok(Repo::empty(workspace, false)),
        Err(GitError::Failed(message)) => return Err(message),
    };

    if output.code != 0 {
        let stderr = output.stderr.to_lowercase();
        if stderr.contains("not a git repository")
            || stderr.contains("not a working tree")
            || stderr.contains("cannot change to")
            || stderr.contains("does not exist")
        {
            return Ok(Repo::empty(workspace, true));
        }
        return Err(format_git_failure("git rev-parse", &output));
    }

    let lines = output.stdout.replace("\r\n", "\n");
    let trimmed_len = lines.trim_end_matches('\n').len();
    let fields: Vec<&str> = lines[..trimmed_len].split('\n').collect();
    let root = fields.first().copied().unwrap_or("").trim();
    if root.is_empty() {
        return Err("Failed to resolve Git repository root".into());
    }
    let prefix = fields.get(1).copied().unwrap_or("");
    let git_dir = fields.get(2).copied().unwrap_or("").trim();
    let common_dir = fields.get(3).copied().unwrap_or("").trim();
    let supports_end_of_options = git_supports_end_of_options(cwd).await;
    Ok(Repo {
        workspace: cwd.to_path_buf(),
        workspace_path: workspace.to_string(),
        root: PathBuf::from(root),
        in_repo: normalize_workspace_in_repo_path(prefix),
        git_dir: PathBuf::from(git_dir),
        common_dir: if common_dir.is_empty() {
            PathBuf::from(git_dir)
        } else if Path::new(common_dir).is_absolute() {
            PathBuf::from(common_dir)
        } else {
            cwd.join(common_dir)
        },
        watch_paths: dedup_watch_paths(git_dir, common_dir, cwd),
        available: true,
        is_repository: true,
        supports_end_of_options,
    })
}

#[derive(Clone, Default)]
struct Stat {
    added: i64,
    removed: i64,
    kind: Option<String>,
}

#[derive(Clone)]
struct Entry {
    path: String,
    original: Option<String>,
    kind: String,
    x: Option<String>,
    y: Option<String>,
    untracked: bool,
    conflicted: bool,
}

struct StatusData {
    branch: Option<String>,
    head: String,
    tracking: Option<String>,
    ahead: i64,
    behind: i64,
    entries: Vec<Entry>,
    staged: BTreeMap<String, Stat>,
    unstaged: BTreeMap<String, Stat>,
    untracked: BTreeMap<String, Stat>,
}

impl StatusData {
    fn empty() -> Self {
        StatusData {
            branch: None,
            head: "branch".into(),
            tracking: None,
            ahead: 0,
            behind: 0,
            entries: Vec::new(),
            staged: BTreeMap::new(),
            unstaged: BTreeMap::new(),
            untracked: BTreeMap::new(),
        }
    }
}

fn infer_kind_from_code(code: char) -> &'static str {
    match code {
        'A' => "added",
        'D' => "deleted",
        'R' => "renamed",
        _ => "modified",
    }
}

fn parse_status(stdout: &str) -> StatusData {
    let mut data = StatusData::empty();
    let records: Vec<&str> = stdout.split('\0').collect();
    let mut index = 0;
    while index < records.len() {
        let record = records[index];
        index += 1;
        if record.is_empty() {
            continue;
        }
        if let Some(head) = record.strip_prefix("# branch.head ") {
            if head == "(detached)" {
                data.branch = None;
                data.head = "detached".into();
            } else {
                data.branch = Some(head.to_string());
                data.head = "branch".into();
            }
            continue;
        }
        if let Some(upstream) = record.strip_prefix("# branch.upstream ") {
            data.tracking = Some(upstream.to_string());
            continue;
        }
        if let Some(counts) = record.strip_prefix("# branch.ab ") {
            for part in counts.split_whitespace() {
                if let Some(value) = part.strip_prefix('+') {
                    data.ahead = value.parse().unwrap_or(0);
                } else if let Some(value) = part.strip_prefix('-') {
                    data.behind = value.parse().unwrap_or(0);
                }
            }
            continue;
        }
        if let Some(path) = record.strip_prefix("? ") {
            data.entries.push(Entry {
                path: normalize_git_path(path),
                original: None,
                kind: "added".into(),
                x: None,
                y: Some("?".into()),
                untracked: true,
                conflicted: false,
            });
            continue;
        }
        if record.starts_with("1 ") {
            let fields: Vec<&str> = record.splitn(9, ' ').collect();
            if fields.len() < 9 {
                continue;
            }
            let xy: Vec<char> = fields[1].chars().collect();
            data.entries.push(Entry {
                path: normalize_git_path(fields[8]),
                original: None,
                kind: infer_kind_from_code(if xy[0] != '.' { xy[0] } else { xy[1] }).into(),
                x: Some(xy[0].to_string()),
                y: Some(xy[1].to_string()),
                untracked: false,
                conflicted: false,
            });
            continue;
        }
        if record.starts_with("2 ") {
            let fields: Vec<&str> = record.splitn(10, ' ').collect();
            if fields.len() < 10 {
                continue;
            }
            let original = records.get(index).map(|value| normalize_git_path(value));
            index += 1;
            let xy: Vec<char> = fields[1].chars().collect();
            data.entries.push(Entry {
                path: normalize_git_path(fields[9]),
                original,
                kind: "renamed".into(),
                x: Some(xy[0].to_string()),
                y: Some(xy[1].to_string()),
                untracked: false,
                conflicted: false,
            });
            continue;
        }
        if record.starts_with("u ") {
            let fields: Vec<&str> = record.splitn(11, ' ').collect();
            if fields.len() < 11 {
                continue;
            }
            let xy: Vec<char> = fields[1].chars().collect();
            data.entries.push(Entry {
                path: normalize_git_path(fields[10]),
                original: None,
                kind: "modified".into(),
                x: Some(xy[0].to_string()),
                y: Some(xy[1].to_string()),
                untracked: false,
                conflicted: true,
            });
        }
    }
    data
}

fn parse_numstat_value(value: &str) -> i64 {
    if value == "-" {
        0
    } else {
        value.parse().unwrap_or(0)
    }
}

fn parse_numstat(stdout: &str) -> BTreeMap<String, Stat> {
    let mut stats = BTreeMap::new();
    let records: Vec<&str> = stdout.split('\0').collect();
    let mut index = 0;
    while index < records.len() {
        let record = records[index];
        index += 1;
        if record.is_empty() {
            continue;
        }
        let fields: Vec<&str> = record.split('\t').collect();
        if fields.len() < 3 {
            continue;
        }
        let added = parse_numstat_value(fields[0]);
        let removed = parse_numstat_value(fields[1]);
        let path = fields[2..].join("\t");
        if !path.is_empty() {
            stats.insert(
                normalize_git_path(&path),
                Stat {
                    added,
                    removed,
                    ..Stat::default()
                },
            );
            continue;
        }
        let renamed = records.get(index + 1).copied().unwrap_or("");
        index += 2;
        if renamed.is_empty() {
            continue;
        }
        stats.insert(
            normalize_git_path(renamed),
            Stat {
                added,
                removed,
                kind: Some("renamed".into()),
            },
        );
    }
    stats
}

fn count_untracked_lines(path: &Path) -> i64 {
    let Ok(metadata) = std::fs::metadata(path) else {
        return 0;
    };
    if !metadata.is_file() || metadata.len() > UNTRACKED_STAT_MAX_BYTES {
        return 0;
    }
    let Ok(bytes) = std::fs::read(path) else {
        return 0;
    };
    if bytes.is_empty() || bytes.contains(&0) {
        return 0;
    }
    let newlines = bytes.iter().filter(|byte| **byte == b'\n').count() as i64;
    newlines + i64::from(*bytes.last().unwrap_or(&b'\n') != b'\n')
}

fn build_untracked_stats(repo: &Repo, entries: &[Entry]) -> BTreeMap<String, Stat> {
    let mut stats = BTreeMap::new();
    for entry in entries.iter().filter(|entry| entry.untracked) {
        if entry.path.ends_with('/') {
            stats.insert(entry.path.clone(), Stat::default());
            continue;
        }
        let absolute = repo.root.join(&entry.path);
        stats.insert(
            entry.path.clone(),
            Stat {
                added: count_untracked_lines(&absolute),
                removed: 0,
                ..Stat::default()
            },
        );
    }
    stats
}

async fn status(workspace: &str) -> Result<(Repo, StatusData), String> {
    let repo = resolve(workspace).await?;
    if !repo.is_repository {
        return Ok((repo, StatusData::empty()));
    }
    let status_args = args(&[
        "status",
        "--porcelain=v2",
        "-z",
        "--branch",
        "--untracked-files=all",
    ]);
    let staged_args = args(&[
        "diff",
        "--cached",
        "--no-ext-diff",
        "--no-textconv",
        "--numstat",
        "-z",
        "--find-renames",
        "--",
    ]);
    let unstaged_args = args(&[
        "diff",
        "--no-ext-diff",
        "--no-textconv",
        "--numstat",
        "-z",
        "--find-renames",
        "--",
    ]);
    let (status_out, staged_out, unstaged_out) = tokio::join!(
        git(&repo.root, &status_args, TIMEOUT),
        git(&repo.root, &staged_args, TIMEOUT),
        git(&repo.root, &unstaged_args, TIMEOUT),
    );
    let status_out = status_out.map_err(String::from)?;
    if status_out.code != 0 {
        return Err(format_git_failure("git status", &status_out));
    }
    let staged_out = staged_out.map_err(String::from)?;
    if staged_out.code != 0 {
        return Err(format_git_failure(
            "git diff --cached --numstat",
            &staged_out,
        ));
    }
    let unstaged_out = unstaged_out.map_err(String::from)?;
    if unstaged_out.code != 0 {
        return Err(format_git_failure("git diff --numstat", &unstaged_out));
    }
    let mut data = parse_status(&status_out.stdout);
    data.staged = parse_numstat(&staged_out.stdout);
    data.unstaged = parse_numstat(&unstaged_out.stdout);
    data.untracked = build_untracked_stats(&repo, &data.entries);
    Ok((repo, data))
}

fn empty_summary(repo: &Repo) -> J {
    json!({
        "workspacePath": repo.workspace_path,
        "repoRoot": repo.workspace_path,
        "workspaceInRepoPath": ".",
        "autoRefreshWatchPaths": [],
        "branchName": J::Null,
        "trackingBranchName": J::Null,
        "headRefType": "branch",
        "ahead": 0,
        "behind": 0,
        "isDirty": false,
        "isGitAvailable": repo.available,
        "isRepository": false
    })
}

fn summary(repo: &Repo, data: &StatusData) -> J {
    if !repo.is_repository {
        return empty_summary(repo);
    }
    json!({
        "workspacePath": repo.workspace_path,
        "repoRoot": repo.root.to_string_lossy(),
        "workspaceInRepoPath": repo.in_repo,
        "autoRefreshWatchPaths": repo.watch_paths,
        "branchName": data.branch,
        "trackingBranchName": data.tracking,
        "headRefType": data.head,
        "ahead": data.ahead,
        "behind": data.behind,
        "isDirty": !data.entries.is_empty(),
        "isGitAvailable": true,
        "isRepository": true
    })
}

fn change_json(repo: &Repo, entry: &Entry, section: &str, added: i64, removed: i64) -> J {
    let absolute = repo.root.join(&entry.path);
    json!({
        "path": absolute.to_string_lossy(),
        "repoRelativePath": entry.path,
        "workspaceRelativePath": to_workspace_relative_git_path(&entry.path, &repo.in_repo),
        "x": entry.x,
        "y": entry.y,
        "kind": entry.kind,
        "section": section,
        "added": added,
        "removed": removed,
        "isStaged": section == "staged",
        "isUntracked": section == "untracked",
        "isConflicted": section == "conflicted"
    })
}

fn changes_for_source(repo: &Repo, data: &StatusData, source: &str) -> Vec<J> {
    let mut changes = Vec::new();
    for entry in &data.entries {
        if !is_path_in_workspace_scope(&entry.path, &repo.in_repo) {
            continue;
        }
        if source == "staged" {
            if entry.untracked || entry.conflicted || entry.x.as_deref().unwrap_or(".") == "." {
                continue;
            }
            let stat = data.staged.get(&entry.path).cloned().unwrap_or_default();
            changes.push(change_json(repo, entry, "staged", stat.added, stat.removed));
            continue;
        }
        if entry.conflicted {
            changes.push(change_json(repo, entry, "conflicted", 0, 0));
            continue;
        }
        if entry.untracked {
            let stat = data.untracked.get(&entry.path).cloned().unwrap_or_default();
            if entry.path.ends_with('/') || stat.added > 0 || stat.removed > 0 {
                changes.push(change_json(
                    repo,
                    entry,
                    "untracked",
                    stat.added,
                    stat.removed,
                ));
            }
            continue;
        }
        if entry.y.as_deref().unwrap_or(".") == "." {
            continue;
        }
        let stat = data.unstaged.get(&entry.path).cloned().unwrap_or_default();
        changes.push(change_json(
            repo,
            entry,
            "unstaged",
            stat.added,
            stat.removed,
        ));
    }
    changes
}

async fn show_blob(repo: &Repo, reference: &str, repo_relative_path: &str) -> Option<String> {
    let target = if reference.is_empty() {
        format!(":{repo_relative_path}")
    } else {
        format!("{reference}:{repo_relative_path}")
    };
    let mut show_args = vec!["show", "--no-ext-diff", "--no-textconv"];
    push_end_of_options(&mut show_args, repo.supports_end_of_options);
    show_args.push(&target);
    let output = git_capped(
        &repo.root,
        &args(&show_args),
        DIFF_TIMEOUT,
        MAX_PREVIEW_BYTES,
    )
    .await
    .ok()?;
    if output.code != 0 || output.stdout.len() > MAX_PREVIEW_BYTES || output.stdout.contains('\0') {
        return None;
    }
    Some(output.stdout)
}

fn read_preview_file(path: &Path) -> Option<String> {
    let metadata = std::fs::metadata(path).ok()?;
    if !metadata.is_file() || metadata.len() > MAX_PREVIEW_BYTES as u64 {
        return None;
    }
    let bytes = std::fs::read(path).ok()?;
    if bytes.contains(&0) {
        return None;
    }
    String::from_utf8(bytes).ok()
}

fn unified_diff_header(repo_relative_path: &str) -> String {
    format!(
        "--- /dev/null\n+++ b/{}\n",
        normalize_git_path(repo_relative_path)
    )
}

fn build_untracked_diff(absolute: &Path, repo_relative_path: &str) -> Option<J> {
    let content = std::fs::read(absolute).ok()?;
    let path = absolute.to_string_lossy().to_string();
    if content.contains(&0) {
        return Some(json!({
            "path": path,
            "availability": "binary",
            "patch": J::Null,
            "beforeContent": J::Null,
            "afterContent": J::Null,
            "summary": "Binary diff is not previewable."
        }));
    }
    if content.len() > MAX_PREVIEW_BYTES {
        return Some(json!({
            "path": path,
            "availability": "truncated",
            "patch": J::Null,
            "beforeContent": J::Null,
            "afterContent": J::Null,
            "summary": "Git diff output exceeded the preview limit."
        }));
    }
    let text = String::from_utf8_lossy(&content).to_string();
    let normalized = text.replace("\r\n", "\n");
    let has_trailing_newline = normalized.ends_with('\n');
    let mut lines: Vec<&str> = normalized.split('\n').collect();
    if has_trailing_newline {
        lines.pop();
    }
    let mut patch = unified_diff_header(repo_relative_path);
    if !lines.is_empty() {
        patch.push_str(&format!("@@ -0,0 +1,{} @@\n", lines.len()));
        for line in &lines {
            patch.push('+');
            patch.push_str(line);
            patch.push('\n');
        }
        if !has_trailing_newline {
            patch.push_str("\\ No newline at end of file\n");
        }
    }
    Some(json!({
        "path": path,
        "availability": "patch",
        "patch": patch,
        "beforeContent": "",
        "afterContent": text,
        "summary": J::Null
    }))
}

fn diff_result(path: &str, output: &GitOutput, empty_summary: &str) -> J {
    if output.stdout.len() > MAX_PREVIEW_BYTES {
        return json!({
            "path": path,
            "availability": "truncated",
            "patch": J::Null,
            "beforeContent": J::Null,
            "afterContent": J::Null,
            "summary": "Git diff output exceeded the preview limit."
        });
    }
    if output.code != 0 {
        return json!({
            "path": path,
            "availability": "unavailable",
            "patch": J::Null,
            "beforeContent": J::Null,
            "afterContent": J::Null,
            "summary": output.stderr.trim()
        });
    }
    if output.stdout.trim().is_empty() {
        return json!({
            "path": path,
            "availability": "unavailable",
            "patch": J::Null,
            "beforeContent": J::Null,
            "afterContent": J::Null,
            "summary": empty_summary
        });
    }
    if output.stdout.contains("GIT binary patch") || output.stdout.contains("Binary files ") {
        return json!({
            "path": path,
            "availability": "binary",
            "patch": J::Null,
            "beforeContent": J::Null,
            "afterContent": J::Null,
            "summary": "Binary diff is not previewable."
        });
    }
    json!({
        "path": path,
        "availability": "patch",
        "patch": output.stdout,
        "beforeContent": J::Null,
        "afterContent": J::Null,
        "summary": J::Null
    })
}

fn attach_contents(mut diff: J, before: Option<String>, after: Option<String>) -> J {
    if diff.get("availability").and_then(|value| value.as_str()) != Some("patch") {
        return diff;
    }
    if let (Some(before), Some(after)) = (before, after) {
        diff["beforeContent"] = json!(before);
        diff["afterContent"] = json!(after);
    }
    diff
}

fn normalize_input_path(repo: &Repo, path: &str) -> Result<String, String> {
    let raw = Path::new(path);
    let absolute = if raw.is_absolute() {
        raw.to_path_buf()
    } else {
        repo.workspace
            .join(path.replace('/', std::path::MAIN_SEPARATOR_STR))
    };
    let root = repo
        .root
        .canonicalize()
        .unwrap_or_else(|_| repo.root.clone());
    let name = absolute
        .file_name()
        .ok_or_else(|| format!("Path is outside repository scope: {path}"))?;
    let parent = absolute
        .parent()
        .ok_or_else(|| format!("Path is outside repository scope: {path}"))?;
    // Resolve the real parent so a symlinked directory cannot escape the repository, but keep
    // the final component exactly as selected. Canonicalizing the full path would follow a
    // file symlink and make `discardPaths` restore the link's target (unselected) instead of
    // the link itself.
    let parent_real = parent
        .canonicalize()
        .unwrap_or_else(|_| parent.to_path_buf());
    let parent_relative = parent_real
        .strip_prefix(&root)
        .map_err(|_| format!("Path is outside repository scope: {path}"))?;
    let relative = parent_relative.join(name);
    let normalized = normalize_git_path(&relative.to_string_lossy());
    if normalized.is_empty()
        || normalized == "."
        || normalized == ".."
        || normalized.starts_with("../")
    {
        return Err(format!("Path is outside repository scope: {path}"));
    }
    Ok(normalized)
}

fn normalize_paths(repo: &Repo, paths: &[String]) -> Result<Vec<String>, String> {
    let mut seen = BTreeSet::new();
    let mut out = Vec::new();
    for path in paths {
        let normalized = normalize_input_path(repo, path)?;
        if seen.insert(normalized.clone()) {
            out.push(normalized);
        }
    }
    Ok(out)
}

fn literal_pathspec(path: &str) -> String {
    format!(":(literal){path}")
}

fn paths_param(value: &J) -> Vec<String> {
    value
        .get("paths")
        .and_then(|paths| paths.as_array())
        .map(|paths| {
            paths
                .iter()
                .filter_map(|path| path.as_str().map(str::to_string))
                .collect()
        })
        .unwrap_or_default()
}

fn workspace_param(value: &J) -> Result<String, String> {
    value
        .get("workspacePath")
        .and_then(|path| path.as_str())
        .filter(|path| !path.is_empty())
        .map(str::to_string)
        .ok_or_else(|| "workspacePath is required".to_string())
}

async fn workspace_repository_info(workspace: &str) -> Result<J, String> {
    let repo = resolve(workspace).await?;
    if !repo.available || !repo.is_repository {
        return Ok(json!({
            "workspacePath": workspace,
            "kind": "not-repository",
            "isGitAvailable": repo.available
        }));
    }
    let git_entry = repo.root.join(".git");
    let mut kind = "main-tree";
    if let Ok(metadata) = std::fs::symlink_metadata(&git_entry) {
        if metadata.is_file() {
            if let Ok(content) = std::fs::read_to_string(&git_entry) {
                let first = content.lines().next().unwrap_or("").trim();
                if let Some(raw) = first.strip_prefix("gitdir:") {
                    let raw = raw.trim();
                    let resolved = if Path::new(raw).is_absolute() {
                        PathBuf::from(raw)
                    } else {
                        repo.root.join(raw)
                    };
                    if normalize_git_path(&resolved.to_string_lossy()).contains("/.git/worktrees/")
                    {
                        kind = "linked-worktree";
                    }
                }
            }
        }
    }
    Ok(json!({
        "workspacePath": workspace,
        "kind": kind,
        "isGitAvailable": true,
        "repoRoot": repo.root.to_string_lossy()
    }))
}

fn parse_branch_ref_records(stdout: &str, current: Option<&str>) -> Vec<J> {
    stdout
        .lines()
        .filter(|line| !line.trim().is_empty())
        .map(|line| {
            let fields: Vec<&str> = line.split('\0').collect();
            let name = fields.first().copied().unwrap_or("").to_string();
            let upstream = fields.get(1).copied().filter(|value| !value.is_empty());
            let hash = fields.get(2).copied().filter(|value| !value.is_empty());
            let timestamp = fields
                .get(3)
                .and_then(|value| value.parse::<i64>().ok())
                .map(|value| value * 1000);
            json!({
                "name": name,
                "isCurrent": current == Some(fields.first().copied().unwrap_or("")),
                "upstreamName": upstream,
                "commitHash": hash,
                "commitTimestampMs": timestamp
            })
        })
        .collect()
}

fn normalize_graph_max_count(value: Option<&J>) -> i64 {
    value
        .and_then(|value| value.as_i64())
        .map(|value| value.clamp(1, 200))
        .unwrap_or(100)
}

fn normalize_graph_skip(value: Option<&J>) -> i64 {
    value
        .and_then(|value| value.as_i64())
        .map(|value| value.max(0))
        .unwrap_or(0)
}

fn add_graph_ref(refs: &mut Vec<J>, name: &str, kind: &str) {
    if refs.iter().any(|entry| {
        entry.get("name").and_then(|value| value.as_str()) == Some(name)
            && entry.get("kind").and_then(|value| value.as_str()) == Some(kind)
    }) {
        return;
    }
    refs.push(json!({"name": name, "kind": kind}));
}

fn parse_graph_decoration(raw: &str) -> Option<(String, &'static str)> {
    let value = raw.trim();
    if value.is_empty() {
        return None;
    }
    if value == "HEAD" {
        return Some(("HEAD".into(), "head"));
    }
    if let Some(tag) = value.strip_prefix("tag: ") {
        let tag = tag.trim();
        let name = tag.strip_prefix("refs/tags/").unwrap_or(tag);
        return (!name.is_empty()).then(|| (name.to_string(), "tag"));
    }
    if let Some(name) = value.strip_prefix("refs/heads/") {
        return (!name.is_empty()).then(|| (name.to_string(), "branch"));
    }
    if let Some(name) = value.strip_prefix("refs/remotes/") {
        return (!name.is_empty()).then(|| (name.to_string(), "remote"));
    }
    if let Some(name) = value.strip_prefix("refs/tags/") {
        return (!name.is_empty()).then(|| (name.to_string(), "tag"));
    }
    Some((
        value.to_string(),
        if value.contains('/') {
            "remote"
        } else {
            "branch"
        },
    ))
}

fn parse_graph_refs(raw: &str) -> Vec<J> {
    let mut refs = Vec::new();
    for decoration in raw.split(',') {
        let decoration = decoration.trim();
        if decoration.is_empty() {
            continue;
        }
        if let Some(pointed) = decoration.strip_prefix("HEAD -> ") {
            add_graph_ref(&mut refs, "HEAD", "head");
            if let Some((name, kind)) = parse_graph_decoration(pointed) {
                add_graph_ref(&mut refs, &name, kind);
            }
            continue;
        }
        if let Some((name, kind)) = parse_graph_decoration(decoration) {
            add_graph_ref(&mut refs, &name, kind);
        }
    }
    refs
}

fn parse_graph_records(stdout: &str) -> Vec<J> {
    stdout
        .split('\x1e')
        .map(str::trim)
        .filter(|record| !record.is_empty())
        .filter_map(|record| {
            let fields: Vec<&str> = record.split('\x00').collect();
            let hash = fields.first().copied().unwrap_or("");
            if hash.is_empty() {
                return None;
            }
            let parents: Vec<&str> = fields
                .get(1)
                .copied()
                .unwrap_or("")
                .split_whitespace()
                .collect();
            let authored = fields
                .get(3)
                .and_then(|value| value.parse::<i64>().ok())
                .map(|value| value * 1000);
            Some(json!({
                "hash": hash,
                "parents": parents,
                "refs": parse_graph_refs(fields.get(5).copied().unwrap_or("")),
                "subject": fields.get(4).copied().unwrap_or(""),
                "authorName": fields.get(2).copied().filter(|value| !value.is_empty()),
                "authoredAtMs": authored
            }))
        })
        .collect()
}

fn operation_in_progress(repo: &Repo) -> bool {
    const MARKERS: [&str; 7] = [
        "MERGE_HEAD",
        "CHERRY_PICK_HEAD",
        "REVERT_HEAD",
        "REBASE_HEAD",
        "rebase-merge",
        "rebase-apply",
        "BISECT_LOG",
    ];
    for base in [&repo.git_dir, &repo.common_dir] {
        if base.as_os_str().is_empty() {
            continue;
        }
        if MARKERS.iter().any(|marker| base.join(marker).exists()) {
            return true;
        }
    }
    false
}

fn branch_issue(code: &str, message: &str, detail: Option<String>) -> J {
    json!({"code": code, "message": message, "detail": detail})
}

fn parse_branch_issues(output: &GitOutput) -> Vec<J> {
    let detail = if !output.stderr.trim().is_empty() {
        output.stderr.trim().to_string()
    } else if !output.stdout.trim().is_empty() {
        output.stdout.trim().to_string()
    } else {
        return vec![branch_issue(
            "unknown",
            "Git could not complete the branch operation.",
            None,
        )];
    };
    let lowered = detail.to_lowercase();
    if lowered.contains("your local changes to the following files would be overwritten") {
        return vec![branch_issue(
            "tracked-changes-would-be-overwritten",
            "Tracked changes would be overwritten by switching branches.",
            Some(detail),
        )];
    }
    if lowered.contains("untracked working tree files would be overwritten") {
        return vec![branch_issue(
            "untracked-changes-would-be-overwritten",
            "Untracked files would be overwritten by switching branches.",
            Some(detail),
        )];
    }
    if lowered.contains("already exists") {
        return vec![branch_issue(
            "branch-already-exists",
            "Branch already exists.",
            Some(detail),
        )];
    }
    if lowered.contains("invalid reference:") {
        return vec![branch_issue(
            "target-branch-not-found",
            "Target branch was not found.",
            Some(detail),
        )];
    }
    if lowered.contains("is already used by worktree at") {
        return vec![branch_issue(
            "branch-in-other-worktree",
            "Branch is already checked out in another worktree.",
            Some(detail),
        )];
    }
    if lowered.contains("resolve your current index first") {
        return vec![branch_issue(
            "conflicts-present",
            "Repository still has unresolved conflicts.",
            Some(detail),
        )];
    }
    if lowered.contains("you have not concluded your merge")
        || lowered.contains("rebase in progress")
    {
        return vec![branch_issue(
            "operation-in-progress",
            "Another Git operation is still in progress.",
            Some(detail),
        )];
    }
    vec![branch_issue(
        "unknown",
        "Git could not complete the branch operation.",
        Some(detail),
    )]
}

fn branch_mutation_result(
    ok: bool,
    action: &str,
    branch_name: Option<String>,
    did_change: bool,
    created: bool,
    summary: J,
    issues: Vec<J>,
) -> J {
    json!({
        "ok": ok,
        "action": action,
        "branchName": branch_name,
        "didChange": did_change,
        "created": created,
        "summary": summary,
        "issues": issues
    })
}

async fn validate_branch_name(repo: &Repo, name: &str) -> Option<J> {
    match git(
        &repo.root,
        &args(&["check-ref-format", "--branch", name]),
        TIMEOUT,
    )
    .await
    {
        Ok(output) if output.code == 0 => None,
        Ok(output) => Some(branch_issue(
            "invalid-branch-name",
            "Branch name is invalid.",
            Some(output.stderr.trim().to_string()).filter(|value| !value.is_empty()),
        )),
        Err(error) => Some(branch_issue(
            "invalid-branch-name",
            "Branch name is invalid.",
            Some(String::from(error)),
        )),
    }
}

async fn mutation_precheck(repo: &Repo, data: &StatusData, branch: &str) -> Option<Vec<J>> {
    if branch.trim().is_empty() {
        return Some(vec![branch_issue(
            "invalid-branch-name",
            "Branch name is invalid.",
            None,
        )]);
    }
    if data.entries.iter().any(|entry| entry.conflicted) {
        return Some(vec![branch_issue(
            "conflicts-present",
            "Repository still has unresolved conflicts.",
            None,
        )]);
    }
    if operation_in_progress(repo) {
        return Some(vec![branch_issue(
            "operation-in-progress",
            "Another Git operation is still in progress.",
            None,
        )]);
    }
    validate_branch_name(repo, branch.trim())
        .await
        .map(|issue| vec![issue])
}

async fn switch_branch(workspace: &str, target: &str) -> Result<J, String> {
    let (repo, data) = status(workspace).await?;
    if !repo.available {
        return Err(GitError::NotAvailable.into());
    }
    if !repo.is_repository {
        return Err("Cannot switch branches: workspace is not inside a Git repository".into());
    }
    let current_summary = summary(&repo, &data);
    let target = target.trim().to_string();
    if let Some(issues) = mutation_precheck(&repo, &data, &target).await {
        return Ok(branch_mutation_result(
            false,
            "switch",
            Some(target),
            false,
            false,
            current_summary,
            issues,
        ));
    }
    if data.head == "branch" && data.branch.as_deref() == Some(target.as_str()) {
        return Ok(branch_mutation_result(
            true,
            "switch",
            Some(target),
            false,
            false,
            current_summary,
            Vec::new(),
        ));
    }
    let output = git(
        &repo.root,
        &args(&["switch", "--no-guess", &target]),
        TIMEOUT,
    )
    .await
    .map_err(String::from)?;
    if output.code != 0 {
        return Ok(branch_mutation_result(
            false,
            "switch",
            Some(target),
            false,
            false,
            current_summary,
            parse_branch_issues(&output),
        ));
    }
    let (repo, next) = status(workspace).await?;
    Ok(branch_mutation_result(
        true,
        "switch",
        Some(target),
        true,
        false,
        summary(&repo, &next),
        Vec::new(),
    ))
}

async fn create_branch_and_switch(
    workspace: &str,
    branch: &str,
    start_point: Option<&str>,
) -> Result<J, String> {
    let (repo, data) = status(workspace).await?;
    if !repo.available {
        return Err(GitError::NotAvailable.into());
    }
    if !repo.is_repository {
        return Err(
            "Cannot create and switch branches: workspace is not inside a Git repository".into(),
        );
    }
    let current_summary = summary(&repo, &data);
    let branch = branch.trim().to_string();
    if let Some(issues) = mutation_precheck(&repo, &data, &branch).await {
        return Ok(branch_mutation_result(
            false,
            "create-and-switch",
            Some(branch),
            false,
            false,
            current_summary,
            issues,
        ));
    }
    let mut command = args(&["switch", "--no-guess", "-c", &branch]);
    if let Some(start) = start_point.filter(|value| !value.trim().is_empty()) {
        command.push(start.trim().to_string());
    }
    let output = git(&repo.root, &command, TIMEOUT)
        .await
        .map_err(String::from)?;
    if output.code != 0 {
        return Ok(branch_mutation_result(
            false,
            "create-and-switch",
            Some(branch),
            false,
            false,
            current_summary,
            parse_branch_issues(&output),
        ));
    }
    let (repo, next) = status(workspace).await?;
    Ok(branch_mutation_result(
        true,
        "create-and-switch",
        Some(branch),
        true,
        true,
        summary(&repo, &next),
        Vec::new(),
    ))
}

async fn branch_comparison(repo: &Repo, data: &StatusData) -> J {
    let base_ref = data.tracking.clone();
    let head_ref = data.branch.clone().unwrap_or_else(|| "HEAD".into());
    if !repo.is_repository {
        // Not a failure: the pane already renders its own "not a repository" state, and
        // marking this unavailable would turn a normal workspace into an error panel.
        return json!({
            "baseRef": base_ref,
            "headRef": head_ref,
            "comparisonLabel": J::Null,
            "changes": []
        });
    }
    if base_ref.is_none() {
        // No upstream (fresh repo, local-only branch, detached HEAD) is a normal state, not a
        // git failure: leave `availability` absent so the UI keeps showing its empty state
        // instead of an error panel with a hardcoded English summary.
        return json!({
            "baseRef": base_ref,
            "headRef": head_ref,
            "comparisonLabel": J::Null,
            "changes": []
        });
    }
    let base = base_ref.clone().unwrap_or_default();
    // `--end-of-options` separates a leading `-` in a legitimate ref name from git's option
    // parser, so only refuse such a name when this Git is too old for that separator. A name
    // that still fails the check is reported explicitly instead of looking like "no changes".
    let safe_base = if repo.supports_end_of_options {
        is_safe_git_positional(&base)
    } else {
        is_safe_git_name(&base)
    };
    if !safe_base {
        return json!({
            "baseRef": base_ref,
            "headRef": head_ref,
            "comparisonLabel": J::Null,
            "changes": [],
            "availability": "unavailable",
            "summary": if repo.supports_end_of_options {
                "The upstream branch name contains bytes that cannot be passed to Git."
            } else {
                "The upstream branch name starts with '-' and this Git version cannot separate it from options; upgrade to Git 2.24 or later."
            }
        });
    }
    // A configured upstream whose remote-tracking ref no longer exists is a normal state, not
    // a Git failure: after the remote branch is deleted and `git fetch --prune` runs, `git
    // status` still prints `# branch.upstream origin/<name>`, but `git diff <base>...HEAD` then
    // exits 128 with `fatal: bad revision`. `rev-parse --verify --quiet` exits 1 without
    // writing to stderr for a missing ref and succeeds for a ref that resolves (even if the
    // object behind it is corrupt), so only the former keeps the pane's empty state; a ref that
    // exists but cannot be diffed still becomes `unavailable`.
    let mut verify_args = vec!["rev-parse", "--verify", "--quiet"];
    push_end_of_options(&mut verify_args, repo.supports_end_of_options);
    verify_args.push(&base);
    match git(&repo.root, &args(&verify_args), TIMEOUT).await {
        Ok(output) if output.code == 0 => {}
        Ok(output) if output.code == 1 && output.stderr.trim().is_empty() => {
            return json!({
                "baseRef": base_ref,
                "headRef": head_ref,
                "comparisonLabel": J::Null,
                "changes": []
            });
        }
        Ok(output) => {
            return json!({
                "baseRef": base_ref,
                "headRef": head_ref,
                "comparisonLabel": J::Null,
                "changes": [],
                "availability": "unavailable",
                "summary": format_git_failure("git rev-parse --verify", &output)
            });
        }
        Err(error) => {
            return json!({
                "baseRef": base_ref,
                "headRef": head_ref,
                "comparisonLabel": J::Null,
                "changes": [],
                "availability": "unavailable",
                "summary": format!("git rev-parse failed: {}", String::from(error))
            });
        }
    }
    let diff_range = format!("{base}...HEAD");
    let mut diff_args = vec![
        "diff",
        "--no-ext-diff",
        "--no-textconv",
        "--numstat",
        "-z",
        "--find-renames",
    ];
    push_end_of_options(&mut diff_args, repo.supports_end_of_options);
    diff_args.push(&diff_range);
    diff_args.push("--");
    let output = match git(&repo.root, &args(&diff_args), TIMEOUT).await {
        Ok(output) => output,
        Err(error) => {
            return json!({
                "baseRef": base_ref,
                "headRef": head_ref,
                "comparisonLabel": J::Null,
                "changes": [],
                "availability": "unavailable",
                "summary": format!("git diff failed: {}", String::from(error))
            });
        }
    };
    if output.code != 0 {
        return json!({
            "baseRef": base_ref,
            "headRef": head_ref,
            "comparisonLabel": J::Null,
            "changes": [],
            "availability": "unavailable",
            "summary": format_git_failure("git diff --numstat", &output)
        });
    }
    let changes: Vec<J> = parse_numstat(&output.stdout)
        .into_iter()
        .filter(|(path, _)| is_path_in_workspace_scope(path, &repo.in_repo))
        .map(|(path, stat)| {
            let kind = stat.kind.clone().unwrap_or_else(|| {
                if stat.added > 0 && stat.removed == 0 {
                    "added".into()
                } else if stat.removed > 0 && stat.added == 0 {
                    "deleted".into()
                } else {
                    "modified".into()
                }
            });
            json!({
                "path": repo.root.join(&path).to_string_lossy(),
                "repoRelativePath": path,
                "workspaceRelativePath": to_workspace_relative_git_path(&path, &repo.in_repo),
                "kind": kind,
                "section": "branch",
                "added": stat.added,
                "removed": stat.removed,
                "isStaged": false,
                "isUntracked": false,
                "isConflicted": false
            })
        })
        .collect();
    json!({
        "baseRef": base_ref,
        "headRef": head_ref,
        "comparisonLabel": format!("{} -> {}", data.branch.clone().unwrap_or_else(|| "HEAD".into()), base),
        "changes": changes
    })
}

async fn get_diff(value: &J) -> Result<J, String> {
    let workspace = workspace_param(value)?;
    let path = value
        .get("path")
        .and_then(|path| path.as_str())
        .ok_or_else(|| "path is required".to_string())?;
    let absolute = if Path::new(path).is_absolute() {
        PathBuf::from(path)
    } else {
        Path::new(&workspace).join(path)
    };
    let absolute_string = absolute.to_string_lossy().to_string();
    let repo = resolve(&workspace).await?;
    if !repo.available {
        return Ok(json!({
            "path": absolute_string,
            "availability": "unavailable",
            "patch": J::Null,
            "beforeContent": J::Null,
            "afterContent": J::Null,
            "summary": "Git binary is not available in the current environment."
        }));
    }
    if !repo.is_repository {
        return Ok(json!({
            "path": absolute_string,
            "availability": "unavailable",
            "patch": J::Null,
            "beforeContent": J::Null,
            "afterContent": J::Null,
            "summary": "Workspace is not inside a Git repository."
        }));
    }
    let repo_relative = normalize_input_path(&repo, path)?;
    let source_id = value
        .get("sourceId")
        .and_then(|source| source.as_str())
        .unwrap_or("");
    let staged = value
        .get("staged")
        .and_then(|staged| staged.as_bool())
        .unwrap_or(false)
        || source_id == "staged";

    if source_id == "branch" {
        let (repo, data) = status(&workspace).await?;
        let Some(tracking) = data.tracking else {
            return Ok(json!({
                "path": absolute_string,
                "availability": "unavailable",
                "patch": J::Null,
                "beforeContent": J::Null,
                "afterContent": J::Null,
                "summary": "Current branch does not have an upstream branch."
            }));
        };
        // Same rule as `branch_comparison`: a leading `-` is fine once the value is placed
        // after `--end-of-options`; only older Git versions cannot accept it.
        let safe_tracking = if repo.supports_end_of_options {
            is_safe_git_positional(&tracking)
        } else {
            is_safe_git_name(&tracking)
        };
        if !safe_tracking {
            return Ok(json!({
                "path": absolute_string,
                "availability": "unavailable",
                "patch": J::Null,
                "beforeContent": J::Null,
                "afterContent": J::Null,
                "summary": if repo.supports_end_of_options {
                    "The upstream branch name contains bytes that cannot be passed to Git."
                } else {
                    "The upstream branch name starts with '-' and this Git version cannot separate it from options; upgrade to Git 2.24 or later."
                }
            }));
        }
        let diff_range = format!("{tracking}...HEAD");
        let mut diff_args = vec![
            "diff",
            "--no-ext-diff",
            "--no-textconv",
            "--no-color",
            "--binary",
            "--find-renames",
        ];
        push_end_of_options(&mut diff_args, repo.supports_end_of_options);
        diff_args.push(&diff_range);
        diff_args.push("--");
        diff_args.push(&repo_relative);
        let output = git_capped(
            &repo.root,
            &args(&diff_args),
            DIFF_TIMEOUT,
            MAX_PREVIEW_BYTES,
        )
        .await
        .map_err(String::from)?;
        let diff = diff_result(
            &absolute_string,
            &output,
            "No branch comparison diff is available for this file.",
        );
        let mut merge_args = vec!["merge-base"];
        push_end_of_options(&mut merge_args, repo.supports_end_of_options);
        merge_args.push(&tracking);
        merge_args.push("HEAD");
        let merge_base = git(&repo.root, &args(&merge_args), TIMEOUT)
            .await
            .ok()
            .filter(|output| output.code == 0)
            .map(|output| output.stdout.trim().to_string())
            .filter(|value| !value.is_empty())
            .unwrap_or_else(|| tracking.clone());
        let before = show_blob(&repo, &merge_base, &repo_relative).await;
        let after = show_blob(&repo, "HEAD", &repo_relative).await;
        return Ok(attach_contents(diff, before, after));
    }

    let command = if staged {
        args(&[
            "diff",
            "--cached",
            "--no-ext-diff",
            "--no-textconv",
            "--no-color",
            "--binary",
            "--",
            &repo_relative,
        ])
    } else {
        args(&[
            "diff",
            "--no-ext-diff",
            "--no-textconv",
            "--no-color",
            "--binary",
            "--",
            &repo_relative,
        ])
    };
    let output = git_capped(&repo.root, &command, DIFF_TIMEOUT, MAX_PREVIEW_BYTES)
        .await
        .map_err(String::from)?;
    let diff = diff_result(
        &absolute_string,
        &output,
        "No Git diff is available for this file.",
    );
    let availability = diff
        .get("availability")
        .and_then(|value| value.as_str())
        .unwrap_or("");
    if availability != "unavailable" || staged {
        let (before, after) = if staged {
            (
                show_blob(&repo, "HEAD", &repo_relative).await,
                show_blob(&repo, "", &repo_relative).await,
            )
        } else {
            (
                show_blob(&repo, "", &repo_relative).await,
                read_preview_file(&absolute),
            )
        };
        return Ok(attach_contents(diff, before, after));
    }
    if absolute.exists() {
        if let Some(untracked) = build_untracked_diff(&absolute, &repo_relative) {
            return Ok(untracked);
        }
    }
    Ok(diff)
}

async fn get_identity(workspace: &str) -> Result<J, String> {
    let repo = resolve(workspace).await?;
    if !repo.available || !repo.is_repository {
        return Ok(json!({
            "userName": J::Null,
            "userEmail": J::Null,
            "nameSource": J::Null,
            "emailSource": J::Null,
            "scopeLabel": J::Null
        }));
    }
    let read = |key: &'static str| {
        let root = repo.root.clone();
        async move {
            let output = git(
                &root,
                &args(&["config", "--show-scope", "--show-origin", "--get", key]),
                TIMEOUT,
            )
            .await
            .ok()?;
            if output.code == 1 {
                return Some((None, None, None));
            }
            if output.code != 0 {
                return None;
            }
            let line = output.stdout.trim_end_matches(['\r', '\n']).to_string();
            let fields: Vec<&str> = line.split('\t').collect();
            if fields.len() < 3 {
                return Some((None, None, Some(line).filter(|value| !value.is_empty())));
            }
            Some((
                Some(fields[0].to_string()),
                Some(fields[1].to_string()),
                Some(fields[2..].join("\t")).filter(|value| !value.is_empty()),
            ))
        }
    };
    let (name, email) = tokio::join!(read("user.name"), read("user.email"));
    let (name_scope, name_source, name_value) = name.unwrap_or((None, None, None));
    let (email_scope, email_source, email_value) = email.unwrap_or((None, None, None));
    Ok(json!({
        "userName": name_value,
        "userEmail": email_value,
        "nameSource": name_source,
        "emailSource": email_source,
        "scopeLabel": name_scope.or(email_scope)
    }))
}

async fn resolve_push_remote(repo: &Repo, branch: &str) -> Result<String, String> {
    let output = git_ok(&repo.root, &args(&["remote"]), "git remote", TIMEOUT).await?;
    let remotes: Vec<&str> = output
        .lines()
        .filter(|line| !line.trim().is_empty())
        .collect();
    match remotes.len() {
        0 => Err("No Git remote is configured for the current repository.".into()),
        1 => Ok(remotes[0].trim().to_string()),
        _ => {
            let branch_key = format!("branch.{branch}.remote");
            for key in [branch_key.as_str(), "remote.pushDefault"] {
                let result = git(&repo.root, &args(&["config", "--get", key]), TIMEOUT).await;
                if let Ok(result) = result {
                    if result.code == 0 {
                        let value = result.stdout.trim();
                        if !value.is_empty() {
                            return Ok(value.to_string());
                        }
                    }
                }
            }
            Err("Multiple Git remotes are configured. Configure branch.<name>.remote or remote.pushDefault first.".into())
        }
    }
}

fn parse_tracking_remote(tracking: Option<&str>) -> Option<String> {
    tracking
        .and_then(|value| value.split('/').next())
        .filter(|value| !value.is_empty())
        .map(str::to_string)
}

#[derive(Clone)]
struct IndexEntry {
    mode: String,
    hash: String,
    stage: String,
    path: String,
}

fn parse_index_entries(stdout: &str) -> Vec<IndexEntry> {
    stdout
        .split('\0')
        .filter(|record| !record.is_empty())
        .filter_map(|record| {
            let (meta, path) = record.split_once('\t')?;
            let fields: Vec<&str> = meta.split_whitespace().collect();
            if fields.len() < 3 {
                return None;
            }
            Some(IndexEntry {
                mode: fields[0].to_string(),
                hash: fields[1].to_string(),
                stage: fields[2].to_string(),
                path: path.to_string(),
            })
        })
        .collect()
}

async fn commit_scoped_staged(
    repo: &Repo,
    message: &str,
    selected: &[String],
) -> Result<String, String> {
    let mut status_args = args(&["status", "--porcelain=v2", "-z", "--"]);
    status_args.extend(selected.iter().map(|path| literal_pathspec(path)));
    let scoped_status = git_ok(
        &repo.root,
        &status_args,
        "git status selected paths",
        TIMEOUT,
    )
    .await?;
    let scoped = parse_status(&scoped_status);
    let mut cleanup: BTreeSet<String> = selected.iter().cloned().collect();
    for entry in &scoped.entries {
        if selected.iter().any(|path| path == &entry.path) {
            if let Some(original) = &entry.original {
                cleanup.insert(original.clone());
            }
        }
    }
    let cleanup: Vec<String> = cleanup.into_iter().collect();

    let mut ls_files_args = args(&["ls-files", "--stage", "-z", "--"]);
    ls_files_args.extend(selected.iter().map(|path| literal_pathspec(path)));
    let staged_list = git_ok(
        &repo.root,
        &ls_files_args,
        "git ls-files selected staged entries",
        TIMEOUT,
    )
    .await?;
    let staged = parse_index_entries(&staged_list);
    if staged.iter().any(|entry| entry.stage != "0") {
        return Err("Cannot commit selected staged paths while index conflicts exist.".into());
    }

    let head = git(
        &repo.root,
        &args(&["rev-parse", "--verify", "HEAD"]),
        TIMEOUT,
    )
    .await;
    let parent = head
        .ok()
        .filter(|output| output.code == 0)
        .map(|output| output.stdout.trim().to_string())
        .filter(|value| !value.is_empty());

    let temp_dir = std::env::temp_dir().join(format!(
        "zcode-git-index-{}-{}",
        std::process::id(),
        chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0)
    ));
    std::fs::create_dir_all(&temp_dir).map_err(|error| error.to_string())?;
    let index_path = temp_dir.join("index");
    let index_value = index_path.to_string_lossy().to_string();
    let env = [("GIT_INDEX_FILE", index_value.as_str())];

    let result = async {
        let read_tree = if let Some(parent) = &parent {
            args(&["read-tree", parent])
        } else {
            args(&["read-tree", "--empty"])
        };
        match git_with_env(&repo.root, &read_tree, &env, TIMEOUT).await {
            Ok(output) if output.code == 0 => {}
            Ok(output) => {
                return Err(format_git_failure(
                    "git read-tree selected commit base",
                    &output,
                ))
            }
            Err(error) => return Err(String::from(error)),
        }
        if !cleanup.is_empty() {
            let mut command = args(&["update-index", "--force-remove", "--"]);
            command.extend(cleanup.iter().map(|path| literal_pathspec(path)));
            match git_with_env(&repo.root, &command, &env, TIMEOUT).await {
                Ok(output) if output.code == 0 => {}
                Ok(output) => {
                    return Err(format_git_failure(
                        "git update-index remove selected paths",
                        &output,
                    ))
                }
                Err(error) => return Err(String::from(error)),
            }
        }
        for entry in &staged {
            let cacheinfo = format!("{},{},{}", entry.mode, entry.hash, entry.path);
            match git_with_env(
                &repo.root,
                &args(&["update-index", "--add", "--cacheinfo", &cacheinfo]),
                &env,
                TIMEOUT,
            )
            .await
            {
                Ok(output) if output.code == 0 => {}
                Ok(output) => {
                    return Err(format_git_failure(
                        "git update-index add selected paths",
                        &output,
                    ))
                }
                Err(error) => return Err(String::from(error)),
            }
        }
        match git_with_env(&repo.root, &args(&["commit", "-m", message]), &env, TIMEOUT).await {
            Ok(output) if output.code == 0 => {}
            Ok(output) => {
                return Err(format_git_failure(
                    "git commit selected staged paths",
                    &output,
                ))
            }
            Err(error) => return Err(String::from(error)),
        }
        let hash = git_ok(
            &repo.root,
            &args(&["rev-parse", "HEAD"]),
            "git rev-parse selected commit HEAD",
            TIMEOUT,
        )
        .await?;
        if !cleanup.is_empty() {
            let mut command = args(&["reset", "--quiet", "HEAD", "--"]);
            command.extend(cleanup.iter().map(|path| literal_pathspec(path)));
            git_ok(
                &repo.root,
                &command,
                "git reset selected committed paths",
                TIMEOUT,
            )
            .await?;
        }
        Ok(hash.trim().to_string())
    }
    .await;

    let _ = std::fs::remove_dir_all(&temp_dir);
    result
}

/// Gather the branch, changed files and diff excerpts used to generate a commit message.
/// Mirrors `gitService.generateCommitMessage`'s inputs (staged + optionally unstaged files).
pub async fn commit_message_context(value: &J) -> Result<J, String> {
    let workspace = workspace_param(value)?;
    let include_unstaged = value
        .get("includeUnstaged")
        .and_then(|v| v.as_bool())
        .unwrap_or(true);
    let (repo, data) = status(&workspace).await?;
    let mut files = changes_for_source(&repo, &data, "staged");
    if include_unstaged {
        files.extend(changes_for_source(&repo, &data, "unstaged"));
    }
    let mut diffs = Vec::new();
    for file in files.iter().take(8) {
        let path = file.get("path").and_then(|v| v.as_str()).unwrap_or("");
        let staged = file
            .get("isStaged")
            .and_then(|v| v.as_bool())
            .unwrap_or(false);
        let query = json!({
            "workspacePath": workspace,
            "path": path,
            "sourceId": if staged { "staged" } else { "unstaged" },
        });
        if let Ok(diff) = get_diff(&query).await {
            if diff.get("patch").is_some_and(|v| !v.is_null())
                || diff
                    .get("summary")
                    .and_then(|v| v.as_str())
                    .is_some_and(|v| !v.is_empty())
            {
                diffs.push(json!({
                    "path": file.get("repoRelativePath").cloned().unwrap_or(json!(path)),
                    "patch": diff.get("patch").cloned().unwrap_or(J::Null),
                    "summary": diff.get("summary").cloned().unwrap_or(J::Null),
                }));
            }
        }
    }
    Ok(json!({
        "branchName": data.branch,
        "files": files,
        "diffs": diffs,
    }))
}

pub async fn dispatch(method: &str, value: &J) -> Result<J, String> {
    match method {
        "getRepositorySummary" => {
            let workspace = workspace_param(value)?;
            let (repo, data) = status(&workspace).await?;
            Ok(summary(&repo, &data))
        }
        "getWorkspaceRepositoryInfo" => {
            let workspace = workspace_param(value)?;
            workspace_repository_info(&workspace).await
        }
        "getLocalBranches" => {
            let workspace = workspace_param(value)?;
            let (repo, data) = status(&workspace).await?;
            if !repo.is_repository {
                return Ok(json!({
                    "headRefType": data.head,
                    "currentBranchName": data.branch,
                    "branches": []
                }));
            }
            let output = git_ok(
                &repo.root,
                &args(&[
                    "for-each-ref",
                    "refs/heads",
                    "--format=%(refname:short)%00%(upstream:short)%00%(objectname)%00%(committerdate:unix)",
                ]),
                "git for-each-ref refs/heads",
                TIMEOUT,
            )
            .await?;
            let current = (data.head == "branch")
                .then(|| data.branch.clone())
                .flatten();
            Ok(json!({
                "headRefType": data.head,
                "currentBranchName": data.branch,
                "branches": parse_branch_ref_records(&output, current.as_deref())
            }))
        }
        "getCommitGraph" => {
            let workspace = workspace_param(value)?;
            let repo = resolve(&workspace).await?;
            if !repo.is_repository {
                return Ok(json!({"commits": [], "hasMore": false}));
            }
            let max_count = normalize_graph_max_count(value.get("maxCount"));
            let skip = normalize_graph_skip(value.get("skip"));
            let output = git(
                &repo.root,
                &args(&[
                    "log",
                    "HEAD",
                    "--branches",
                    "--tags",
                    "--remotes",
                    "--date-order",
                    "--topo-order",
                    &format!("--skip={skip}"),
                    &format!("--max-count={}", max_count + 1),
                    "--format=%H%x00%P%x00%an%x00%at%x00%s%x00%D%x1e",
                ]),
                TIMEOUT,
            )
            .await;
            let Ok(output) = output else {
                return Ok(json!({"commits": [], "hasMore": false}));
            };
            if output.code != 0 {
                let stderr = output.stderr.to_lowercase();
                if stderr.contains("does not have any commits yet")
                    || stderr.contains("your current branch")
                    || stderr.contains("bad default revision")
                    || stderr.contains("ambiguous argument 'head'")
                {
                    return Ok(json!({"commits": [], "hasMore": false}));
                }
                return Err(format_git_failure("git log visible refs", &output));
            }
            let mut commits = parse_graph_records(&output.stdout);
            let has_more = commits.len() as i64 > max_count;
            commits.truncate(max_count as usize);
            Ok(json!({"commits": commits, "hasMore": has_more}))
        }
        "switchBranch" => {
            let workspace = workspace_param(value)?;
            let target = value
                .get("targetBranchName")
                .and_then(|target| target.as_str())
                .unwrap_or("");
            switch_branch(&workspace, target).await
        }
        "createBranchAndSwitch" => {
            let workspace = workspace_param(value)?;
            let branch = value
                .get("branchName")
                .and_then(|branch| branch.as_str())
                .unwrap_or("");
            let start = value.get("startPoint").and_then(|start| start.as_str());
            create_branch_and_switch(&workspace, branch, start).await
        }
        "getChanges" => {
            let workspace = workspace_param(value)?;
            let source = value
                .get("sourceId")
                .and_then(|source| source.as_str())
                .unwrap_or("unstaged");
            let (repo, data) = status(&workspace).await?;
            if !repo.is_repository {
                return Ok(json!([]));
            }
            Ok(json!(changes_for_source(&repo, &data, source)))
        }
        "getIgnoredPaths" => {
            let workspace = workspace_param(value)?;
            let repo = resolve(&workspace).await?;
            let inputs = paths_param(value);
            if !repo.is_repository || inputs.is_empty() {
                return Ok(json!([]));
            }
            let mut pairs: Vec<(String, String)> = Vec::new();
            for input in inputs {
                let absolute = if Path::new(&input).is_absolute() {
                    PathBuf::from(&input)
                } else {
                    Path::new(&workspace).join(&input)
                };
                let Ok(relative) = normalize_input_path(&repo, &input) else {
                    continue;
                };
                pairs.push((absolute.to_string_lossy().to_string(), relative));
            }
            if pairs.is_empty() {
                return Ok(json!([]));
            }
            let mut command = args(&["check-ignore", "--"]);
            command.extend(pairs.iter().map(|(_, relative)| relative.clone()));
            let output = git(&repo.root, &command, TIMEOUT)
                .await
                .map_err(String::from)?;
            if output.code == 1 {
                return Ok(json!([]));
            }
            if output.code != 0 {
                return Err(format_git_failure("git check-ignore", &output));
            }
            let ignored: BTreeSet<String> = output
                .stdout
                .lines()
                .filter(|line| !line.trim().is_empty())
                .map(normalize_git_path)
                .collect();
            Ok(json!(pairs
                .into_iter()
                .filter(|(_, relative)| ignored.contains(relative))
                .map(|(absolute, _)| absolute)
                .collect::<Vec<_>>()))
        }
        "getDiff" => get_diff(value).await,
        "getBranchComparison" => {
            let workspace = workspace_param(value)?;
            let (repo, data) = status(&workspace).await?;
            Ok(branch_comparison(&repo, &data).await)
        }
        "stagePaths" => {
            let workspace = workspace_param(value)?;
            let repo = resolve(&workspace).await?;
            if !repo.is_repository {
                return Err("Cannot stage paths: workspace is not inside a Git repository".into());
            }
            let paths = normalize_paths(&repo, &paths_param(value))?;
            if paths.is_empty() {
                return Ok(J::Null);
            }
            let mut command = args(&["add", "--"]);
            command.extend(paths.iter().map(|path| literal_pathspec(path)));
            git_ok(&repo.root, &command, "git add", TIMEOUT).await?;
            Ok(J::Null)
        }
        "unstagePaths" => {
            let workspace = workspace_param(value)?;
            let repo = resolve(&workspace).await?;
            if !repo.is_repository {
                return Err(
                    "Cannot unstage paths: workspace is not inside a Git repository".into(),
                );
            }
            let paths = normalize_paths(&repo, &paths_param(value))?;
            if paths.is_empty() {
                return Ok(J::Null);
            }
            let mut command = args(&["restore", "--staged", "--"]);
            command.extend(paths.iter().map(|path| literal_pathspec(path)));
            git_ok(&repo.root, &command, "git restore --staged", TIMEOUT).await?;
            Ok(J::Null)
        }
        "discardPaths" => {
            let workspace = workspace_param(value)?;
            let repo = resolve(&workspace).await?;
            if !repo.is_repository {
                return Err(
                    "Cannot discard paths: workspace is not inside a Git repository".into(),
                );
            }
            let paths = normalize_paths(&repo, &paths_param(value))?;
            if paths.is_empty() {
                return Ok(J::Null);
            }
            let staged = value
                .get("staged")
                .and_then(|staged| staged.as_bool())
                .unwrap_or(false);
            let mut command = if staged {
                args(&["restore", "--source=HEAD", "--staged", "--worktree", "--"])
            } else {
                args(&["restore", "--worktree", "--"])
            };
            command.extend(paths.iter().map(|path| literal_pathspec(path)));
            git_ok(&repo.root, &command, "git restore", TIMEOUT).await?;
            Ok(J::Null)
        }
        "generateCommitMessage" => Err("Commit message generation is not available.".into()),
        "commit" => {
            let workspace = workspace_param(value)?;
            let repo = resolve(&workspace).await?;
            if !repo.is_repository {
                return Err(
                    "Cannot commit changes: workspace is not inside a Git repository".into(),
                );
            }
            let message = value
                .get("message")
                .and_then(|message| message.as_str())
                .unwrap_or("")
                .trim()
                .to_string();
            if message.is_empty() {
                return Err("Commit message cannot be empty".into());
            }
            let selected = normalize_paths(&repo, &paths_param(value))?;
            let staged_only = value
                .get("stagedOnly")
                .and_then(|staged| staged.as_bool())
                .unwrap_or(false);
            let commit_hash = if staged_only && !selected.is_empty() {
                commit_scoped_staged(&repo, &message, &selected).await?
            } else {
                let mut command = args(&["commit", "-m", &message]);
                if !selected.is_empty() {
                    command.push("--".into());
                    command.extend(selected.iter().map(|path| literal_pathspec(path)));
                }
                git_ok(&repo.root, &command, "git commit", TIMEOUT).await?;
                git_ok(
                    &repo.root,
                    &args(&["rev-parse", "HEAD"]),
                    "git rev-parse HEAD",
                    TIMEOUT,
                )
                .await?
                .trim()
                .to_string()
            };
            let (repo, data) = status(&workspace).await?;
            Ok(json!({"commitHash": commit_hash, "summary": summary(&repo, &data)}))
        }
        "push" => {
            let workspace = workspace_param(value)?;
            let (repo, data) = status(&workspace).await?;
            if !repo.is_repository {
                return Err("Cannot push changes: workspace is not inside a Git repository".into());
            }
            if data.head != "branch" || data.branch.as_deref().unwrap_or("").trim().is_empty() {
                return Err("Cannot push while HEAD is detached.".into());
            }
            let branch = data.branch.clone().unwrap_or_default();
            let has_tracking = data.tracking.is_some();
            let remote = if has_tracking {
                parse_tracking_remote(data.tracking.as_deref())
            } else {
                Some(resolve_push_remote(&repo, &branch).await?)
            };
            let command = push_command(has_tracking, remote.as_deref(), &branch)?;
            git_ok(&repo.root, &command, "git push", PUSH_TIMEOUT).await?;
            let (repo, next) = status(&workspace).await?;
            Ok(json!({
                "branchName": branch,
                "trackingBranchName": next.tracking,
                "remoteName": remote.or_else(|| parse_tracking_remote(next.tracking.as_deref())),
                "setUpstream": !has_tracking,
                "summary": summary(&repo, &next)
            }))
        }
        "getIdentity" => {
            let workspace = workspace_param(value)?;
            get_identity(&workspace).await
        }
        "refresh" => {
            let workspace = workspace_param(value)?;
            let include_identity = value
                .get("includeIdentity")
                .and_then(|include| include.as_bool())
                .unwrap_or(false);
            let include_branch = value
                .get("includeBranchComparison")
                .and_then(|include| include.as_bool())
                .unwrap_or(false);
            let (repo, data) = status(&workspace).await?;
            if !repo.is_repository {
                return Ok(json!({
                    "summary": summary(&repo, &data),
                    "identity": J::Null,
                    "unstagedChanges": [],
                    "stagedChanges": [],
                    "branchComparison": J::Null
                }));
            }
            let identity = if include_identity {
                get_identity(&workspace).await?
            } else {
                J::Null
            };
            let comparison = if include_branch {
                branch_comparison(&repo, &data).await
            } else {
                J::Null
            };
            Ok(json!({
                "summary": summary(&repo, &data),
                "identity": identity,
                "unstagedChanges": changes_for_source(&repo, &data, "unstaged"),
                "stagedChanges": changes_for_source(&repo, &data, "staged"),
                "branchComparison": comparison
            }))
        }
        _ => Ok(J::Null),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Child-process probe marker: the parent deliberately keeps the child's stdin pipe open,
    /// so this test proves `git` never reads/inherits it (W1).
    const STDIN_PROBE_ENV: &str = "ZCODE_TEST_GIT_STDIN_PROBE";

    /// Script used as `git`: reading stdin blocks forever unless the host handed it `/dev/null`.
    #[cfg(unix)]
    fn fake_git_reading_stdin(dir: &std::path::Path) -> std::path::PathBuf {
        use std::os::unix::fs::PermissionsExt;
        let path = dir.join("fake-git.sh");
        std::fs::write(
            &path,
            "#!/bin/sh\n# A git helper that probes stdin must see EOF, never the hostd pipe.\ncat >/dev/null\nprintf 'git version 2.99.0\\n'\n",
        )
        .unwrap();
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o755)).unwrap();
        path
    }

    #[cfg(unix)]
    fn run_child_probe(exe_filter: &str, fake_git: &std::path::Path) -> bool {
        let exe = std::env::current_exe().expect("test executable");
        let mut child = std::process::Command::new(exe)
            .args(["--exact", exe_filter, "--nocapture"])
            .env(STDIN_PROBE_ENV, "1")
            .env("ZCODE_GIT_BINARY", fake_git)
            .stdin(Stdio::piped())
            .stdout(Stdio::null())
            .stderr(Stdio::inherit())
            .spawn()
            .expect("spawn probe child");
        // Keep the write end open for the whole probe. If git inherited it, `cat` never sees EOF.
        let _stdin = child.stdin.take().expect("child stdin");
        let deadline = std::time::Instant::now() + Duration::from_secs(60);
        loop {
            if let Some(status) = child.try_wait().expect("probe wait") {
                return status.success();
            }
            if std::time::Instant::now() > deadline {
                let _ = child.kill();
                let _ = child.wait();
                return false;
            }
            std::thread::sleep(Duration::from_millis(50));
        }
    }

    /// Only runs inside the spawned probe child (see `git_dispatch_ignores_an_open_stdin_pipe`).
    #[cfg(unix)]
    #[tokio::test]
    async fn git_stdin_child_probe() {
        if std::env::var(STDIN_PROBE_ENV).is_err() {
            return;
        }
        let home = temp_dir("stdin-probe-home");
        let workspace = temp_dir("stdin-probe-workspace");
        std::fs::create_dir_all(&home).unwrap();
        std::fs::create_dir_all(&workspace).unwrap();
        let query = json!({"workspacePath": workspace.to_string_lossy()});
        let result = tokio::time::timeout(
            Duration::from_secs(10),
            dispatch("getRepositorySummary", &query),
        )
        .await;
        assert!(
            result.is_ok(),
            "git dispatch blocked on the inherited stdin pipe (W1 regression)"
        );
        std::fs::remove_dir_all(home).ok();
        std::fs::remove_dir_all(workspace).ok();
    }

    /// W1: hostd's stdin is the JSON-RPC pipe. The git child must not inherit it.
    #[cfg(unix)]
    #[test]
    fn git_dispatch_ignores_an_open_stdin_pipe() {
        let script_dir = temp_dir("stdin-probe-scripts");
        std::fs::create_dir_all(&script_dir).unwrap();
        let fake_git = fake_git_reading_stdin(&script_dir);
        assert!(
            run_child_probe("git::tests::git_stdin_child_probe", &fake_git),
            "git child inherited the host's open stdin pipe"
        );
        std::fs::remove_dir_all(script_dir).ok();
    }

    #[tokio::test]
    async fn read_capped_stops_one_byte_past_the_limit() {
        let data = [b'x'; 64];
        let (out, truncated) = read_capped(Some(&data[..]), 10).await.unwrap();
        assert_eq!(out.len(), 11);
        assert!(truncated);
        let (out, truncated) = read_capped(Some(&b"short"[..]), 10).await.unwrap();
        assert_eq!(out, b"short");
        assert!(!truncated);
    }

    fn temp_dir(tag: &str) -> PathBuf {
        std::env::temp_dir().join(format!(
            "zcode-git-{tag}-{}-{}",
            std::process::id(),
            chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0)
        ))
    }

    async fn init_repo(tag: &str) -> PathBuf {
        let root = temp_dir(tag);
        std::fs::create_dir_all(&root).unwrap();
        git_ok(&root, &args(&["init", "-q"]), "git init", TIMEOUT)
            .await
            .unwrap();
        git_ok(
            &root,
            &args(&["config", "user.name", "ZCode Test"]),
            "git config user.name",
            TIMEOUT,
        )
        .await
        .unwrap();
        git_ok(
            &root,
            &args(&["config", "user.email", "test@example.com"]),
            "git config user.email",
            TIMEOUT,
        )
        .await
        .unwrap();
        git_ok(
            &root,
            &args(&["config", "commit.gpgsign", "false"]),
            "git config commit.gpgsign",
            TIMEOUT,
        )
        .await
        .unwrap();
        root
    }

    fn workspace(root: &Path) -> String {
        root.to_string_lossy().to_string()
    }

    fn bool_at(value: &J, key: &str) -> bool {
        value
            .get(key)
            .and_then(|value| value.as_bool())
            .unwrap_or(false)
    }

    #[tokio::test]
    async fn status_and_refresh_track_changes() {
        let root = init_repo("status").await;
        std::fs::write(root.join("a.txt"), "one\n").unwrap();
        let ws = workspace(&root);

        let summary = dispatch("getRepositorySummary", &json!({"workspacePath": ws}))
            .await
            .unwrap();
        assert!(bool_at(&summary, "isRepository"));
        assert!(bool_at(&summary, "isGitAvailable"));
        assert!(bool_at(&summary, "isDirty"));
        assert_eq!(summary["workspaceInRepoPath"], ".");

        let unstaged = dispatch(
            "getChanges",
            &json!({"workspacePath": ws, "sourceId": "unstaged"}),
        )
        .await
        .unwrap();
        let changes = unstaged.as_array().unwrap();
        assert_eq!(changes.len(), 1);
        assert_eq!(changes[0]["section"], "untracked");
        assert_eq!(changes[0]["kind"], "added");
        assert_eq!(changes[0]["added"], 1);

        let refresh = dispatch(
            "refresh",
            &json!({"workspacePath": ws, "includeIdentity": true}),
        )
        .await
        .unwrap();
        assert_eq!(refresh["unstagedChanges"].as_array().unwrap().len(), 1);
        assert_eq!(refresh["identity"]["userName"], "ZCode Test");
        assert_eq!(refresh["summary"]["branchName"], summary["branchName"]);

        std::fs::remove_dir_all(root).ok();
    }

    #[tokio::test]
    async fn stage_unstage_commit_and_diff_roundtrip() {
        let root = init_repo("commit").await;
        std::fs::write(root.join("a.txt"), "one\n").unwrap();
        let ws = workspace(&root);

        dispatch(
            "stagePaths",
            &json!({"workspacePath": ws, "paths": [root.join("a.txt").to_string_lossy()]}),
        )
        .await
        .unwrap();
        let staged = dispatch(
            "getChanges",
            &json!({"workspacePath": ws, "sourceId": "staged"}),
        )
        .await
        .unwrap();
        assert_eq!(staged.as_array().unwrap().len(), 1);
        assert_eq!(staged[0]["section"], "staged");

        let diff = dispatch(
            "getDiff",
            &json!({
                "workspacePath": ws,
                "path": root.join("a.txt").to_string_lossy(),
                "sourceId": "staged"
            }),
        )
        .await
        .unwrap();
        assert_eq!(diff["availability"], "patch");
        assert!(diff["patch"].as_str().unwrap().contains("+one"));
        // A newly added file has no HEAD blob, so the host (like the official one) omits the
        // complete-content pair instead of guessing an empty "before" side.
        assert!(diff["beforeContent"].is_null());
        assert!(diff["afterContent"].is_null());

        let commit = dispatch(
            "commit",
            &json!({
                "workspacePath": ws,
                "message": "initial",
                "paths": [root.join("a.txt").to_string_lossy()],
                "stagedOnly": true
            }),
        )
        .await
        .unwrap();
        assert_eq!(commit["commitHash"].as_str().unwrap().len(), 40);
        assert!(!bool_at(&commit["summary"], "isDirty"));

        std::fs::write(root.join("a.txt"), "two\n").unwrap();
        let unstaged_diff = dispatch(
            "getDiff",
            &json!({
                "workspacePath": ws,
                "path": root.join("a.txt").to_string_lossy(),
                "sourceId": "unstaged"
            }),
        )
        .await
        .unwrap();
        assert_eq!(unstaged_diff["availability"], "patch");
        assert!(unstaged_diff["patch"].as_str().unwrap().contains("+two"));
        assert_eq!(unstaged_diff["beforeContent"], "one\n");
        assert_eq!(unstaged_diff["afterContent"], "two\n");

        dispatch(
            "unstagePaths",
            &json!({"workspacePath": ws, "paths": [root.join("a.txt").to_string_lossy()]}),
        )
        .await
        .unwrap();
        let staged = dispatch(
            "getChanges",
            &json!({"workspacePath": ws, "sourceId": "staged"}),
        )
        .await
        .unwrap();
        assert!(staged.as_array().unwrap().is_empty());

        std::fs::remove_dir_all(root).ok();
    }

    #[tokio::test]
    async fn branches_graph_and_identity() {
        let root = init_repo("branches").await;
        std::fs::write(root.join("a.txt"), "one\n").unwrap();
        let ws = workspace(&root);
        git_ok(&root, &args(&["add", "a.txt"]), "git add", TIMEOUT)
            .await
            .unwrap();
        git_ok(
            &root,
            &args(&["commit", "-m", "initial"]),
            "git commit",
            TIMEOUT,
        )
        .await
        .unwrap();

        let created = dispatch(
            "createBranchAndSwitch",
            &json!({"workspacePath": ws, "branchName": "feature"}),
        )
        .await
        .unwrap();
        assert!(bool_at(&created, "ok"));
        assert!(bool_at(&created, "created"));
        assert_eq!(created["branchName"], "feature");

        let branches = dispatch("getLocalBranches", &json!({"workspacePath": ws}))
            .await
            .unwrap();
        let names: Vec<&str> = branches["branches"]
            .as_array()
            .unwrap()
            .iter()
            .filter_map(|branch| branch["name"].as_str())
            .collect();
        assert!(names.contains(&"feature"));
        assert_eq!(branches["currentBranchName"], "feature");

        let graph = dispatch("getCommitGraph", &json!({"workspacePath": ws}))
            .await
            .unwrap();
        assert_eq!(graph["commits"].as_array().unwrap().len(), 1);
        assert_eq!(graph["commits"][0]["subject"], "initial");

        let identity = dispatch("getIdentity", &json!({"workspacePath": ws}))
            .await
            .unwrap();
        assert_eq!(identity["userName"], "ZCode Test");
        assert_eq!(identity["userEmail"], "test@example.com");

        let switched = dispatch(
            "switchBranch",
            &json!({"workspacePath": ws, "targetBranchName": "master"}),
        )
        .await
        .unwrap();
        if switched["ok"].as_bool() != Some(true) {
            let fallback = dispatch(
                "switchBranch",
                &json!({"workspacePath": ws, "targetBranchName": "main"}),
            )
            .await
            .unwrap();
            assert!(bool_at(&fallback, "ok"), "switch result: {fallback}");
        }

        std::fs::remove_dir_all(root).ok();
    }

    /// A tracking branch whose name starts with `-` (legal for git) used to be rejected by
    /// the option-injection guard and returned as an empty comparison, indistinguishable from
    /// "no changes"/"no upstream". With `--end-of-options` the comparison must work; without
    /// support the response must say it is unavailable instead of looking empty.
    #[tokio::test]
    async fn branch_comparison_handles_dash_prefixed_upstream() {
        let root = init_repo("dash-upstream").await;
        std::fs::write(root.join("a.txt"), "one\n").unwrap();
        git_ok(&root, &args(&["add", "a.txt"]), "git add", TIMEOUT)
            .await
            .unwrap();
        git_ok(
            &root,
            &args(&["commit", "-m", "initial"]),
            "git commit",
            TIMEOUT,
        )
        .await
        .unwrap();
        let branch = git_ok(
            &root,
            &args(&["symbolic-ref", "--short", "HEAD"]),
            "git symbolic-ref",
            TIMEOUT,
        )
        .await
        .unwrap()
        .trim()
        .to_string();
        // A local upstream is the case where `git status` prints the shorthand without a remote
        // prefix, i.e. `# branch.upstream -x` (a remote-tracking ref would print `origin/-x`,
        // which does not start with `-` and never hits the guard under test).
        git_ok(
            &root,
            &args(&["update-ref", "refs/heads/-x", "HEAD"]),
            "git update-ref",
            TIMEOUT,
        )
        .await
        .unwrap();
        git_ok(
            &root,
            &args(&["config", &format!("branch.{branch}.remote"), "."]),
            "git config",
            TIMEOUT,
        )
        .await
        .unwrap();
        git_ok(
            &root,
            &args(&["config", &format!("branch.{branch}.merge"), "refs/heads/-x"]),
            "git config",
            TIMEOUT,
        )
        .await
        .unwrap();
        std::fs::write(root.join("b.txt"), "two\n").unwrap();
        git_ok(&root, &args(&["add", "b.txt"]), "git add", TIMEOUT)
            .await
            .unwrap();
        git_ok(
            &root,
            &args(&["commit", "-m", "second"]),
            "git commit",
            TIMEOUT,
        )
        .await
        .unwrap();

        let ws = workspace(&root);
        let comparison = dispatch("getBranchComparison", &json!({"workspacePath": ws}))
            .await
            .unwrap();
        if git_supports_end_of_options(&root).await {
            assert!(
                !comparison["comparisonLabel"].is_null(),
                "dash-prefixed upstream must be compared, got: {comparison}"
            );
            let changes = comparison["changes"].as_array().unwrap();
            assert!(
                changes
                    .iter()
                    .any(|change| change["repoRelativePath"] == "b.txt"),
                "comparison: {comparison}"
            );
            let diff = dispatch(
                "getDiff",
                &json!({
                    "workspacePath": ws,
                    "path": root.join("b.txt").to_string_lossy(),
                    "sourceId": "branch"
                }),
            )
            .await
            .unwrap();
            assert_eq!(diff["availability"], "patch", "diff: {diff}");
        } else {
            assert_eq!(comparison["availability"], "unavailable");
            assert!(comparison["summary"].as_str().unwrap().contains("2.24"));
        }

        std::fs::remove_dir_all(root).ok();
    }

    /// Only real git failures may be reported as `unavailable`: no upstream (fresh repo,
    /// local-only branch, detached HEAD), a gone upstream ref (pruned remote branch) and "not a
    /// repository" are normal states and must keep the plain empty result, or the pane turns
    /// them into an error panel.
    #[tokio::test]
    async fn branch_comparison_marks_failures_unavailable() {
        let root = init_repo("comparison-unavailable").await;
        std::fs::write(root.join("a.txt"), "one\n").unwrap();
        git_ok(&root, &args(&["add", "a.txt"]), "git add", TIMEOUT)
            .await
            .unwrap();
        git_ok(
            &root,
            &args(&["commit", "-m", "initial"]),
            "git commit",
            TIMEOUT,
        )
        .await
        .unwrap();
        let ws = workspace(&root);
        let (repo, _) = status(&ws).await.unwrap();

        let mut no_upstream = StatusData::empty();
        no_upstream.branch = Some("master".into());
        let missing = branch_comparison(&repo, &no_upstream).await;
        assert!(
            missing.get("availability").is_none(),
            "no upstream is not a failure: {missing}"
        );
        assert!(missing["changes"].as_array().unwrap().is_empty());

        // A configured upstream whose ref is gone (remote branch deleted + `git fetch
        // --prune`) is a normal state: `git status` keeps printing it, but it must not turn
        // the pane into an error panel.
        let mut gone_upstream = StatusData::empty();
        gone_upstream.branch = Some("master".into());
        gone_upstream.tracking = Some("refs/heads/no-such-upstream".into());
        let gone = branch_comparison(&repo, &gone_upstream).await;
        assert!(
            gone.get("availability").is_none(),
            "gone upstream is not a failure: {gone}"
        );
        assert!(gone["changes"].as_array().unwrap().is_empty());

        // A ref that still resolves but points at a deleted object is a real failure: the
        // existence check passes and the diff itself must report `unavailable`.
        let orphan = git_ok(
            &root,
            &args(&["commit-tree", "HEAD^{tree}", "-m", "orphan"]),
            "git commit-tree",
            TIMEOUT,
        )
        .await
        .unwrap()
        .trim()
        .to_string();
        git_ok(
            &root,
            &args(&["update-ref", "refs/heads/broken-upstream", &orphan]),
            "git update-ref",
            TIMEOUT,
        )
        .await
        .unwrap();
        std::fs::remove_file(
            root.join(".git/objects")
                .join(&orphan[..2])
                .join(&orphan[2..]),
        )
        .unwrap();
        let mut broken_upstream = StatusData::empty();
        broken_upstream.branch = Some("master".into());
        broken_upstream.tracking = Some("refs/heads/broken-upstream".into());
        let failed = branch_comparison(&repo, &broken_upstream).await;
        assert_eq!(
            failed["availability"], "unavailable",
            "comparison: {failed}"
        );
        assert!(failed["changes"].as_array().unwrap().is_empty());
        assert!(!failed["summary"].as_str().unwrap().is_empty());

        std::fs::remove_dir_all(root).ok();
    }

    /// A branch such as `-x/main` is a valid ref (only `git check-ref-format --branch`
    /// rejects it as a UI convenience), can be HEAD, and `git push --set-upstream --`
    /// handles it once `--` terminates option parsing.
    #[tokio::test]
    async fn push_sets_upstream_for_dash_prefixed_branch() {
        let root = init_repo("push-dash").await;
        std::fs::write(root.join("a.txt"), "one\n").unwrap();
        git_ok(&root, &args(&["add", "a.txt"]), "git add", TIMEOUT)
            .await
            .unwrap();
        git_ok(
            &root,
            &args(&["commit", "-m", "initial"]),
            "git commit",
            TIMEOUT,
        )
        .await
        .unwrap();
        git_ok(
            &root,
            &args(&["update-ref", "refs/heads/-x/main", "HEAD"]),
            "git update-ref",
            TIMEOUT,
        )
        .await
        .unwrap();
        git_ok(
            &root,
            &args(&["symbolic-ref", "HEAD", "refs/heads/-x/main"]),
            "git symbolic-ref",
            TIMEOUT,
        )
        .await
        .unwrap();

        let remote = temp_dir("push-dash-remote");
        std::fs::create_dir_all(&remote).unwrap();
        git_ok(
            &remote,
            &args(&["init", "--bare", "-q"]),
            "git init --bare",
            TIMEOUT,
        )
        .await
        .unwrap();
        let remote_path = remote.to_string_lossy().to_string();
        git_ok(
            &root,
            &args(&["remote", "add", "origin", remote_path.as_str()]),
            "git remote add",
            TIMEOUT,
        )
        .await
        .unwrap();

        let ws = workspace(&root);
        let pushed = dispatch("push", &json!({"workspacePath": ws}))
            .await
            .unwrap();
        assert!(bool_at(&pushed, "setUpstream"), "push: {pushed}");
        assert_eq!(pushed["branchName"], "-x/main");
        let remote_ref = git_ok(
            &remote,
            &args(&["rev-parse", "--verify", "refs/heads/-x/main"]),
            "git rev-parse",
            TIMEOUT,
        )
        .await
        .unwrap();
        assert!(!remote_ref.trim().is_empty());

        std::fs::remove_dir_all(root).ok();
        std::fs::remove_dir_all(remote).ok();
    }

    #[tokio::test]
    async fn untracked_diff_is_unified_patch() {
        let root = init_repo("untracked").await;
        std::fs::write(root.join("new.txt"), "hello\nworld\n").unwrap();
        let ws = workspace(&root);
        let diff = dispatch(
            "getDiff",
            &json!({
                "workspacePath": ws,
                "path": root.join("new.txt").to_string_lossy(),
                "sourceId": "unstaged"
            }),
        )
        .await
        .unwrap();
        assert_eq!(diff["availability"], "patch");
        let patch = diff["patch"].as_str().unwrap();
        assert!(patch.starts_with("--- /dev/null\n+++ b/new.txt\n"));
        assert!(patch.contains("+hello\n+world\n"));
        assert_eq!(diff["beforeContent"], "");
        assert_eq!(diff["afterContent"], "hello\nworld\n");

        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn push_command_terminates_options_and_accepts_dash_names() {
        let command = push_command(false, Some("origin"), "feature").unwrap();
        assert_eq!(
            command,
            vec![
                "push".to_string(),
                "--set-upstream".to_string(),
                "--".to_string(),
                "origin".to_string(),
                "feature".to_string(),
            ]
        );
        assert!(command.iter().any(|argument| argument == "--"));

        // `--` terminates option parsing, so names Git accepts with a leading `-`
        // (e.g. `-x/main`) are valid positionals and must not be refused here.
        assert_eq!(
            push_command(false, Some("origin"), "-x/main").unwrap(),
            vec![
                "push".to_string(),
                "--set-upstream".to_string(),
                "--".to_string(),
                "origin".to_string(),
                "-x/main".to_string(),
            ]
        );
        assert!(push_command(false, Some("-remote"), "feature").is_ok());

        assert_eq!(
            push_command(true, None, "feature").unwrap(),
            vec!["push".to_string()]
        );
        assert!(push_command(false, None, "feature").is_ok());

        for bad_branch in ["feature branch", "bad\u{0}branch", ""] {
            assert!(
                push_command(false, Some("origin"), bad_branch).is_err(),
                "branch {bad_branch:?} should be rejected"
            );
        }
        for bad_remote in ["origin remote", "bad\u{7f}remote", ""] {
            assert!(
                push_command(false, Some(bad_remote), "feature").is_err(),
                "remote {bad_remote:?} should be rejected"
            );
        }
    }

    #[test]
    fn git_version_gate_for_end_of_options() {
        assert_eq!(parse_git_version("git version 2.47.3\n"), Some((2, 47)));
        assert_eq!(
            parse_git_version("git version 2.24.0.windows.1\n"),
            Some((2, 24))
        );
        assert_eq!(parse_git_version("git version 2.23.0\n"), Some((2, 23)));
        assert_eq!(parse_git_version("git version 10.0.0\n"), Some((10, 0)));
        assert_eq!(
            parse_git_version("git version 2.24.0 (Apple Git-154)\n"),
            Some((2, 24))
        );
        assert_eq!(parse_git_version("fatal: not a git command\n"), None);
        assert_eq!(parse_git_version(""), None);

        assert!(git_version_supports_end_of_options("git version 2.24.0\n"));
        assert!(git_version_supports_end_of_options("git version 2.47.3\n"));
        assert!(!git_version_supports_end_of_options("git version 2.23.9\n"));
        assert!(!git_version_supports_end_of_options("garbage\n"));

        let mut arguments = vec!["diff"];
        push_end_of_options(&mut arguments, false);
        assert_eq!(arguments, vec!["diff"]);
        push_end_of_options(&mut arguments, true);
        assert_eq!(arguments, vec!["diff", "--end-of-options"]);
    }

    #[test]
    fn safe_git_name_rejects_option_like_tracking_refs() {
        assert!(is_safe_git_name("origin/main"));
        assert!(is_safe_git_name("v1.2.3"));
        assert!(is_safe_git_name("feature"));
        for bad in [
            "--output=/tmp/pwned",
            "--mirror",
            "-c",
            "org/main branch",
            "org/\tmain",
            "org/\nmain",
            "org/\u{0}main",
            "org/\u{1f}main",
            "org/\u{7f}main",
            "",
        ] {
            assert!(!is_safe_git_name(bad), "{bad:?} should be rejected");
        }
    }

    /// `git check-ref-format` accepts non-ASCII whitespace because Git inspects
    /// raw bytes: only bytes <= 0x20 and 0x7f are invalid, so U+00A0 / U+3000 /
    /// U+0085 are valid ref bytes. A Unicode-aware check would refuse a branch
    /// that Git itself created and pushed.
    #[test]
    fn safe_git_name_accepts_unicode_ref_bytes_git_allows() {
        for good in [
            "origin/a\u{00a0}b",
            "origin/a\u{3000}b",
            "origin/a\u{0085}b",
            "origin/a\u{200b}b",
            "origin/feature/\u{00f1}",
            "refs/heads/a\u{00a0}b",
        ] {
            assert!(is_safe_git_name(good), "{good:?} should be accepted");
        }
        // The regression surfaced through `push_command`: a local branch with such a
        // name and no upstream used to be refused before git ever saw it.
        assert!(push_command(false, Some("origin"), "a\u{00a0}b").is_ok());
    }

    /// Git allows a leading `-` in a ref, so the option-injection guard and "will git accept
    /// this name" are different questions. The positional check only covers the byte rule;
    /// `branch_comparison`/`get_diff` rely on `--end-of-options` for the leading dash.
    #[test]
    fn positional_git_argument_allows_dash_prefixed_refs() {
        assert!(!is_safe_git_name("-x/main"));
        assert!(is_safe_git_positional("-x/main"));
        assert!(is_safe_git_positional("origin/main"));
        for bad in [
            "",
            "org/main branch",
            "org/\tmain",
            "org/\nmain",
            "org/\u{0}main",
            "org/\u{7f}main",
        ] {
            assert!(!is_safe_git_positional(bad), "{bad:?} should be rejected");
        }
        // Non-ASCII whitespace stays valid: git compares raw ref bytes.
        assert!(is_safe_git_positional("-org/a\u{00a0}b"));
    }

    #[tokio::test]
    async fn discard_matches_only_the_selected_literal_path() {
        let root = init_repo("discard-literal").await;
        std::fs::write(root.join("a[1].txt"), "base\n").unwrap();
        std::fs::write(root.join("a1.txt"), "base\n").unwrap();
        git_ok(&root, &args(&["add", "-A"]), "add", TIMEOUT)
            .await
            .unwrap();
        git_ok(&root, &args(&["commit", "-m", "base"]), "commit", TIMEOUT)
            .await
            .unwrap();
        std::fs::write(root.join("a[1].txt"), "changed\n").unwrap();
        std::fs::write(root.join("a1.txt"), "changed\n").unwrap();
        dispatch(
            "discardPaths",
            &json!({
                "workspacePath": workspace(&root),
                "paths": [root.join("a[1].txt").to_string_lossy()]
            }),
        )
        .await
        .unwrap();
        assert_eq!(
            std::fs::read_to_string(root.join("a[1].txt")).unwrap(),
            "base\n",
            "the selected path is restored"
        );
        assert_eq!(
            std::fs::read_to_string(root.join("a1.txt")).unwrap(),
            "changed\n",
            "a glob-like sibling must not be touched"
        );
        std::fs::remove_dir_all(root).ok();
    }

    #[cfg(unix)]
    #[tokio::test]
    async fn discard_symlink_keeps_target_changes() {
        let root = init_repo("discard-symlink").await;
        std::fs::write(root.join("target.txt"), "base\n").unwrap();
        std::os::unix::fs::symlink("target.txt", root.join("link.txt")).unwrap();
        git_ok(&root, &args(&["add", "-A"]), "add", TIMEOUT)
            .await
            .unwrap();
        git_ok(&root, &args(&["commit", "-m", "base"]), "commit", TIMEOUT)
            .await
            .unwrap();
        // Both the link and its target have uncommitted changes.
        std::fs::write(root.join("target.txt"), "changed\n").unwrap();
        std::fs::remove_file(root.join("link.txt")).unwrap();
        std::os::unix::fs::symlink("other.txt", root.join("link.txt")).unwrap();
        dispatch(
            "discardPaths",
            &json!({
                "workspacePath": workspace(&root),
                "paths": [root.join("link.txt").to_string_lossy()]
            }),
        )
        .await
        .unwrap();
        assert_eq!(
            std::fs::read_to_string(root.join("target.txt")).unwrap(),
            "changed\n",
            "the unselected target's changes must survive"
        );
        assert_eq!(
            std::fs::read_link(root.join("link.txt")).unwrap(),
            std::path::PathBuf::from("target.txt"),
            "the link itself is restored"
        );
        std::fs::remove_dir_all(root).ok();
    }
}
