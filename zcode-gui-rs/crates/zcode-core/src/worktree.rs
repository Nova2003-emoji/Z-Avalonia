//! Managed git worktrees, ported from the official `git/managed-worktree` service.
//!
//! Layout: `<dataBaseDir>/.zcode/worktrees/<4-hex bucket>/<repo name>`. The single source of
//! truth is `git worktree list --porcelain -z` plus that layout; nothing is cached. Creation
//! also drives the session: it sends a `createSession` command to the agent with `cwd` and
//! `worktreeCreation` so the conversation runs inside the new checkout.
//!
//! Not ported: `.worktreeinclude` copying, fork (`carryChanges`) patch replay, per-task
//! ownership leases and the in-flight creation event stream.

use serde_json::{json, Value as J};
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::time::Duration;

use crate::pathutil::{normalize, real_or, same_path};

const GIT_TIMEOUT: Duration = Duration::from_secs(15);
const ADD_TIMEOUT: Duration = Duration::from_secs(10 * 60);
const REMOVE_TIMEOUT: Duration = Duration::from_secs(5 * 60);
const MAX_BUCKET_ATTEMPTS: usize = 64;
const OUTPUT_LIMIT: usize = 32 * 1024;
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
    }
    candidates
}

/// `CREATE_NO_WINDOW` — see the same constant in `git.rs`.
#[cfg(windows)]
const CREATE_NO_WINDOW: u32 = 0x0800_0000;

/// One isolated git child: stdin is `/dev/null` (never the host's JSON-RPC pipe) and no console
/// window on Windows. W1: inheriting hostd's stdin made `worktree.list` hang on Win11.
fn git_command(binary: &str, cwd: &Path, args: &[String]) -> tokio::process::Command {
    let mut command = tokio::process::Command::new(binary);
    command
        .arg("-c")
        .arg("core.quotepath=false")
        .arg("-c")
        .arg("core.fsmonitor=")
        .args(args)
        .current_dir(cwd)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .kill_on_drop(true);
    #[cfg(windows)]
    command.creation_flags(CREATE_NO_WINDOW);
    command
}

async fn run_git(cwd: &Path, args: &[String], timeout: Duration) -> Result<GitOutput, String> {
    let mut last_error = None;
    for binary in git_candidates() {
        let mut command = git_command(&binary, cwd, args);
        for name in GIT_LOCAL_ENV {
            command.env_remove(name);
        }
        command
            .env("GIT_TERMINAL_PROMPT", "0")
            .env("GIT_OPTIONAL_LOCKS", "0")
            .env("GIT_PAGER", "cat")
            .env("LC_ALL", "C");
        let child = match command.spawn() {
            Ok(child) => child,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                last_error = Some(error);
                continue;
            }
            Err(error) => return Err(format!("spawn git: {error}")),
        };
        return match tokio::time::timeout(timeout, child.wait_with_output()).await {
            Err(_) => Err(format!(
                "git {} timed out after {}s",
                args.first().cloned().unwrap_or_default(),
                timeout.as_secs()
            )),
            Ok(Err(error)) => Err(format!("git wait: {error}")),
            Ok(Ok(output)) => Ok(GitOutput {
                code: output.status.code().unwrap_or(-1),
                stdout: String::from_utf8_lossy(&output.stdout).into_owned(),
                stderr: String::from_utf8_lossy(&output.stderr).into_owned(),
            }),
        };
    }
    Err(match last_error {
        Some(error) => format!("git unavailable: {error}"),
        None => "git unavailable".to_string(),
    })
}

fn args(values: &[&str]) -> Vec<String> {
    values.iter().map(|value| value.to_string()).collect()
}

fn error(code: &str, detail: Option<String>) -> J {
    match detail.filter(|value| !value.trim().is_empty()) {
        Some(detail) => {
            json!({"code": code, "detail": detail.chars().take(2000).collect::<String>()})
        }
        None => json!({"code": code}),
    }
}

fn failure(code: &str, detail: Option<String>) -> J {
    json!({"ok": false, "error": error(code, detail)})
}

fn detail_of(output: &GitOutput) -> String {
    let text = if output.stderr.trim().is_empty() {
        output.stdout.as_str()
    } else {
        output.stderr.as_str()
    };
    text.trim().chars().take(2000).collect()
}

const WORKTREE_INCLUDE_FILE: &str = ".worktreeinclude";

fn safe_relative_path(value: &str) -> Option<PathBuf> {
    let path = Path::new(value);
    if path.is_absolute() {
        return None;
    }
    let mut output = PathBuf::new();
    for component in path.components() {
        match component {
            std::path::Component::Normal(part) => output.push(part),
            _ => return None,
        }
    }
    (!output.as_os_str().is_empty()).then_some(output)
}

/// Reject a destination whose ancestors contain a symlink, so a copied ignored file
/// cannot escape the worktree through a linked directory.
fn ensure_no_symlink_ancestors(root: &Path, relative: &Path) -> Result<(), String> {
    let Some(parent) = relative.parent() else {
        return Ok(());
    };
    let mut current = root.to_path_buf();
    for component in parent.components() {
        current.push(component);
        match std::fs::symlink_metadata(&current) {
            Ok(metadata) if metadata.file_type().is_symlink() => {
                return Err(format!(
                    "refusing to copy through symlinked directory: {}",
                    current.display()
                ));
            }
            Ok(_) => {}
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(error) => return Err(error.to_string()),
        }
    }
    Ok(())
}

async fn ignored_files(
    source_root: &Path,
    exclude_from: Option<&str>,
) -> Result<Vec<String>, String> {
    let mut arguments = vec!["ls-files", "--others", "--ignored", "-z"];
    match exclude_from {
        Some(file) => {
            arguments.push("--exclude-from");
            arguments.push(file);
        }
        None => arguments.push("--exclude-standard"),
    }
    let output = run_git(source_root, &args(&arguments), GIT_TIMEOUT)
        .await
        .map_err(|error| error.to_string())?;
    if output.code != 0 {
        return Err(detail_of(&output));
    }
    Ok(output
        .stdout
        .split('\0')
        .filter(|entry| !entry.is_empty())
        .map(str::to_string)
        .collect())
}

/// Copy ignored files listed by `.worktreeinclude` from the main checkout into a new
/// worktree. Mirrors the official behavior: only files that are both ignored and matched
/// by the include file, regular files only, no overwrites, no symlinked parents.
async fn copy_worktree_include(source_root: &Path, worktree_root: &Path) -> Result<usize, String> {
    if !source_root.join(WORKTREE_INCLUDE_FILE).is_file() {
        return Ok(0);
    }
    let ignored = ignored_files(source_root, None).await?;
    let included = ignored_files(source_root, Some(WORKTREE_INCLUDE_FILE)).await?;
    let ignored: std::collections::BTreeSet<String> = ignored.into_iter().collect();

    let mut copied = 0usize;
    for relative in included {
        if !ignored.contains(&relative) {
            continue;
        }
        let Some(relative_path) = safe_relative_path(&relative) else {
            return Err(format!("unsafe path in .worktreeinclude: {relative}"));
        };
        let source = source_root.join(&relative_path);
        let metadata = match std::fs::symlink_metadata(&source) {
            Ok(metadata) => metadata,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => continue,
            Err(error) => return Err(format!("{}: {error}", source.display())),
        };
        if metadata.file_type().is_symlink() || !metadata.is_file() {
            continue;
        }
        ensure_no_symlink_ancestors(worktree_root, &relative_path)?;
        let target = worktree_root.join(&relative_path);
        if target.exists() {
            continue;
        }
        if let Some(parent) = target.parent() {
            std::fs::create_dir_all(parent)
                .map_err(|error| format!("{}: {error}", parent.display()))?;
        }
        std::fs::copy(&source, &target)
            .map_err(|error| format!("{} -> {}: {error}", source.display(), target.display()))?;
        copied += 1;
    }
    Ok(copied)
}

pub fn managed_root(data_base: &Path) -> PathBuf {
    data_base.join(".zcode").join("worktrees")
}

fn is_bucket(name: &str) -> bool {
    name.len() == 4
        && name
            .chars()
            .all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase())
}

struct ManagedPath {
    bucket: String,
    worktree_root: PathBuf,
    relative: String,
}

fn parse_managed_path(root: &Path, candidate: &Path) -> Option<ManagedPath> {
    let relative = candidate.strip_prefix(root).ok()?;
    let mut segments = relative
        .components()
        .map(|component| component.as_os_str().to_string_lossy().to_string())
        .filter(|segment| !segment.is_empty())
        .collect::<Vec<_>>();
    if segments.len() < 2 {
        return None;
    }
    let bucket = segments.remove(0);
    let name = segments.remove(0);
    if !is_bucket(&bucket) || name.is_empty() {
        return None;
    }
    Some(ManagedPath {
        bucket: bucket.clone(),
        worktree_root: root.join(&bucket).join(&name),
        relative: segments.join("/"),
    })
}

struct SourceRepository {
    checkout_root: PathBuf,
    source_root: PathBuf,
    relative_cwd: String,
}

async fn resolve_source(source_path: &str) -> Option<SourceRepository> {
    let real_source = real_or(Path::new(source_path));
    let output = run_git(
        &real_source,
        &args(&[
            "rev-parse",
            "--path-format=absolute",
            "--show-toplevel",
            "--git-common-dir",
        ]),
        GIT_TIMEOUT,
    )
    .await
    .ok()?;
    if output.code != 0 {
        return None;
    }
    let mut lines = output.stdout.lines().filter(|line| !line.trim().is_empty());
    let toplevel = lines.next()?.trim().to_string();
    let common = lines.next()?.trim().to_string();
    let checkout_root = real_or(Path::new(&toplevel));
    let real_common = real_or(Path::new(&common));
    // Only ordinary repositories: the common dir must be <toplevel>/.git.
    if real_common.file_name().and_then(|name| name.to_str()) != Some(".git") {
        return None;
    }
    let source_root = real_common.parent()?.to_path_buf();
    let relative_cwd = real_source
        .strip_prefix(&checkout_root)
        .map(normalize)
        .unwrap_or_default();
    Some(SourceRepository {
        checkout_root,
        source_root,
        relative_cwd,
    })
}

struct PorcelainWorktree {
    path: String,
    head: Option<String>,
    branch_name: Option<String>,
    prunable: bool,
    bare: bool,
}

fn parse_porcelain(output: &str) -> Vec<PorcelainWorktree> {
    let mut records: Vec<PorcelainWorktree> = Vec::new();
    let mut current: Option<PorcelainWorktree> = None;
    for field in output.split('\0') {
        if field.is_empty() {
            if let Some(record) = current.take() {
                records.push(record);
            }
            continue;
        }
        let (key, value) = match field.split_once(' ') {
            Some((key, value)) => (key, value),
            None => (field, ""),
        };
        match key {
            "worktree" => {
                if let Some(record) = current.take() {
                    records.push(record);
                }
                current = Some(PorcelainWorktree {
                    path: value.to_string(),
                    head: None,
                    branch_name: None,
                    prunable: false,
                    bare: false,
                });
            }
            "HEAD" => {
                if let Some(record) = current.as_mut() {
                    record.head = (!value.is_empty()).then(|| value.to_string());
                }
            }
            "branch" => {
                if let Some(record) = current.as_mut() {
                    record.branch_name = Some(
                        value
                            .strip_prefix("refs/heads/")
                            .unwrap_or(value)
                            .to_string(),
                    );
                }
            }
            "prunable" => {
                if let Some(record) = current.as_mut() {
                    record.prunable = true;
                }
            }
            "bare" => {
                if let Some(record) = current.as_mut() {
                    record.bare = true;
                }
            }
            _ => {}
        }
    }
    if let Some(record) = current {
        records.push(record);
    }
    records
}

async fn list_porcelain(source_root: &Path) -> Option<Vec<PorcelainWorktree>> {
    let output = run_git(
        source_root,
        &args(&["worktree", "list", "--porcelain", "-z"]),
        GIT_TIMEOUT,
    )
    .await
    .ok()?;
    (output.code == 0).then(|| parse_porcelain(&output.stdout))
}

/// Snapshot of `git status`, shared by the list/create response and the non-forced
/// removal precheck.
///
/// `dirty` deliberately includes ignored paths: `git worktree remove` without
/// `--force` deletes them along with the directory, so a non-forced removal must
/// refuse instead of silently losing `.env`, local databases or build output
/// copied in by `.worktreeinclude`.
///
/// `only_ignored` answers the other question the UI needs: is every reported entry
/// ignored (`!!`), i.e. is there nothing but `.worktreeinclude` copies and build
/// output to lose? A mixed status (one ` M` plus one `!!`) is deliberately false:
/// forcing such a worktree would discard real work. The renderer uses this field to
/// let a task-referenced worktree containing only ignored files reach the force path
/// (after an explicit confirmation), while keeping it disabled for real changes.
#[derive(Clone, Copy, Debug)]
struct DirtyState {
    dirty: bool,
    only_ignored: bool,
}

/// Raw `status --porcelain -z` output. `--untracked-files=normal` is deliberate:
/// it reports a fully ignored directory as one `!! dir/` record, which is all the
/// probe needs. `--untracked-files=all` walks every file inside large ignored
/// trees (`node_modules`, `target`) and can hit `GIT_TIMEOUT`, turning a
/// recoverable `worktree-dirty` into `git-failed`.
async fn dirty_status(worktree_root: &Path) -> Option<String> {
    let output = run_git(
        worktree_root,
        &args(&[
            "status",
            "--porcelain",
            "-z",
            "--ignored",
            "--untracked-files=normal",
        ]),
        GIT_TIMEOUT,
    )
    .await
    .ok()?;
    (output.code == 0).then_some(output.stdout)
}

fn parse_dirty_status(stdout: &str) -> DirtyState {
    let mut entries = 0usize;
    let mut ignored = 0usize;
    for entry in stdout.split('\0').filter(|entry| !entry.is_empty()) {
        entries += 1;
        if entry.starts_with("!!") {
            ignored += 1;
        }
    }
    DirtyState {
        dirty: entries > 0,
        only_ignored: entries > 0 && ignored == entries,
    }
}

async fn probe_status(worktree_root: &Path) -> Option<DirtyState> {
    Some(parse_dirty_status(&dirty_status(worktree_root).await?))
}

async fn probe_dirty(worktree_root: &Path) -> Option<bool> {
    probe_status(worktree_root).await.map(|state| state.dirty)
}

async fn to_managed_info(
    record: &PorcelainWorktree,
    source_root: &Path,
    managed_root: &Path,
) -> Option<J> {
    if record.bare {
        return None;
    }
    let exists = !record.prunable && Path::new(&record.path).exists();
    let candidate = if exists {
        real_or(Path::new(&record.path))
    } else {
        PathBuf::from(&record.path)
    };
    let parts = parse_managed_path(managed_root, &candidate)?;
    // Only the bucket/name root itself counts; user-made worktrees and deeper paths do not.
    if !parts.relative.is_empty() {
        return None;
    }
    if exists {
        let dot_git = candidate.join(".git");
        if !dot_git.is_file() {
            return None;
        }
    }
    let status = if exists {
        probe_status(&candidate).await
    } else {
        None
    };
    Some(json!({
        "path": normalize(&candidate),
        "bucket": parts.bucket,
        "sourceRoot": normalize(source_root),
        "head": if exists { record.head.clone() } else { None },
        "branchName": if exists { record.branch_name.clone() } else { None },
        "state": if exists { "ok" } else { "missing" },
        "dirty": status.map(|state| state.dirty).map(J::Bool).unwrap_or(J::Null),
        "onlyIgnored": status.map(|state| state.only_ignored).map(J::Bool).unwrap_or(J::Null),
    }))
}

pub async fn list(data_base: &Path, source_path: &str) -> Result<J, String> {
    let Some(source) = resolve_source(source_path).await else {
        return Ok(json!({"sourceRoot": null, "worktrees": []}));
    };
    let root = managed_root(data_base);
    if !root.exists() {
        return Ok(json!({"sourceRoot": normalize(&source.source_root), "worktrees": []}));
    }
    let real_root = real_or(&root);
    let records = list_porcelain(&source.source_root)
        .await
        .unwrap_or_default();
    let mut worktrees = Vec::new();
    for record in &records {
        if let Some(info) = to_managed_info(record, &source.source_root, &real_root).await {
            worktrees.push(info);
        }
    }
    Ok(json!({
        "sourceRoot": normalize(&source.source_root),
        "worktrees": worktrees
    }))
}

fn allocate_bucket(root: &Path) -> Option<PathBuf> {
    use sha2::{Digest, Sha256};
    std::fs::create_dir_all(root).ok()?;
    for attempt in 0..MAX_BUCKET_ATTEMPTS {
        let seed = format!(
            "{}-{}-{}",
            std::process::id(),
            chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0),
            attempt
        );
        let digest = Sha256::digest(seed.as_bytes());
        let bucket: String = digest[..2]
            .iter()
            .map(|byte| format!("{byte:02x}"))
            .collect();
        let dir = root.join(bucket);
        match std::fs::create_dir(&dir) {
            Ok(()) => return Some(dir),
            Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => continue,
            Err(_) => return None,
        }
    }
    None
}

async fn run_git_bytes(
    cwd: &Path,
    args: &[String],
    timeout: Duration,
) -> Result<(i32, Vec<u8>), String> {
    let mut last_error = None;
    for binary in git_candidates() {
        let mut command = git_command(&binary, cwd, args);
        for name in GIT_LOCAL_ENV {
            command.env_remove(name);
        }
        command
            .env("GIT_TERMINAL_PROMPT", "0")
            .env("GIT_OPTIONAL_LOCKS", "0")
            .env("GIT_PAGER", "cat")
            .env("LC_ALL", "C");
        let child = match command.spawn() {
            Ok(child) => child,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                last_error = Some(error);
                continue;
            }
            Err(error) => return Err(format!("spawn git: {error}")),
        };
        return match tokio::time::timeout(timeout, child.wait_with_output()).await {
            Err(_) => Err(format!(
                "git {} timed out after {}s",
                args.first().cloned().unwrap_or_default(),
                timeout.as_secs()
            )),
            Ok(Err(error)) => Err(format!("git wait: {error}")),
            Ok(Ok(output)) => Ok((output.status.code().unwrap_or(-1), output.stdout)),
        };
    }
    Err(match last_error {
        Some(error) => format!("git unavailable: {error}"),
        None => "git unavailable".to_string(),
    })
}

#[derive(Default)]
struct CarriedChanges {
    staged: Vec<u8>,
    unstaged: Vec<u8>,
    untracked: Vec<String>,
}

const MAX_CARRY_PATCH_BYTES: usize = 64 * 1024 * 1024;

async fn read_carried_changes(
    checkout_root: &Path,
    commit: &str,
) -> Result<CarriedChanges, String> {
    let read = |args_vec: Vec<String>| {
        let root = checkout_root.to_path_buf();
        async move {
            let (code, bytes) = run_git_bytes(&root, &args_vec, GIT_TIMEOUT).await?;
            if code != 0 {
                return Err(format!(
                    "git {} failed",
                    args_vec.first().cloned().unwrap_or_default()
                ));
            }
            if bytes.len() > MAX_CARRY_PATCH_BYTES {
                return Err("uncommitted changes are too large to carry".to_string());
            }
            Ok(bytes)
        }
    };
    let staged = read(args(&["diff", "--cached", "--binary", commit])).await?;
    let unstaged = read(args(&["diff", "--binary"])).await?;
    let untracked_raw = read(args(&["ls-files", "--others", "--exclude-standard", "-z"])).await?;
    let untracked = String::from_utf8_lossy(&untracked_raw)
        .split('\0')
        .filter(|path| !path.is_empty())
        .map(str::to_string)
        .collect();
    Ok(CarriedChanges {
        staged,
        unstaged,
        untracked,
    })
}

async fn apply_carried_changes(
    source_root: &Path,
    worktree_root: &Path,
    bucket_dir: &Path,
    changes: &CarriedChanges,
) -> Result<usize, String> {
    let apply = |name: &str, patch: &[u8], extra: &[&str]| {
        let worktree_root = worktree_root.to_path_buf();
        let file = bucket_dir.join(name);
        let patch = patch.to_vec();
        let extra: Vec<String> = extra.iter().map(|v| v.to_string()).collect();
        async move {
            if patch.is_empty() {
                return Ok::<(), String>(());
            }
            std::fs::write(&file, &patch)
                .map_err(|error| format!("write {}: {error}", file.display()))?;
            let mut argv = vec!["apply".to_string()];
            argv.extend(extra);
            argv.push("--binary".into());
            argv.push(file.display().to_string());
            let result = run_git(&worktree_root, &argv, GIT_TIMEOUT).await;
            let _ = std::fs::remove_file(&file);
            match result {
                Ok(output) if output.code == 0 => Ok(()),
                Ok(output) => Err(detail_of(&output)),
                Err(message) => Err(message),
            }
        }
    };
    apply("zcode-carry-staged.patch", &changes.staged, &["--index"]).await?;
    apply("zcode-carry-unstaged.patch", &changes.unstaged, &[]).await?;
    let mut copied = 0usize;
    for relative in &changes.untracked {
        let Some(relative_path) = safe_relative_path(relative) else {
            return Err(format!("unsafe untracked path: {relative}"));
        };
        let source = source_root.join(&relative_path);
        let metadata = match std::fs::symlink_metadata(&source) {
            Ok(metadata) => metadata,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => continue,
            Err(error) => return Err(format!("{}: {error}", source.display())),
        };
        if metadata.file_type().is_symlink() || !metadata.is_file() {
            continue;
        }
        ensure_no_symlink_ancestors(worktree_root, &relative_path)?;
        let target = worktree_root.join(&relative_path);
        if target.exists() {
            continue;
        }
        if let Some(parent) = target.parent() {
            std::fs::create_dir_all(parent)
                .map_err(|error| format!("{}: {error}", parent.display()))?;
        }
        std::fs::copy(&source, &target)
            .map_err(|error| format!("{} -> {}: {error}", source.display(), target.display()))?;
        copied += 1;
    }
    Ok(copied)
}

pub async fn create(data_base: &Path, source_path: &str, start_ref: Option<&str>) -> J {
    create_with(data_base, source_path, start_ref, false).await
}

pub async fn create_with(
    data_base: &Path,
    source_path: &str,
    start_ref: Option<&str>,
    carry_changes: bool,
) -> J {
    let Some(source) = resolve_source(source_path).await else {
        return failure("not-repository", None);
    };
    let start_ref = start_ref
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .unwrap_or("HEAD");
    let resolved = match run_git(
        &source.checkout_root,
        &args(&[
            "rev-parse",
            "--verify",
            "--quiet",
            "--end-of-options",
            &format!("{start_ref}^{{commit}}"),
        ]),
        GIT_TIMEOUT,
    )
    .await
    {
        Ok(output) => output,
        Err(message) => return failure("git-failed", Some(message)),
    };
    let commit = resolved.stdout.trim().to_string();
    if resolved.code != 0 || commit.is_empty() {
        return failure("invalid-start-ref", Some(start_ref.to_string()));
    }
    if !source.relative_cwd.is_empty() {
        let tree_path = format!("{commit}:{}", source.relative_cwd);
        let kind = run_git(
            &source.checkout_root,
            &args(&["cat-file", "-t", &tree_path]),
            GIT_TIMEOUT,
        )
        .await;
        match kind {
            Ok(output) if output.code == 0 && output.stdout.trim() == "tree" => {}
            _ => {
                return failure(
                    "start-ref-missing-subdir",
                    Some(source.relative_cwd.clone()),
                )
            }
        }
    }

    // Freeze uncommitted changes before creating the worktree (official §3.6: later edits in the
    // parent checkout must not leak into the copy).
    let carried = if carry_changes {
        match read_carried_changes(&source.checkout_root, &commit).await {
            Ok(changes) => Some(changes),
            Err(message) => return failure("carry-failed", Some(message)),
        }
    } else {
        None
    };

    let root = real_or(&managed_root(data_base));
    let Some(bucket_dir) = allocate_bucket(&root) else {
        return failure("bucket-exhausted", None);
    };
    let name = source
        .source_root
        .file_name()
        .map(|value| value.to_string_lossy().to_string())
        .unwrap_or_else(|| "repo".into());
    let worktree_root = bucket_dir.join(name);
    let added = run_git(
        &source.checkout_root,
        &args(&[
            "worktree",
            "add",
            "--detach",
            &normalize(&worktree_root),
            &commit,
        ]),
        ADD_TIMEOUT,
    )
    .await;
    match added {
        Ok(output) if output.code == 0 => {}
        Ok(output) => {
            let _ = std::fs::remove_dir_all(&bucket_dir);
            let _ = run_git(
                &source.source_root,
                &args(&["worktree", "prune"]),
                GIT_TIMEOUT,
            )
            .await;
            return failure("git-failed", Some(detail_of(&output)));
        }
        Err(message) => {
            let _ = std::fs::remove_dir_all(&bucket_dir);
            let _ = run_git(
                &source.source_root,
                &args(&["worktree", "prune"]),
                GIT_TIMEOUT,
            )
            .await;
            return failure("git-failed", Some(message));
        }
    }
    let real_worktree = real_or(&worktree_root);
    let mut carried_count = 0usize;
    if let Some(changes) = &carried {
        match apply_carried_changes(&source.checkout_root, &real_worktree, &bucket_dir, changes)
            .await
        {
            Ok(count) => carried_count = count,
            Err(detail) => {
                let _ = std::fs::remove_dir_all(&bucket_dir);
                let _ = run_git(
                    &source.source_root,
                    &args(&["worktree", "prune"]),
                    GIT_TIMEOUT,
                )
                .await;
                return failure("carry-failed", Some(detail));
            }
        }
    }
    let included_files = match copy_worktree_include(&source.checkout_root, &real_worktree).await {
        Ok(count) => count,
        Err(detail) => {
            let _ = std::fs::remove_dir_all(&bucket_dir);
            let _ = run_git(
                &source.source_root,
                &args(&["worktree", "prune"]),
                GIT_TIMEOUT,
            )
            .await;
            return failure("copy-failed", Some(detail));
        }
    };
    let cwd = if source.relative_cwd.is_empty() {
        real_worktree.clone()
    } else {
        real_worktree.join(&source.relative_cwd)
    };
    let carried_dirty = carried.as_ref().is_some_and(|changes| {
        !changes.staged.is_empty() || !changes.unstaged.is_empty() || !changes.untracked.is_empty()
    });
    // Report what a later non-forced removal will see. `.worktreeinclude` copies
    // ignored files into the new worktree, so `carried_dirty` alone can say `false`
    // for a worktree the removal precheck refuses; the same probe keeps both sides
    // consistent (probe failure keeps the conservative old value).
    let status = probe_status(&real_worktree).await;
    let dirty = carried_dirty || status.map(|state| state.dirty).unwrap_or(false);
    // Ignored-only is only true when the carried changes are empty too; otherwise
    // the worktree still holds real uncommitted work that a force would discard.
    let only_ignored = !carried_dirty && status.map(|state| state.only_ignored).unwrap_or(false);
    json!({
        "ok": true,
        "worktree": {
            "path": normalize(&real_worktree),
            "bucket": bucket_dir.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default(),
            "sourceRoot": normalize(&source.source_root),
            "head": commit,
            "branchName": null,
            "state": "ok",
            "dirty": dirty,
            "onlyIgnored": only_ignored,
            "includedFiles": included_files,
            "carriedUntracked": carried_count
        },
        "cwd": normalize(&cwd)
    })
}

pub async fn resolve_managed(data_base: &Path, path: &str) -> Option<(PathBuf, PathBuf)> {
    let root = managed_root(data_base);
    if !root.exists() {
        return None;
    }
    let parts = parse_managed_path(&real_or(&root), &real_or(Path::new(path)))?;
    if !parts.worktree_root.exists() {
        return None;
    }
    let source = resolve_source(&normalize(&parts.worktree_root)).await?;
    if !same_path(&source.checkout_root, &parts.worktree_root) {
        return None;
    }
    let records = list_porcelain(&source.source_root).await?;
    let registered = records
        .iter()
        .any(|record| same_path(&real_or(Path::new(&record.path)), &parts.worktree_root));
    registered.then_some((parts.worktree_root, source.source_root))
}

/// Live users of a worktree that the host must not delete out from under. The RPC layer fills
/// this from the live session projection / local terminal table; `remove_with_use` intersects the
/// sessions with the task rows that actually belong to this worktree.
#[derive(Default)]
pub struct WorktreeRemovalUse {
    /// Task/session ids currently running anywhere in the project.
    pub running_sessions: Vec<String>,
    /// Terminal ids whose cwd is inside the worktree root.
    pub terminals: Vec<String>,
}

/// Remove a managed worktree. Safe-delete policy:
/// - never delete real uncommitted work: a forced removal re-probes the checkout and requires the
///   differences to be ignored-only (`.worktreeinclude` copies, dependencies, build output);
/// - never delete a directory that still has a running task session or a terminal in it.
///
/// The boolean is only a hint from the dialog; the host decides again from the current checkout.
pub async fn remove_with_use(
    data_base: &Path,
    path: &str,
    force: bool,
    in_use: &WorktreeRemovalUse,
) -> J {
    let Some((worktree_root, source_root)) = resolve_managed(data_base, path).await else {
        return failure("not-managed", None);
    };
    if !same_path(&worktree_root, &real_or(Path::new(path))) {
        return failure("not-managed", None);
    }
    if !in_use.terminals.is_empty() {
        return failure("worktree-in-use", Some("terminal".into()));
    }
    if !in_use.running_sessions.is_empty() {
        // Only sessions whose task row points at this worktree count; a running task in another
        // worktree (or the project root) must not block this deletion.
        let refs = match crate::hostdb::worktree_task_refs(data_base, &normalize(&worktree_root)) {
            Ok(refs) => refs,
            Err(error) => {
                return failure("git-failed", Some(format!("tasks-index: {error}")));
            }
        };
        let used = refs.iter().any(|task| {
            task.get("taskId")
                .and_then(|value| value.as_str())
                .is_some_and(|id| in_use.running_sessions.iter().any(|running| running == id))
        });
        if used {
            return failure("worktree-in-use", Some("running".into()));
        }
    }
    if force {
        match probe_status(&worktree_root).await {
            // A clean checkout has nothing to lose; ignored-only content is what the dialog's
            // explicit confirmation covers. Anything else is real work and is refused even
            // though the caller asked for force.
            Some(state) if !state.dirty || state.only_ignored => {}
            Some(_) => return failure("worktree-dirty", None),
            None => return failure("git-failed", None),
        }
    } else {
        match probe_dirty(&worktree_root).await {
            Some(true) => return failure("worktree-dirty", None),
            Some(false) => {}
            None => return failure("git-failed", None),
        }
    }
    let mut command = args(&["worktree", "remove"]);
    if force {
        command.push("--force".into());
    }
    command.push(normalize(&worktree_root));
    match run_git(&source_root, &command, REMOVE_TIMEOUT).await {
        Ok(output) if output.code == 0 => {
            if let Some(parent) = worktree_root.parent() {
                let _ = std::fs::remove_dir(parent);
            }
            json!({"ok": true})
        }
        Ok(output) => failure("git-failed", Some(detail_of(&output))),
        Err(message) => failure("git-failed", Some(message)),
    }
}

pub async fn prune(source_path: &str) -> Result<(), String> {
    let Some(source) = resolve_source(source_path).await else {
        return Ok(());
    };
    run_git(
        &source.source_root,
        &args(&["worktree", "prune"]),
        GIT_TIMEOUT,
    )
    .await
    .map(|_| ())
}

pub async fn start_refs(source_path: &str) -> Result<J, String> {
    let Some(source) = resolve_source(source_path).await else {
        return Ok(J::Null);
    };
    let checkout = source.checkout_root.clone();
    let head_args = args(&["rev-parse", "--verify", "--quiet", "HEAD"]);
    let branch_args = args(&["symbolic-ref", "--quiet", "--short", "HEAD"]);
    let refs_args = args(&[
        "for-each-ref",
        "--format=%(refname)",
        "refs/heads",
        "refs/remotes",
    ]);
    let (head, branch, refs) = tokio::join!(
        run_git(&checkout, &head_args, GIT_TIMEOUT),
        run_git(&checkout, &branch_args, GIT_TIMEOUT),
        run_git(&checkout, &refs_args, GIT_TIMEOUT),
    );
    let sha = head
        .ok()
        .filter(|output| output.code == 0)
        .map(|output| output.stdout.trim().to_string())
        .filter(|value| !value.is_empty());
    let branch_name = branch
        .ok()
        .filter(|output| output.code == 0)
        .map(|output| output.stdout.trim().to_string())
        .filter(|value| !value.is_empty());
    let mut local = Vec::new();
    let mut remote = Vec::new();
    if let Ok(output) = refs {
        for reference in output.stdout.lines().filter(|line| !line.trim().is_empty()) {
            if let Some(name) = reference.strip_prefix("refs/heads/") {
                local.push(name.to_string());
            } else if let Some(name) = reference.strip_prefix("refs/remotes/") {
                if !name.ends_with("/HEAD") {
                    remote.push(name.to_string());
                }
            }
        }
    }
    Ok(json!({
        "head": sha.map(|sha| json!({"sha": sha, "branchName": branch_name})),
        "localBranches": local,
        "remoteBranches": remote
    }))
}

pub async fn is_available(data_base: &Path, worktree_root: &str) -> bool {
    resolve_managed(data_base, worktree_root).await.is_some()
}

fn random_hex(len: usize) -> String {
    use sha2::{Digest, Sha256};
    let seed = format!(
        "{}-{}-{}",
        std::process::id(),
        chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0),
        rand_counter()
    );
    let digest = Sha256::digest(seed.as_bytes());
    let mut hex = String::with_capacity(len);
    for byte in digest.iter() {
        if hex.len() >= len {
            break;
        }
        hex.push_str(&format!("{byte:02x}"));
    }
    hex.truncate(len);
    hex
}

fn rand_counter() -> u64 {
    use std::sync::atomic::{AtomicU64, Ordering};
    static COUNTER: AtomicU64 = AtomicU64::new(0);
    COUNTER.fetch_add(1, Ordering::Relaxed)
}

fn truncate_output(current: &str, append: &str) -> String {
    let mut combined = format!("{current}{append}");
    if combined.len() > OUTPUT_LIMIT {
        let mut start = combined.len() - OUTPUT_LIMIT;
        while !combined.is_char_boundary(start) {
            start += 1;
        }
        combined = combined[start..].to_string();
    }
    combined
}

/// Runs one managed-worktree creation to completion: allocate the checkout, then ask the
/// agent to create the session with `cwd`/`worktreeCreation`. Returns the creation record
/// plus the agent's command result so the renderer can settle immediately.
pub async fn start_new_task(
    data_base: &Path,
    agent: &crate::agent::AgentHandle,
    params: &J,
) -> Result<J, String> {
    let created_at = chrono::Utc::now().timestamp_millis();
    let project_id = params
        .get("projectId")
        .and_then(|value| value.as_str())
        .unwrap_or("")
        .to_string();
    let workspace_path = params
        .get("workspacePath")
        .and_then(|value| value.as_str())
        .ok_or_else(|| "workspacePath is required".to_string())?
        .to_string();
    let envelope = params
        .get("envelope")
        .cloned()
        .ok_or_else(|| "envelope is required".to_string())?;
    if envelope.get("type").and_then(|value| value.as_str()) != Some("createSession")
        || envelope
            .get("payload")
            .and_then(|payload| payload.get("firstInput"))
            .is_none()
    {
        return Err("worktree.invalid-command".into());
    }
    if params
        .get("workspaceIdentity")
        .and_then(|value| value.as_str())
        .map(|value| !value.trim().is_empty())
        .unwrap_or(false)
    {
        return Ok(json!({
            "ok": false,
            "error": {"code": "local-only"}
        }));
    }
    let creation_id = params
        .get("creationId")
        .and_then(|value| value.as_str())
        .map(str::to_string)
        .unwrap_or_else(|| format!("wcout_{}", random_hex(16)));
    let prompt_text = envelope
        .get("payload")
        .and_then(|payload| payload.get("firstInput"))
        .and_then(|first| first.get("text"))
        .and_then(|text| text.as_str())
        .unwrap_or("")
        .to_string();
    let ref_name = params
        .get("ref")
        .and_then(|value| value.as_str())
        .filter(|value| !value.trim().is_empty())
        .map(str::to_string);

    let mut output = "[info] Starting worktree creation\n".to_string();
    let created = create(data_base, &workspace_path, ref_name.as_deref()).await;
    if created.get("ok").and_then(|value| value.as_bool()) != Some(true) {
        let record = json!({
            "id": creation_id,
            "kind": "new-task",
            "projectId": project_id,
            "workspacePath": workspace_path,
            "phase": "failed",
            "ref": ref_name,
            "worktreePath": J::Null,
            "output": truncate_output(&output, ""),
            "error": created.get("error").cloned().unwrap_or(J::Null),
            "promptText": prompt_text,
            "parentSessionId": J::Null,
            "createdAt": created_at
        });
        return Ok(json!({"ok": true, "creation": record}));
    }
    let worktree = created.get("worktree").cloned().unwrap_or(J::Null);
    let worktree_path = worktree
        .get("path")
        .and_then(|value| value.as_str())
        .unwrap_or("")
        .to_string();
    let cwd = created
        .get("cwd")
        .and_then(|value| value.as_str())
        .unwrap_or("")
        .to_string();
    output = truncate_output(&output, &format!("Worktree created at {worktree_path}\n"));
    let included_files = worktree
        .get("includedFiles")
        .and_then(|value| value.as_u64())
        .unwrap_or(0);
    if included_files > 0 {
        output = truncate_output(
            &output,
            &format!("Copied {included_files} file(s) from .worktreeinclude\n"),
        );
    }

    let session_id = format!("sess_{}", random_hex(16));
    let mut payload = envelope
        .get("payload")
        .and_then(|value| value.as_object())
        .cloned()
        .unwrap_or_default();
    payload.insert("sessionId".into(), json!(session_id));
    payload.insert("cwd".into(), json!(cwd));
    payload.insert(
        "worktreeCreation".into(),
        json!({
            "path": worktree_path,
            "sha": worktree.get("head").cloned().unwrap_or(json!("")),
            "ref": ref_name,
            "output": output.chars().take(64 * 1024).collect::<String>()
        }),
    );
    let command = json!({
        "commandId": format!("wc-{}", random_hex(12)),
        "sessionId": J::Null,
        "type": "createSession",
        "payload": J::Object(payload),
        "issuedAt": chrono::Utc::now().timestamp_millis(),
        // The conversation must be scoped to the project workspace, not the worktree cwd.
        "workspace": {
            "workspacePath": workspace_path,
            "workspaceKey": workspace_path,
        },
        // Marks the command as host-originated so the agent accepts the cwd override.
        "hostWorktreeCommand": true,
    });
    let ack = agent
        .command(&command)
        .await
        .map_err(|error| format!("worktree.session-failed: {error}"))?;
    let accepted = ack
        .get("status")
        .and_then(|value| value.as_str())
        .map(|value| value.eq_ignore_ascii_case("accepted"))
        .unwrap_or(false);
    if !accepted {
        let record = json!({
            "id": creation_id,
            "kind": "new-task",
            "projectId": project_id,
            "workspacePath": workspace_path,
            "phase": "failed",
            "ref": ref_name,
            "worktreePath": worktree_path,
            "output": output,
            "error": {"code": "session-failed", "detail": ack.to_string()},
            "promptText": prompt_text,
            "parentSessionId": J::Null,
            "createdAt": created_at
        });
        return Ok(json!({"ok": true, "creation": record}));
    }
    let accepted_session = ack
        .get("result")
        .and_then(|result| result.get("sessionId"))
        .and_then(|value| value.as_str())
        .unwrap_or(&session_id)
        .to_string();
    // Official `reserveCreatedTask`: persist the task placement before the session is exposed.
    // `root_path` must be the task cwd (which may be `<worktree>/<relative cwd>`), not the project
    // workspace carried by later rename/pin/archive requests.
    if let Err(error) = crate::hostdb::reserve_worktree_task(
        data_base,
        &json!({
            "taskId": accepted_session.clone(),
            "workspacePath": workspace_path.clone(),
        }),
        Some(project_id.as_str()).filter(|value| !value.is_empty()),
        &cwd,
        &worktree_path,
    ) {
        eprintln!(
            "[worktree] reserve task {} failed: {error}",
            accepted_session
        );
    }
    let record = json!({
        "id": creation_id,
        "kind": "new-task",
        "projectId": project_id,
        "workspacePath": workspace_path,
        "phase": "starting-session",
        "ref": ref_name,
        "worktreePath": worktree_path,
        "output": output,
        "error": J::Null,
        "promptText": prompt_text,
        "parentSessionId": J::Null,
        "createdAt": created_at
    });
    Ok(json!({
        "ok": true,
        "creation": record,
        "settlement": {
            "creationId": creation_id,
            "outcome": "session-started",
            "workspacePath": workspace_path,
            "sessionId": accepted_session
        }
    }))
}

/// `forkToWorktree`: copy the parent task's checkout (including uncommitted changes) into a new
/// worktree and send a `forkAssistant` command scoped to it.
pub async fn start_fork(
    data_base: &Path,
    agent: &crate::agent::AgentHandle,
    params: &J,
) -> Result<J, String> {
    let created_at = chrono::Utc::now().timestamp_millis();
    let project_id = params
        .get("projectId")
        .and_then(|value| value.as_str())
        .unwrap_or("")
        .to_string();
    let workspace_path = params
        .get("workspacePath")
        .and_then(|value| value.as_str())
        .ok_or_else(|| "workspacePath is required".to_string())?
        .to_string();
    let envelope = params
        .get("envelope")
        .cloned()
        .ok_or_else(|| "envelope is required".to_string())?;
    let parent_session = envelope
        .get("sessionId")
        .and_then(|value| value.as_str())
        .filter(|value| !value.trim().is_empty())
        .ok_or_else(|| "worktree.invalid-command".to_string())?
        .to_string();
    if envelope.get("type").and_then(|value| value.as_str()) != Some("forkAssistant") {
        return Err("worktree.invalid-command".into());
    }
    if params
        .get("workspaceIdentity")
        .and_then(|value| value.as_str())
        .map(|value| !value.trim().is_empty())
        .unwrap_or(false)
    {
        return Ok(json!({"ok": false, "error": {"code": "local-only"}}));
    }
    let creation_id = params
        .get("creationId")
        .and_then(|value| value.as_str())
        .map(str::to_string)
        .unwrap_or_else(|| format!("wcout_{}", random_hex(16)));
    let parent_cwd = crate::hostdb::session_root(data_base, &parent_session)
        .unwrap_or_else(|| workspace_path.clone());
    let ref_name = params
        .get("ref")
        .and_then(|value| value.as_str())
        .filter(|value| !value.trim().is_empty())
        .map(str::to_string);

    let mut output = "[info] Starting worktree creation\n".to_string();
    let created = create_with(data_base, &parent_cwd, ref_name.as_deref(), true).await;
    if created.get("ok").and_then(|value| value.as_bool()) != Some(true) {
        return Ok(json!({
            "ok": true,
            "creation": {
                "id": creation_id,
                "kind": "fork",
                "projectId": project_id,
                "workspacePath": workspace_path,
                "phase": "failed",
                "ref": ref_name,
                "worktreePath": J::Null,
                "output": truncate_output(&output, ""),
                "error": created.get("error").cloned().unwrap_or(J::Null),
                "promptText": "",
                "parentSessionId": parent_session,
                "createdAt": created_at,
            }
        }));
    }
    let worktree = created.get("worktree").cloned().unwrap_or(J::Null);
    let worktree_path = worktree
        .get("path")
        .and_then(|value| value.as_str())
        .unwrap_or("")
        .to_string();
    let cwd = created
        .get("cwd")
        .and_then(|value| value.as_str())
        .unwrap_or("")
        .to_string();
    output = truncate_output(
        &output,
        &format!(
            "Worktree created at {worktree_path} (carried {} untracked file(s))\n",
            worktree
                .get("carriedUntracked")
                .and_then(|value| value.as_u64())
                .unwrap_or(0)
        ),
    );
    let session_id = format!("sess_{}", random_hex(16));
    let mut payload = envelope
        .get("payload")
        .and_then(|value| value.as_object())
        .cloned()
        .unwrap_or_default();
    payload.insert(
        "targetCwd".into(),
        json!({
            "cwd": cwd,
            "childSessionId": session_id,
            "worktreeCreation": {
                "path": worktree_path,
                "sha": worktree.get("head").cloned().unwrap_or(json!("")),
                "ref": ref_name,
                "output": output.chars().take(64 * 1024).collect::<String>(),
            }
        }),
    );
    let command = json!({
        "commandId": envelope
            .get("commandId")
            .cloned()
            .unwrap_or_else(|| json!(format!("wc-{}", random_hex(12)))),
        "sessionId": parent_session,
        "type": "forkAssistant",
        "payload": J::Object(payload),
        "issuedAt": chrono::Utc::now().timestamp_millis(),
        "workspace": {
            "workspacePath": workspace_path,
            "workspaceKey": workspace_path,
        },
        "hostWorktreeCommand": true,
    });
    let ack = agent
        .command(&command)
        .await
        .map_err(|error| format!("worktree.session-failed: {error}"))?;
    let accepted = ack
        .get("status")
        .and_then(|value| value.as_str())
        .map(|value| value.eq_ignore_ascii_case("accepted"))
        .unwrap_or(false);
    if !accepted {
        return Ok(json!({
            "ok": true,
            "creation": {
                "id": creation_id,
                "kind": "fork",
                "projectId": project_id,
                "workspacePath": workspace_path,
                "phase": "failed",
                "ref": ref_name,
                "worktreePath": worktree_path,
                "output": output,
                "error": {"code": "session-failed", "detail": ack.to_string()},
                "promptText": "",
                "parentSessionId": parent_session,
                "createdAt": created_at,
            }
        }));
    }
    let accepted_session = ack
        .get("result")
        .and_then(|result| result.get("sessionId"))
        .and_then(|value| value.as_str())
        .unwrap_or(&session_id)
        .to_string();
    if let Err(error) = crate::hostdb::reserve_worktree_task(
        data_base,
        &json!({
            "taskId": accepted_session.clone(),
            "workspacePath": workspace_path.clone(),
        }),
        Some(project_id.as_str()).filter(|value| !value.is_empty()),
        &cwd,
        &worktree_path,
    ) {
        eprintln!(
            "[worktree] reserve fork {} failed: {error}",
            accepted_session
        );
    }
    Ok(json!({
        "ok": true,
        "creation": {
            "id": creation_id,
            "kind": "fork",
            "projectId": project_id,
            "workspacePath": workspace_path,
            "phase": "starting-session",
            "ref": ref_name,
            "worktreePath": worktree_path,
            "output": output,
            "error": J::Null,
            "promptText": "",
            "parentSessionId": parent_session,
            "createdAt": created_at,
        },
        "settlement": {
            "creationId": creation_id,
            "outcome": "session-started",
            "workspacePath": workspace_path,
            "sessionId": accepted_session,
        }
    }))
}

/// `continueWithoutWorktree`: start the same first message in the project directory after a
/// failed worktree creation. No `worktreeCreation` is sent, and the session cwd is the
/// workspace root (the renderer switches the creation view to local mode).
pub async fn start_without_worktree(
    agent: &crate::agent::AgentHandle,
    params: &J,
) -> Result<J, String> {
    let workspace_path = params
        .get("workspacePath")
        .and_then(|value| value.as_str())
        .ok_or_else(|| "workspacePath is required".to_string())?
        .to_string();
    let envelope = params
        .get("envelope")
        .cloned()
        .ok_or_else(|| "envelope is required".to_string())?;
    if envelope.get("type").and_then(|value| value.as_str()) != Some("createSession")
        || envelope
            .get("payload")
            .and_then(|payload| payload.get("firstInput"))
            .is_none()
    {
        return Err("worktree.invalid-command".into());
    }
    let session_id = format!("sess_{}", random_hex(16));
    let mut payload = envelope
        .get("payload")
        .and_then(|value| value.as_object())
        .cloned()
        .unwrap_or_default();
    payload.insert("sessionId".into(), json!(session_id));
    payload.insert("cwd".into(), json!(workspace_path));
    let command = json!({
        "commandId": format!("wc-{}", random_hex(12)),
        "sessionId": J::Null,
        "type": "createSession",
        "payload": J::Object(payload),
        "issuedAt": chrono::Utc::now().timestamp_millis(),
        "workspace": {
            "workspacePath": workspace_path,
            "workspaceKey": workspace_path,
        },
        "hostWorktreeCommand": true,
    });
    let ack = agent
        .command(&command)
        .await
        .map_err(|error| format!("worktree.session-failed: {error}"))?;
    let accepted = ack
        .get("status")
        .and_then(|value| value.as_str())
        .map(|value| value.eq_ignore_ascii_case("accepted"))
        .unwrap_or(false);
    if !accepted {
        return Err(format!("worktree.session-failed: {ack}"));
    }
    let accepted_session = ack
        .get("result")
        .and_then(|result| result.get("sessionId"))
        .and_then(|value| value.as_str())
        .unwrap_or(&session_id)
        .to_string();
    Ok(json!({
        "ok": true,
        "settlement": {
            "creationId": params.get("creationId").cloned().unwrap_or(J::Null),
            "outcome": "session-started",
            "workspacePath": workspace_path,
            "sessionId": accepted_session
        }
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    /// W1 probe: the parent keeps this child's stdin pipe open; a git child that inherits it
    /// blocks reading the pipe instead of seeing EOF.
    const STDIN_PROBE_ENV: &str = "ZCODE_TEST_WORKTREE_STDIN_PROBE";

    #[cfg(unix)]
    fn fake_git_reading_stdin(dir: &Path) -> PathBuf {
        use std::os::unix::fs::PermissionsExt;
        let path = dir.join("fake-git.sh");
        std::fs::write(
            &path,
            "#!/bin/sh\ncat >/dev/null\nprintf 'git version 2.99.0\\n'\n",
        )
        .unwrap();
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o755)).unwrap();
        path
    }

    #[cfg(unix)]
    fn run_child_probe(exe_filter: &str, fake_git: &Path) -> bool {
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
        // Deliberately keep the write end open for the whole probe.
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

    #[cfg(unix)]
    #[tokio::test]
    async fn worktree_stdin_child_probe() {
        if std::env::var(STDIN_PROBE_ENV).is_err() {
            return;
        }
        let data = temp_dir("stdin-probe-data");
        let workspace = temp_dir("stdin-probe-workspace");
        let result = tokio::time::timeout(
            Duration::from_secs(10),
            list(&data, workspace.to_str().unwrap()),
        )
        .await;
        assert!(
            result.is_ok(),
            "worktree list blocked on the inherited stdin pipe (W1 regression)"
        );
        std::fs::remove_dir_all(data).ok();
        std::fs::remove_dir_all(workspace).ok();
    }

    #[cfg(unix)]
    #[test]
    fn worktree_list_ignores_an_open_stdin_pipe() {
        let scripts = temp_dir("stdin-probe-scripts");
        let fake_git = fake_git_reading_stdin(&scripts);
        assert!(
            run_child_probe("worktree::tests::worktree_stdin_child_probe", &fake_git),
            "worktree git child inherited the host's open stdin pipe"
        );
        std::fs::remove_dir_all(scripts).ok();
    }

    /// Most tests do not model live sessions/terminals; removal still re-probes the checkout.
    async fn remove(data_base: &Path, path: &str, force: bool) -> J {
        remove_with_use(data_base, path, force, &WorktreeRemovalUse::default()).await
    }

    fn temp_dir(tag: &str) -> PathBuf {
        let path = std::env::temp_dir().join(format!(
            "zcode-wt-{tag}-{}-{}",
            std::process::id(),
            chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0)
        ));
        std::fs::create_dir_all(&path).unwrap();
        path
    }

    async fn init_repo(tag: &str) -> PathBuf {
        let root = temp_dir(tag).join("demo-repo");
        std::fs::create_dir_all(&root).unwrap();
        for (key, value) in [
            ("user.name", "Worktree Test"),
            ("user.email", "wt@example.com"),
            ("commit.gpgsign", "false"),
            // Windows runners default to CRLF checkout; these tests compare byte-for-byte.
            ("core.autocrlf", "false"),
            ("core.eol", "lf"),
        ] {
            let _ = run_git(&root, &args(&["init", "-q"]), GIT_TIMEOUT).await;
            let _ = run_git(&root, &args(&["config", key, value]), GIT_TIMEOUT).await;
        }
        std::fs::write(root.join("a.txt"), "one\n").unwrap();
        let _ = run_git(&root, &args(&["add", "a.txt"]), GIT_TIMEOUT).await;
        let commit = run_git(&root, &args(&["commit", "-m", "init"]), GIT_TIMEOUT).await;
        assert_eq!(commit.unwrap().code, 0);
        root
    }

    #[test]
    fn parses_managed_layout() {
        let root = PathBuf::from("/data/.zcode/worktrees");
        let parts =
            parse_managed_path(&root, Path::new("/data/.zcode/worktrees/ab12/demo")).unwrap();
        assert_eq!(parts.bucket, "ab12");
        assert_eq!(parts.relative, "");
        assert_eq!(parts.worktree_root, root.join("ab12/demo"));
        assert!(parse_managed_path(&root, Path::new("/data/.zcode/worktrees/zzzz/demo")).is_none());
        assert!(parse_managed_path(&root, Path::new("/data/.zcode/worktrees/ab12")).is_none());
    }

    #[test]
    fn strips_windows_verbatim_path_prefix() {
        assert_eq!(
            normalize(Path::new(
                r"\\?\C:\Users\example\AppData\Local\Temp\demo-repo"
            )),
            "C:/Users/example/AppData/Local/Temp/demo-repo"
        );
        assert_eq!(
            normalize(Path::new(r"\\?\UNC\server\share\demo-repo")),
            "//server/share/demo-repo"
        );
        assert_eq!(normalize(Path::new("/data/repo")), "/data/repo");
    }

    #[test]
    fn canonical_paths_have_no_verbatim_prefix() {
        let dir = temp_dir("realpath");
        let text = normalize(&real_or(&dir));
        assert!(!text.contains("//?/"), "{text}");
        assert!(!text.contains(r"\\?\"), "{text}");
        std::fs::remove_dir_all(&dir).ok();
    }

    #[test]
    fn parses_worktree_list_porcelain() {
        let output = "worktree /repo\0HEAD abc\0branch refs/heads/main\0\0worktree /data/.zcode/worktrees/ab12/repo\0HEAD def\0detached\0prunable gitdir file points to non-existent location\0\0";
        let records = parse_porcelain(output);
        assert_eq!(records.len(), 2);
        assert_eq!(records[0].branch_name.as_deref(), Some("main"));
        assert_eq!(records[1].path, "/data/.zcode/worktrees/ab12/repo");
        assert!(records[1].prunable);
    }

    #[tokio::test]
    async fn create_list_dirty_and_remove() {
        let repo = init_repo("flow").await;
        let data = temp_dir("flow-data");
        // `list` canonicalizes the source root; compare against the same form so 8.3 aliases
        // and verbatim prefixes on Windows do not make the assertion flaky.
        let source = normalize(&real_or(&repo));

        let created = create(&data, &source, None).await;
        assert_eq!(created["ok"], true, "create: {created}");
        let path = created["worktree"]["path"].as_str().unwrap().to_string();
        assert!(Path::new(&path).join(".git").is_file());
        assert_eq!(created["worktree"]["branchName"], J::Null);
        assert!(normalize(Path::new(&created["cwd"].as_str().unwrap())).starts_with(&path));

        let listed = list(&data, &source).await.unwrap();
        assert_eq!(listed["sourceRoot"], source.as_str());
        let worktrees = listed["worktrees"].as_array().unwrap();
        assert_eq!(worktrees.len(), 1);
        assert_eq!(worktrees[0]["path"], path.as_str());
        assert_eq!(worktrees[0]["state"], "ok");
        assert_eq!(worktrees[0]["dirty"], false);
        assert_eq!(
            worktrees[0]["onlyIgnored"], false,
            "a clean checkout has no ignored files either"
        );
        assert_eq!(created["worktree"]["onlyIgnored"], false);
        assert!(is_available(&data, &path).await);

        std::fs::write(Path::new(&path).join("dirty.txt"), "x\n").unwrap();
        let listed = list(&data, &source).await.unwrap();
        assert_eq!(listed["worktrees"][0]["dirty"], true);
        assert_eq!(
            listed["worktrees"][0]["onlyIgnored"], false,
            "an ordinary untracked file is not an ignored file"
        );

        let refused = remove(&data, &path, false).await;
        assert_eq!(refused["ok"], false);
        assert_eq!(refused["error"]["code"], "worktree-dirty");

        // A forced removal must not discard real uncommitted work even when the caller asks.
        let refused_force = remove(&data, &path, true).await;
        assert_eq!(refused_force["ok"], false, "force: {refused_force}");
        assert_eq!(refused_force["error"]["code"], "worktree-dirty");
        assert!(Path::new(&path).join("dirty.txt").is_file());

        std::fs::remove_file(Path::new(&path).join("dirty.txt")).unwrap();
        let removed = remove(&data, &path, false).await;
        assert_eq!(removed["ok"], true, "remove: {removed}");
        assert!(!Path::new(&path).exists());
        assert!(!is_available(&data, &path).await);

        std::fs::remove_dir_all(repo.parent().unwrap()).ok();
        std::fs::remove_dir_all(data).ok();
    }

    #[test]
    fn distinguishes_ignored_from_uncommitted_status() {
        let clean = parse_dirty_status("");
        assert!(!clean.dirty && !clean.only_ignored);

        let uncommitted = parse_dirty_status(" M a.txt\0?? new.txt\0");
        assert!(uncommitted.dirty, "tracked/untracked changes are dirty");
        assert!(
            !uncommitted.only_ignored,
            "ordinary untracked files are not ignored"
        );

        let ignored = parse_dirty_status("!! node_modules/\0!! .env\0");
        assert!(ignored.dirty, "ignored files block a non-forced removal");
        assert!(ignored.only_ignored);

        // One ignored entry is not enough: a force here would also discard `a.txt`.
        let mixed = parse_dirty_status("!! .env\0 M a.txt\0");
        assert!(mixed.dirty);
        assert!(
            !mixed.only_ignored,
            "mixed status must never authorize a forced discard"
        );

        // `-z` appends the original name as a separate record for renames; it is
        // not `!!`, so any rename keeps `only_ignored` false as well.
        let renamed = parse_dirty_status("R  new.txt\0old.txt\0!! .env\0");
        assert!(renamed.dirty && !renamed.only_ignored);
    }

    #[tokio::test]
    async fn dirty_probe_sees_ignored_directory_contents() {
        // Regression guard for `--untracked-files=all`: it expands every file below
        // an ignored directory, so the probe scales with `node_modules`/`target`
        // size and can hit `GIT_TIMEOUT`. `normal` must collapse each fully ignored
        // directory to exactly one `!! dir/` record while still flagging the tree.
        let repo = init_repo("probe-ignored").await;
        std::fs::write(repo.join(".gitignore"), "node_modules/\nlogs/\n").unwrap();
        let added = run_git(&repo, &args(&["add", ".gitignore"]), GIT_TIMEOUT).await;
        assert_eq!(added.unwrap().code, 0);
        let commit = run_git(&repo, &args(&["commit", "-m", "ignore"]), GIT_TIMEOUT).await;
        assert_eq!(commit.unwrap().code, 0);
        assert_eq!(dirty_status(&repo).await.as_deref(), Some(""), "clean tree");

        for path in [
            "node_modules/pkg1/lib/i.js",
            "node_modules/pkg1/j.js",
            "node_modules/pkg2/k.js",
            "logs/a.log",
        ] {
            let file = repo.join(path);
            std::fs::create_dir_all(file.parent().unwrap()).unwrap();
            std::fs::write(file, "x\n").unwrap();
        }

        // Five files across two ignored directories, but `normal` reports them as
        // two directory records. `--untracked-files=all` would report five records
        // and fail this assertion, which is exactly the regression to lock down.
        let raw = dirty_status(&repo).await.unwrap();
        let records: Vec<&str> = raw.split('\0').filter(|entry| !entry.is_empty()).collect();
        assert_eq!(
            records.len(),
            2,
            "ignored directories must not be expanded: {records:?}"
        );
        assert!(
            records.contains(&"!! node_modules/"),
            "expected collapsed node_modules record: {records:?}"
        );
        assert!(
            records.contains(&"!! logs/"),
            "expected collapsed logs record: {records:?}"
        );

        let state = probe_status(&repo).await.unwrap();
        assert!(state.dirty, "ignored directory contents must still count");
        assert!(state.only_ignored);

        std::fs::remove_dir_all(repo.parent().unwrap()).ok();
    }

    #[tokio::test]
    async fn copies_worktree_include_files() {
        let repo = init_repo("include").await;
        let data = temp_dir("include-data");
        std::fs::write(repo.join(".gitignore"), ".env\nsecret/\n*.log\n").unwrap();
        std::fs::write(repo.join(".worktreeinclude"), ".env\nsecret/*\n").unwrap();
        std::fs::write(repo.join(".env"), "TOKEN=1\n").unwrap();
        std::fs::create_dir_all(repo.join("secret")).unwrap();
        std::fs::write(repo.join("secret/key.txt"), "key\n").unwrap();
        std::fs::write(repo.join("other.log"), "ignored but not included\n").unwrap();

        let created = create(&data, &normalize(&repo), None).await;
        assert_eq!(created["ok"], true, "create: {created}");
        assert_eq!(created["worktree"]["includedFiles"], 2, "{created}");
        let path = Path::new(created["worktree"]["path"].as_str().unwrap());
        assert!(
            path.join("a.txt").is_file(),
            "tracked files come from checkout"
        );
        assert_eq!(
            std::fs::read_to_string(path.join(".env")).unwrap(),
            "TOKEN=1\n"
        );
        assert_eq!(
            std::fs::read_to_string(path.join("secret/key.txt")).unwrap(),
            "key\n"
        );
        assert!(
            !path.join("other.log").exists(),
            "ignored but not included files must not be copied"
        );

        let _ = remove(&data, path.to_str().unwrap(), true).await;
        std::fs::remove_dir_all(repo.parent().unwrap()).ok();
        std::fs::remove_dir_all(data).ok();
    }

    #[tokio::test]
    async fn non_forced_remove_refuses_ignored_included_files() {
        let repo = init_repo("include-dirty").await;
        let data = temp_dir("include-dirty-data");
        // Commit the ignore/include rules so the worktree checkout has them; the copied
        // payload itself stays ignored so only `status --ignored` can see it.
        std::fs::write(repo.join(".gitignore"), ".env\nsecret/\n").unwrap();
        std::fs::write(repo.join(".worktreeinclude"), ".env\nsecret/*\n").unwrap();
        let added = run_git(
            &repo,
            &args(&["add", ".gitignore", ".worktreeinclude"]),
            GIT_TIMEOUT,
        )
        .await;
        assert_eq!(added.unwrap().code, 0);
        let commit = run_git(&repo, &args(&["commit", "-m", "ignore"]), GIT_TIMEOUT).await;
        assert_eq!(commit.unwrap().code, 0);
        std::fs::write(repo.join(".env"), "TOKEN=1\n").unwrap();
        std::fs::create_dir_all(repo.join("secret")).unwrap();
        std::fs::write(repo.join("secret/key.txt"), "key\n").unwrap();

        let created = create(&data, &normalize(&repo), None).await;
        assert_eq!(created["ok"], true, "create: {created}");
        assert_eq!(created["worktree"]["includedFiles"], 2, "{created}");
        assert_eq!(
            created["worktree"]["dirty"], true,
            "copied ignored files must be visible to the UI: {created}"
        );
        // `onlyIgnored` is what lets the renderer distinguish "nothing but ignored
        // files" from real uncommitted work. It must be true here so a worktree
        // referenced by a task can still reach the confirmed force path.
        assert_eq!(
            created["worktree"]["onlyIgnored"], true,
            "copied .env must be reported as ignored-only: {created}"
        );
        let path = Path::new(created["worktree"]["path"].as_str().unwrap());
        let path_str = path.to_str().unwrap();
        assert!(path.join(".env").is_file());
        assert!(path.join("secret/key.txt").is_file());

        // The list view drives the UI's `force` flag (`dirty === true && no tasks`);
        // it has to agree with the removal precheck or the delete button can never succeed.
        let listed = list(&data, &normalize(&repo)).await.unwrap();
        let entry = listed["worktrees"]
            .as_array()
            .unwrap()
            .iter()
            .find(|entry| entry["path"].as_str() == path.to_str())
            .unwrap_or_else(|| panic!("created worktree not listed: {listed}"))
            .clone();
        assert_eq!(entry["dirty"], true, "list: {listed}");
        assert_eq!(entry["onlyIgnored"], true, "list: {listed}");

        // The row is created the same way worktree creation reserves it: `workspacePath` is
        // the project workspace (the source repository here), `root_path` is the task cwd and
        // `worktree_root` is the worktree root. `worktree_task_refs` must match the root.
        // It has to live in the same data base `remove_with_use` reads, or the in-use check
        // would look at an empty tasks index and let the deletion through.
        let home = data.clone();
        let cwd = created["cwd"].as_str().unwrap();
        crate::hostdb::reserve_worktree_task(
            &home,
            &json!({"taskId": "t1", "workspacePath": normalize(&repo), "title": "task"}),
            Some("p1"),
            cwd,
            path_str,
        )
        .unwrap();
        let active = crate::hostdb::worktree_task_refs(&home, path_str).unwrap();
        assert_eq!(active.len(), 1, "active task must be listed: {active:?}");
        assert_eq!(active[0]["archived"], false);

        // Removal is refused while the task session is still running (the RPC layer passes the
        // live projection's running ids), even for an ignored-only checkout.
        let running = WorktreeRemovalUse {
            running_sessions: vec!["t1".into()],
            terminals: Vec::new(),
        };
        let refused_running = remove_with_use(&data, path_str, true, &running).await;
        assert_eq!(refused_running["ok"], false, "{refused_running}");
        assert_eq!(refused_running["error"]["code"], "worktree-in-use");
        assert_eq!(refused_running["error"]["detail"], "running");
        assert!(path.exists());

        // A terminal inside the directory is refused the same way.
        let terminal = WorktreeRemovalUse {
            running_sessions: Vec::new(),
            terminals: vec!["term-1".into()],
        };
        let refused_terminal = remove_with_use(&data, path_str, true, &terminal).await;
        assert_eq!(refused_terminal["error"]["code"], "worktree-in-use");
        assert_eq!(refused_terminal["error"]["detail"], "terminal");
        assert!(path.exists());

        // A real untracked change next to the ignored files flips `onlyIgnored` off. The host
        // must refuse force here: this is the stale-list data-loss path.
        std::fs::write(path.join("real.txt"), "work\n").unwrap();
        let mixed = list(&data, &normalize(&repo)).await.unwrap();
        let mixed_entry = mixed["worktrees"]
            .as_array()
            .unwrap()
            .iter()
            .find(|entry| entry["path"].as_str() == path.to_str())
            .unwrap();
        assert_eq!(mixed_entry["dirty"], true, "list: {mixed}");
        assert_eq!(
            mixed_entry["onlyIgnored"], false,
            "real untracked work must not look like ignored-only: {mixed}"
        );
        let refused_force =
            remove_with_use(&data, path_str, true, &WorktreeRemovalUse::default()).await;
        assert_eq!(refused_force["ok"], false, "{refused_force}");
        assert_eq!(refused_force["error"]["code"], "worktree-dirty");
        assert!(path.join("real.txt").is_file());

        // Non-forced removal still refuses the ignored files.
        let refused = remove(&data, path_str, false).await;
        assert_eq!(refused["ok"], false, "remove: {refused}");
        assert_eq!(refused["error"]["code"], "worktree-dirty");
        assert!(
            path.join(".env").is_file(),
            "refused removal must keep copied files"
        );

        // Back to ignored-only: no running session/terminal, so the confirmed force succeeds.
        std::fs::remove_file(path.join("real.txt")).unwrap();
        let removed = remove_with_use(&data, path_str, true, &WorktreeRemovalUse::default()).await;
        assert_eq!(removed["ok"], true, "remove: {removed}");
        assert!(!path.exists());

        // Archived rows stay in the result (the dialog's "archived" badge) but are no longer
        // active. Archived rows can never authorize force over real changes because the host
        // rechecks the checkout itself.
        crate::hostdb::mutate_task(
            &home,
            "archiveTask",
            &json!({"taskId": "t1", "workspacePath": normalize(&repo)}),
        )
        .unwrap();
        let archived = crate::hostdb::worktree_task_refs(&home, path_str).unwrap();
        assert_eq!(
            archived.len(),
            1,
            "archived row must stay visible: {archived:?}"
        );
        assert_eq!(archived[0]["archived"], true);

        std::fs::remove_dir_all(repo.parent().unwrap()).ok();
        std::fs::remove_dir_all(data).ok();
        std::fs::remove_dir_all(home).ok();
    }

    #[tokio::test]
    async fn carry_changes_copies_staged_unstaged_and_untracked() {
        let repo = init_repo("carry").await;
        let data = temp_dir("carry-data");
        std::fs::write(repo.join("a.txt"), "one\nstaged\n").unwrap();
        let _ = run_git(&repo, &args(&["add", "a.txt"]), GIT_TIMEOUT).await;
        std::fs::write(repo.join("a.txt"), "one\nstaged\nunstaged\n").unwrap();
        std::fs::write(repo.join("new.txt"), "untracked\n").unwrap();

        let created = create_with(&data, &normalize(&repo), None, true).await;
        assert_eq!(created["ok"], true, "create: {created}");
        assert_eq!(created["worktree"]["carriedUntracked"], 1, "{created}");
        let path = Path::new(created["worktree"]["path"].as_str().unwrap());
        assert_eq!(
            std::fs::read_to_string(path.join("a.txt")).unwrap(),
            "one\nstaged\nunstaged\n"
        );
        assert_eq!(
            std::fs::read_to_string(path.join("new.txt")).unwrap(),
            "untracked\n"
        );

        let clean_data = temp_dir("carry-clean-data");
        let clean = create(&clean_data, &normalize(&repo), None).await;
        let clean_path = Path::new(clean["worktree"]["path"].as_str().unwrap());
        assert_eq!(
            std::fs::read_to_string(clean_path.join("a.txt")).unwrap(),
            "one\n"
        );
        assert!(!clean_path.join("new.txt").exists());

        // Carried staged/unstaged/untracked changes are real work: force must refuse them.
        let refused = remove(&data, path.to_str().unwrap(), true).await;
        assert_eq!(refused["ok"], false, "force: {refused}");
        assert_eq!(refused["error"]["code"], "worktree-dirty");
        assert!(path.join("new.txt").is_file());
        let _ = run_git(path, &args(&["reset", "--hard"]), GIT_TIMEOUT).await;
        std::fs::remove_file(path.join("new.txt")).ok();
        let _ = remove(&data, path.to_str().unwrap(), false).await;
        let _ = remove(&clean_data, clean_path.to_str().unwrap(), false).await;
        std::fs::remove_dir_all(repo.parent().unwrap()).ok();
        std::fs::remove_dir_all(data).ok();
        std::fs::remove_dir_all(clean_data).ok();
    }

    #[tokio::test]
    async fn start_refs_and_rejects_non_repo() {
        let repo = init_repo("refs").await;
        let data = temp_dir("refs-data");
        let source = normalize(&repo);

        let refs = start_refs(&source).await.unwrap();
        assert!(!refs["head"]["branchName"].as_str().unwrap().is_empty());
        assert!(refs["localBranches"]
            .as_array()
            .unwrap()
            .iter()
            .any(|name| name.as_str() == refs["head"]["branchName"].as_str()));
        assert!(refs["remoteBranches"].as_array().unwrap().is_empty());

        let plain = temp_dir("refs-plain");
        assert_eq!(start_refs(&normalize(&plain)).await.unwrap(), J::Null);
        let created = create(&data, &normalize(&plain), None).await;
        assert_eq!(created["error"]["code"], "not-repository");

        std::fs::remove_dir_all(repo.parent().unwrap()).ok();
        std::fs::remove_dir_all(data).ok();
        std::fs::remove_dir_all(plain).ok();
    }
}
