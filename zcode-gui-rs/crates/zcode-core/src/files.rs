//! Host-side file helpers ported from the official `fileService` and
//! `workspaceFileIgnore` modules.
//!
//! The renderer uses these for image/Markdown previews, scratch workspaces and the
//! `.zcodeignore` editor in Settings. They are intentionally small and local: no file
//! watching, search index or design-source editing.

use base64::Engine;
use serde_json::{json, Value as J};
use std::collections::BTreeSet;
use std::fs;
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};

const DEFAULT_MEDIA_PREVIEW_BYTES: u64 = 4 * 1024 * 1024;
const MAX_MEDIA_PREVIEW_BYTES: u64 = 8 * 1024 * 1024;
const DEFAULT_TEXT_READ_BYTES: u64 = 128 * 1024;
const MAX_TEXT_READ_BYTES: u64 = 256 * 1024;
const MAX_BINARY_READ_BYTES: u64 = 1024 * 1024;
const MAX_BINARY_PREVIEW_BYTES: u64 = 25 * 1024 * 1024;
const SCRATCH_WORKSPACE_ROOT: &str = "ZCodeProject";
const CONVERSATION_WORKSPACE: &str = ".zcode/workspace/default";

const IGNORE_FILE: &str = ".zcodeignore";
const GITIGNORE_FILE: &str = ".gitignore";

const SYNC_MARKER: &str =
    "# ===== ↑ 以上同步自 .gitignore（「从 .gitignore 同步」只重写以上部分）=====";
const DEFAULTS_MARKER: &str =
    "# ----- ↑ 以上为 ZCode 默认排除规则（自定义规则请写在本行下方，不会被同步/恢复改动）-----";
const CUSTOM_HINT: &str = "# 自定义规则写在下方（本行提示可删除）";

const BUILTIN_IGNORE_LINES: &[&str] = &[
    ".git/",
    ".hg/",
    ".svn/",
    "node_modules/",
    "bower_components/",
    "jspm_packages/",
    "__pycache__/",
    "site-packages/",
    "venv/",
    "coverage/",
    "htmlcov/",
    "lcov-report/",
    "cmakefiles/",
    "cmake-build-*/",
    "bazel-*/",
    "pods/",
    "deriveddata/",
    "storybook-static/",
    "playwright-report/",
    "test-results/",
    "allure-results/",
    "allure-report/",
    "cdk.out/",
    "*.egg-info/",
    "*.dist-info/",
    "eggs/",
    "pip-wheel-metadata/",
    "wheels/",
];

const TEMPLATE_HEADER: &[&str] = &[
    "# ZCode 工作区文件搜索忽略规则（.zcodeignore）",
    "# 语法与 .gitignore 一致，只影响 ZCode 的 @ 文件候选 / Command Center / 文件树搜索，",
    "# 不影响文件树浏览、上传或 Agent 文件访问。",
    "# 修改 .gitignore 不会自动同步到本文件；可在设置页「从 .gitignore 同步」。",
    "",
];

fn media_type(path: &Path) -> &'static str {
    let extension = path
        .extension()
        .and_then(|value| value.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    match extension.as_str() {
        "apng" => "image/apng",
        "avif" => "image/avif",
        "bmp" => "image/bmp",
        "gif" => "image/gif",
        "ico" => "image/x-icon",
        "jpeg" | "jpg" => "image/jpeg",
        "png" => "image/png",
        "svg" => "image/svg+xml",
        "webp" => "image/webp",
        "mp4" => "video/mp4",
        "m4v" => "video/x-m4v",
        "mov" => "video/quicktime",
        "webm" => "video/webm",
        "mp3" => "audio/mpeg",
        "wav" => "audio/wav",
        "m4a" => "audio/mp4",
        "ogg" | "opus" => "audio/ogg",
        "flac" => "audio/flac",
        "weba" => "audio/webm",
        _ => "application/octet-stream",
    }
}

pub fn read_media_preview(path: &str, max_bytes: Option<u64>) -> Result<J, String> {
    let metadata = fs::metadata(path).map_err(|error| error.to_string())?;
    if !metadata.is_file() {
        return Err(format!("Path is not a file: {path}"));
    }
    let max_bytes = max_bytes
        .unwrap_or(DEFAULT_MEDIA_PREVIEW_BYTES)
        .clamp(1, MAX_MEDIA_PREVIEW_BYTES);
    if metadata.len() > max_bytes {
        return Err(format!("File is too large to preview: {path}"));
    }
    let bytes = fs::read(path).map_err(|error| error.to_string())?;
    Ok(json!({
        "path": path,
        "mediaType": media_type(Path::new(path)),
        "dataBase64": base64::engine::general_purpose::STANDARD.encode(&bytes),
        "totalBytes": metadata.len(),
    }))
}

fn read_range(path: &str, offset: u64, length: u64) -> Result<Vec<u8>, String> {
    let mut file = fs::File::open(path).map_err(|error| error.to_string())?;
    file.seek(SeekFrom::Start(offset))
        .map_err(|error| error.to_string())?;
    let mut bytes = Vec::new();
    file.take(length)
        .read_to_end(&mut bytes)
        .map_err(|error| error.to_string())?;
    Ok(bytes)
}

fn is_probably_binary(bytes: &[u8]) -> bool {
    if bytes.is_empty() {
        return false;
    }
    let mut suspicious = 0usize;
    for &value in bytes {
        if value == 0 {
            return true;
        }
        let whitespace = matches!(value, 9 | 10 | 12 | 13);
        let control = (1..=8).contains(&value) || (14..=31).contains(&value) || value == 127;
        if !whitespace && control {
            suspicious += 1;
        }
    }
    suspicious * 10 > bytes.len() * 3
}

pub fn read_text_file(path: &str, offset: Option<u64>, length: Option<u64>) -> Result<J, String> {
    let metadata = fs::metadata(path).map_err(|error| error.to_string())?;
    if !metadata.is_file() {
        return Err(format!("Path is not a file: {path}"));
    }
    let offset = offset.unwrap_or(0);
    let total_bytes = metadata.len();
    if offset >= total_bytes {
        return Ok(json!({
            "path": path,
            "content": "",
            "offset": offset,
            "bytesRead": 0,
            "totalBytes": total_bytes,
            "truncated": false,
            "isBinary": false,
        }));
    }
    let target = length
        .unwrap_or(DEFAULT_TEXT_READ_BYTES)
        .clamp(1, MAX_TEXT_READ_BYTES);
    let read_length = target.min(total_bytes - offset);
    let bytes = read_range(path, offset, read_length)?;
    let binary = is_probably_binary(&bytes);
    let content = if binary {
        String::new()
    } else {
        String::from_utf8_lossy(&bytes).into_owned()
    };
    Ok(json!({
        "path": path,
        "content": content,
        "offset": offset,
        "bytesRead": bytes.len(),
        "totalBytes": total_bytes,
        "truncated": (offset + bytes.len() as u64) < total_bytes,
        "isBinary": binary,
    }))
}

/// Range reads must arrive in the renderer as a top-level `Uint8Array`, which the RPC
/// protocol only supports via a Buffer value (not JSON). The channel layer decodes this
/// sentinel into `proto::Value::Buffer` before encoding the response frame.
pub fn read_file_range(path: &str, offset: u64, length: u64) -> Result<J, String> {
    let metadata = fs::metadata(path).map_err(|error| error.to_string())?;
    if !metadata.is_file() {
        return Err(format!("Path is not a file: {path}"));
    }
    if offset >= metadata.len() {
        return Ok(json!({"__zcodeRawBytesBase64": ""}));
    }
    let length = length.clamp(1, MAX_BINARY_READ_BYTES);
    let read_length = length.min(metadata.len() - offset);
    let bytes = read_range(path, offset, read_length)?;
    Ok(json!({
        "__zcodeRawBytesBase64": base64::engine::general_purpose::STANDARD.encode(bytes),
    }))
}

pub fn read_binary_preview(path: &str, max_bytes: Option<u64>) -> Result<J, String> {
    let metadata = fs::metadata(path).map_err(|error| error.to_string())?;
    if !metadata.is_file() {
        return Err(format!("Path is not a file: {path}"));
    }
    let max_bytes = max_bytes
        .unwrap_or(MAX_BINARY_PREVIEW_BYTES)
        .clamp(1, MAX_BINARY_PREVIEW_BYTES);
    if metadata.len() > max_bytes {
        return Err(format!("File is too large to preview: {path}"));
    }
    let bytes = fs::read(path).map_err(|error| error.to_string())?;
    Ok(json!({
        "path": path,
        "dataBase64": base64::engine::general_purpose::STANDARD.encode(&bytes),
        "totalBytes": metadata.len(),
    }))
}

pub fn resolve_path(path: &str) -> Result<String, String> {
    let resolved = crate::pathutil::real_or(Path::new(path));
    Ok(crate::pathutil::normalize(&resolved))
}

pub fn ensure_conversation_workspace(home: &Path) -> Result<J, String> {
    let path = home.join(CONVERSATION_WORKSPACE);
    let existed = path.is_dir();
    if let Err(error) = fs::create_dir_all(&path) {
        if !path.is_dir() {
            return Err(error.to_string());
        }
    }
    if !path.is_dir() {
        return Err(format!(
            "Workspace path is not a directory: {}",
            path.display()
        ));
    }
    Ok(json!({
        "path": crate::pathutil::normalize(&path),
        "created": !existed,
        "workspacePurpose": "conversation",
    }))
}

pub fn create_scratch_workspace(home: &Path, name: &str) -> Result<J, String> {
    let name = name.trim();
    if name.is_empty() {
        return Err("Workspace name is required.".to_string());
    }
    if name.contains('/') || name.contains('\\') {
        return Err("Workspace name cannot contain path separators.".to_string());
    }
    // Separator checks alone are not enough. `..` would walk up to `home` (join + a directory
    // that already exists makes `create_dir_all` succeed), and on Windows a drive-relative
    // prefix such as `C:` replaces the whole path it is joined to. Accept exactly one ordinary
    // component and reject `.`, `..`, empty and every Prefix/RootDir component.
    let mut components = Path::new(name).components();
    match (components.next(), components.next()) {
        (Some(std::path::Component::Normal(_)), None) => {}
        _ => return Err("Workspace name must be a single directory name.".to_string()),
    }
    let root = home.join(SCRATCH_WORKSPACE_ROOT);
    let path = root.join(name);
    fs::create_dir_all(&path).map_err(|error| error.to_string())?;
    if !path.is_dir() {
        return Err(format!(
            "Workspace path is not a directory: {}",
            path.display()
        ));
    }
    // Resolve symlinks and lingering `.`/`..` so the name cannot alias a directory outside the
    // scratch root. Canonicalize both sides: on macOS `/var` becomes `/private/var`.
    let real_root = fs::canonicalize(&root).map_err(|error| error.to_string())?;
    let real_path = fs::canonicalize(&path).map_err(|error| error.to_string())?;
    if !real_path.starts_with(&real_root) {
        return Err("Workspace name must stay inside the scratch workspace root.".to_string());
    }
    Ok(json!({"path": crate::pathutil::normalize(&path)}))
}

fn read_optional(path: &Path) -> Result<Option<String>, String> {
    match fs::read_to_string(path) {
        Ok(content) => Ok(Some(content)),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(None),
        Err(error) => Err(error.to_string()),
    }
}

fn declared_rules(gitignore: &str) -> BTreeSet<String> {
    let mut declared = BTreeSet::new();
    for line in gitignore.split('\n') {
        let line = line.trim();
        if line.is_empty() || line.starts_with('#') || line.starts_with('!') {
            continue;
        }
        declared.insert(line.to_string());
        declared.insert(line.trim_end_matches('/').to_string());
    }
    declared
}

fn defaults_section(gitignore: Option<&str>) -> String {
    match gitignore {
        None => BUILTIN_IGNORE_LINES.join("\n"),
        Some(content) => {
            let declared = declared_rules(content);
            BUILTIN_IGNORE_LINES
                .iter()
                .filter(|line| {
                    !declared.contains(**line) && !declared.contains(line.trim_end_matches('/'))
                })
                .copied()
                .collect::<Vec<_>>()
                .join("\n")
        }
    }
}

fn gitignore_section(gitignore: Option<&str>) -> String {
    match gitignore {
        Some(content) if !content.trim().is_empty() => {
            if content.ends_with('\n') {
                content.to_string()
            } else {
                format!("{content}\n")
            }
        }
        _ => format!("{}\n", TEMPLATE_HEADER.join("\n")),
    }
}

fn build_template(gitignore: Option<&str>) -> String {
    [
        gitignore_section(gitignore),
        SYNC_MARKER.to_string(),
        defaults_section(gitignore),
        DEFAULTS_MARKER.to_string(),
        CUSTOM_HINT.to_string(),
        String::new(),
    ]
    .join("\n")
}

struct Sections {
    gitignore: String,
    defaults: String,
    custom: String,
}

fn split_sections(content: &str) -> Option<Sections> {
    let lines: Vec<&str> = content.split('\n').collect();
    let sync = lines.iter().position(|line| line.trim() == SYNC_MARKER)?;
    let defaults = lines
        .iter()
        .position(|line| line.trim() == DEFAULTS_MARKER)?;
    if defaults <= sync {
        return None;
    }
    Some(Sections {
        gitignore: lines[..sync].join("\n"),
        defaults: lines[sync + 1..defaults].join("\n").trim().to_string(),
        custom: lines[defaults + 1..]
            .join("\n")
            .trim_start_matches('\n')
            .to_string(),
    })
}

fn finish(content: String) -> String {
    format!("{}\n", content.trim_end_matches('\n'))
}

fn sync_from_gitignore(current: &str, gitignore: Option<&str>) -> String {
    let Some(sections) = split_sections(current) else {
        return build_template(gitignore);
    };
    finish(
        [
            gitignore_section(gitignore),
            SYNC_MARKER.to_string(),
            sections.defaults,
            DEFAULTS_MARKER.to_string(),
            sections.custom,
        ]
        .join("\n"),
    )
}

fn reset_defaults(current: &str, gitignore: Option<&str>) -> String {
    let Some(sections) = split_sections(current) else {
        return build_template(gitignore);
    };
    finish(
        [
            sections.gitignore.clone(),
            SYNC_MARKER.to_string(),
            defaults_section(Some(&sections.gitignore)),
            DEFAULTS_MARKER.to_string(),
            sections.custom,
        ]
        .join("\n"),
    )
}

fn ignore_path(root: &Path) -> PathBuf {
    root.join(IGNORE_FILE)
}

pub fn read_workspace_ignore(root: &str) -> Result<J, String> {
    let root = Path::new(root);
    if let Some(content) = read_optional(&ignore_path(root))? {
        return Ok(json!({"content": content, "source": "file"}));
    }
    let gitignore = read_optional(&root.join(GITIGNORE_FILE))?;
    Ok(json!({
        "content": build_template(gitignore.as_deref()),
        "source": "template",
    }))
}

fn write_atomic(path: &Path, content: &str) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(|error| error.to_string())?;
    }
    let name = path
        .file_name()
        .map(|value| value.to_string_lossy().to_string())
        .unwrap_or_else(|| "file".to_string());
    let temp = path.with_file_name(format!(
        ".{name}.{}-{}.tmp",
        std::process::id(),
        chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0)
    ));
    let mut file = fs::File::create(&temp).map_err(|error| error.to_string())?;
    file.write_all(content.as_bytes())
        .map_err(|error| error.to_string())?;
    file.flush().map_err(|error| error.to_string())?;
    drop(file);
    fs::rename(&temp, path).map_err(|error| {
        let _ = fs::remove_file(&temp);
        error.to_string()
    })
}

pub fn write_workspace_ignore(root: &str, content: &str) -> Result<(), String> {
    write_atomic(&ignore_path(Path::new(root)), content)
}

pub fn transform_workspace_ignore(root: &str, transform: &str) -> Result<J, String> {
    let root = Path::new(root);
    let existing = read_optional(&ignore_path(root))?;
    let gitignore = read_optional(&root.join(GITIGNORE_FILE))?;
    let current = existing.unwrap_or_else(|| build_template(gitignore.as_deref()));
    let content = match transform {
        "sync-gitignore" => sync_from_gitignore(&current, gitignore.as_deref()),
        "reset-defaults" => reset_defaults(&current, gitignore.as_deref()),
        other => return Err(format!("Unsupported workspace ignore transform: {other}")),
    };
    Ok(json!({"content": content}))
}

/// Host-side `file.*` dispatcher. Keeping parameter parsing and filesystem work here lets
/// the channel router stay focused on protocol routing.
pub fn dispatch(
    method: &str,
    request: &J,
    home: &Path,
    fallback_workspace: &str,
) -> Result<J, String> {
    let path = || {
        request
            .get("path")
            .and_then(|value| value.as_str())
            .ok_or_else(|| "path is required".to_string())
    };
    let root = || {
        request
            .get("rootPath")
            .and_then(|value| value.as_str())
            .unwrap_or(fallback_workspace)
    };
    match method {
        "readdir" => {
            let out = crate::hostdb::read_directory(home, request)?;
            Ok(out.get("entries").cloned().unwrap_or_else(|| json!([])))
        }
        "stat" => {
            let path = path()?;
            let metadata = fs::metadata(path).map_err(|error| error.to_string())?;
            let modified = metadata
                .modified()
                .ok()
                .and_then(|time| time.duration_since(std::time::UNIX_EPOCH).ok())
                .map(|duration| duration.as_millis() as i64)
                .unwrap_or(0);
            Ok(json!({
                "path": path,
                "type": if metadata.is_dir() { "directory" } else { "file" },
                "size": if metadata.is_file() { metadata.len() } else { 0 },
                "mtimeMs": modified,
            }))
        }
        "readMediaPreview" => read_media_preview(
            path()?,
            request.get("maxBytes").and_then(|value| value.as_u64()),
        ),
        "readTextFile" => read_text_file(
            path()?,
            request.get("offset").and_then(|value| value.as_u64()),
            request.get("length").and_then(|value| value.as_u64()),
        ),
        "readFileRange" => read_file_range(
            path()?,
            request
                .get("offset")
                .and_then(|value| value.as_u64())
                .unwrap_or(0),
            request
                .get("length")
                .and_then(|value| value.as_u64())
                .ok_or_else(|| "length is required".to_string())?,
        ),
        "readBinaryPreview" => read_binary_preview(
            path()?,
            request.get("maxBytes").and_then(|value| value.as_u64()),
        ),
        "resolvePath" => resolve_path(path()?).map(J::String),
        "ensureConversationWorkspace" => ensure_conversation_workspace(home),
        "createScratchWorkspace" => {
            let name = request
                .get("name")
                .and_then(|value| value.as_str())
                .ok_or_else(|| "name is required".to_string())?;
            create_scratch_workspace(home, name)
        }
        "readWorkspaceFileSearchIgnore" => read_workspace_ignore(root()),
        "writeWorkspaceFileSearchIgnore" => {
            let content = request
                .get("content")
                .and_then(|value| value.as_str())
                .ok_or_else(|| "content is required".to_string())?;
            write_workspace_ignore(root(), content).map(|_| J::Null)
        }
        "applyWorkspaceFileSearchIgnoreTransform" => {
            let transform = request
                .get("transform")
                .and_then(|value| value.as_str())
                .ok_or_else(|| "transform is required".to_string())?;
            transform_workspace_ignore(root(), transform)
        }
        _ => Ok(J::Null),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        let path = std::env::temp_dir().join(format!(
            "zcode-files-{tag}-{}-{}",
            std::process::id(),
            chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0)
        ));
        fs::create_dir_all(&path).unwrap();
        path
    }

    #[test]
    fn media_preview_returns_base64_and_type() {
        let dir = temp_dir("media");
        let file = dir.join("pixel.png");
        let bytes = [0x89u8, b'P', b'N', b'G', 0, 1, 2, 3];
        fs::write(&file, bytes).unwrap();
        let preview = read_media_preview(file.to_str().unwrap(), None).unwrap();
        assert_eq!(preview["mediaType"], "image/png");
        assert_eq!(preview["totalBytes"], bytes.len());
        let decoded = base64::engine::general_purpose::STANDARD
            .decode(preview["dataBase64"].as_str().unwrap())
            .unwrap();
        assert_eq!(decoded, bytes);
        fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn media_preview_rejects_oversized_files() {
        let dir = temp_dir("media-large");
        let file = dir.join("big.png");
        fs::write(&file, vec![0u8; 32]).unwrap();
        let error = read_media_preview(file.to_str().unwrap(), Some(8)).unwrap_err();
        assert!(error.contains("too large"), "{error}");
        fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn text_range_and_binary_reads_match_official_shape() {
        let dir = temp_dir("text");
        let text = dir.join("note.txt");
        fs::write(&text, "hello world\n").unwrap();
        let slice = read_text_file(text.to_str().unwrap(), Some(6), Some(5)).unwrap();
        assert_eq!(slice["content"], "world");
        assert_eq!(slice["offset"], 6);
        assert_eq!(slice["bytesRead"], 5);
        assert_eq!(slice["totalBytes"], 12);
        assert_eq!(slice["truncated"], true);
        assert_eq!(slice["isBinary"], false);

        let binary = dir.join("blob.bin");
        fs::write(&binary, [0u8, 1, 2, 3]).unwrap();
        let slice = read_text_file(binary.to_str().unwrap(), None, None).unwrap();
        assert_eq!(slice["isBinary"], true);
        assert_eq!(slice["content"], "");

        let range = read_file_range(binary.to_str().unwrap(), 1, 2).unwrap();
        let range = base64::engine::general_purpose::STANDARD
            .decode(range["__zcodeRawBytesBase64"].as_str().unwrap())
            .unwrap();
        assert_eq!(range, [1u8, 2]);

        let preview = read_binary_preview(binary.to_str().unwrap(), None).unwrap();
        let decoded = base64::engine::general_purpose::STANDARD
            .decode(preview["dataBase64"].as_str().unwrap())
            .unwrap();
        assert_eq!(decoded, [0u8, 1, 2, 3]);
        assert_eq!(preview["totalBytes"], 4);
        fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn scratch_and_conversation_workspaces_are_created() {
        let home = temp_dir("workspaces");
        let scratch = create_scratch_workspace(&home, "demo").unwrap();
        assert!(Path::new(scratch["path"].as_str().unwrap()).is_dir());
        assert!(create_scratch_workspace(&home, "a/b").is_err());

        let first = ensure_conversation_workspace(&home).unwrap();
        assert_eq!(first["created"], true);
        assert!(Path::new(first["path"].as_str().unwrap()).is_dir());
        let second = ensure_conversation_workspace(&home).unwrap();
        assert_eq!(second["created"], false);
        fs::remove_dir_all(home).ok();
    }

    #[test]
    fn scratch_workspace_rejects_traversal_names() {
        let home = temp_dir("scratch-traversal");
        let root = home.join(SCRATCH_WORKSPACE_ROOT);
        for name in ["", "   ", ".", "..", "a/b", "a\\b", "..\\..", "../escape"] {
            assert!(
                create_scratch_workspace(&home, name).is_err(),
                "expected {name:?} to be rejected"
            );
        }
        // Rejected names must not have created the scratch root (in particular `..` must not
        // have resolved to `home` and reported it as the workspace).
        assert!(!root.exists());

        let created = create_scratch_workspace(&home, "demo").unwrap();
        let returned = Path::new(created["path"].as_str().unwrap());
        assert!(returned.is_dir());
        let real_root = fs::canonicalize(&root).unwrap();
        let real_returned = fs::canonicalize(returned).unwrap();
        assert!(real_returned.starts_with(&real_root));
        assert_ne!(real_returned, fs::canonicalize(&home).unwrap());
        fs::remove_dir_all(home).ok();
    }

    #[cfg(windows)]
    #[test]
    fn scratch_workspace_rejects_windows_prefixes() {
        let home = temp_dir("scratch-prefix");
        for name in ["C:", r"C:\Temp", r"\\server\share"] {
            assert!(
                create_scratch_workspace(&home, name).is_err(),
                "expected {name:?} to be rejected"
            );
        }
        fs::remove_dir_all(home).ok();
    }

    #[test]
    fn ignore_template_contains_gitignore_and_defaults() {
        let root = temp_dir("ignore");
        fs::write(root.join(GITIGNORE_FILE), "dist/\nnode_modules\n").unwrap();
        let read = read_workspace_ignore(root.to_str().unwrap()).unwrap();
        assert_eq!(read["source"], "template");
        let content = read["content"].as_str().unwrap();
        assert!(content.contains("dist/"));
        assert!(content.contains(SYNC_MARKER));
        assert!(content.contains(DEFAULTS_MARKER));
        // node_modules is already declared by .gitignore and must not be duplicated.
        assert_eq!(content.matches("node_modules/").count(), 0);
        assert!(content.contains("*.egg-info/"));

        write_workspace_ignore(root.to_str().unwrap(), "# custom\n").unwrap();
        let read = read_workspace_ignore(root.to_str().unwrap()).unwrap();
        assert_eq!(read["source"], "file");
        assert_eq!(read["content"], "# custom\n");
        fs::remove_dir_all(root).ok();
    }

    #[test]
    fn ignore_transforms_preserve_custom_section() {
        let root = temp_dir("ignore-transform");
        fs::write(root.join(GITIGNORE_FILE), "dist/\n").unwrap();
        let initial = build_template(Some("dist/\n"));
        let content = format!("{initial}build-output/\n");
        write_workspace_ignore(root.to_str().unwrap(), &content).unwrap();

        fs::write(root.join(GITIGNORE_FILE), "dist/\ncoverage/\n").unwrap();
        let synced = transform_workspace_ignore(root.to_str().unwrap(), "sync-gitignore").unwrap();
        let synced = synced["content"].as_str().unwrap();
        assert!(synced.contains("coverage/"));
        assert!(synced.contains("build-output/"), "{synced}");

        let reset = transform_workspace_ignore(root.to_str().unwrap(), "reset-defaults").unwrap();
        let reset = reset["content"].as_str().unwrap();
        assert!(reset.contains("coverage/"));
        assert!(reset.contains("build-output/"), "{reset}");
        assert!(transform_workspace_ignore(root.to_str().unwrap(), "nope").is_err());
        fs::remove_dir_all(root).ok();
    }
}
