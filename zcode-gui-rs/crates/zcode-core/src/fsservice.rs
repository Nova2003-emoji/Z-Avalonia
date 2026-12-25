//! Workspace-scoped filesystem service (`fs.*`) used by hostd.
//!
//! Everything here is workspace-bound: paths are resolved under the workspace root and any
//! lexical traversal, absolute escape or symlink that resolves outside the root is rejected.
//! Reads reuse [`crate::files::read_text_file`] for the official size/binary detection.

use serde_json::{json, Value as J};
use std::fs;
use std::io::Write as _;
use std::path::{Component, Path, PathBuf};
use std::time::UNIX_EPOCH;

const MAX_TREE_ENTRIES: usize = 5_000;
const MAX_TREE_DEPTH: usize = 8;
const MAX_SEARCH_RESULTS: usize = 1_000;
const MAX_SEARCH_FILES: usize = 20_000;
const MAX_SEARCH_FILE_BYTES: u64 = 2 * 1024 * 1024;
const MAX_WRITE_BYTES: usize = 4 * 1024 * 1024;
const MAX_READ_BYTES: u64 = 512 * 1024;

/// Directories that are practically never part of a source tree or file preview.
const BUILTIN_IGNORED_DIRS: &[&str] = &[
    ".git",
    ".hg",
    ".svn",
    "node_modules",
    "target",
    "dist",
    "build",
    "out",
    ".next",
    ".nuxt",
    ".cache",
    "__pycache__",
    ".pytest_cache",
    ".mypy_cache",
    ".venv",
    "venv",
    "coverage",
    ".idea",
];

#[derive(Debug, Clone)]
struct IgnoreRule {
    pattern: String,
    dir_only: bool,
}

#[derive(Debug, Default)]
struct Ignores {
    rules: Vec<IgnoreRule>,
}

impl Ignores {
    fn load(root: &Path) -> Self {
        let mut ignores = Self::default();
        for name in BUILTIN_IGNORED_DIRS {
            ignores.rules.push(IgnoreRule {
                pattern: (*name).to_string(),
                dir_only: true,
            });
        }
        for file in [".zcodeignore", ".gitignore"] {
            let Ok(content) = fs::read_to_string(root.join(file)) else {
                continue;
            };
            for line in content.lines() {
                let line = line.trim();
                if line.is_empty()
                    || line.starts_with('#')
                    || line.starts_with('!')
                    || line.starts_with("# ===== ")
                    || line.starts_with("# ----- ")
                {
                    continue;
                }
                let dir_only = line.ends_with('/');
                let pattern = line.trim_end_matches('/').trim_start_matches('/');
                if pattern.is_empty() {
                    continue;
                }
                ignores.rules.push(IgnoreRule {
                    pattern: pattern.to_string(),
                    dir_only,
                });
            }
        }
        ignores
    }

    fn is_ignored(&self, relative: &str, name: &str, is_dir: bool) -> bool {
        self.rules.iter().any(|rule| {
            if rule.dir_only && !is_dir {
                return false;
            }
            if rule.pattern.contains('/') {
                wildcard(&rule.pattern, relative)
                    || relative.starts_with(&format!("{}/", rule.pattern))
            } else {
                wildcard(&rule.pattern, name)
            }
        })
    }
}

/// Glob-lite matcher: `*` matches any run (including `/`), `?` one char; `**` collapses to `*`.
fn wildcard(pattern: &str, text: &str) -> bool {
    let pattern: Vec<char> = pattern.chars().collect();
    let text: Vec<char> = text.chars().collect();
    let (mut p, mut t) = (0usize, 0usize);
    let (mut star, mut mark) = (None, 0usize);
    while t < text.len() {
        if p < pattern.len() && (pattern[p] == '?' || pattern[p] == text[t]) {
            p += 1;
            t += 1;
        } else if p < pattern.len() && pattern[p] == '*' {
            star = Some(p);
            mark = t;
            p += 1;
        } else if let Some(star_index) = star {
            p = star_index + 1;
            mark += 1;
            t = mark;
        } else {
            return false;
        }
    }
    while p < pattern.len() && pattern[p] == '*' {
        p += 1;
    }
    p == pattern.len()
}

fn relative_name(root: &Path, path: &Path) -> String {
    path.strip_prefix(root)
        .unwrap_or(path)
        .to_string_lossy()
        .replace('\\', "/")
}

fn modified_ms(metadata: &fs::Metadata) -> i64 {
    metadata
        .modified()
        .ok()
        .and_then(|time| time.duration_since(UNIX_EPOCH).ok())
        .map(|duration| duration.as_millis() as i64)
        .unwrap_or(0)
}

fn reject_unsafe_components(raw: &Path) -> Result<(), String> {
    for component in raw.components() {
        if component == Component::ParentDir {
            return Err("fs.path-traversal: parent components are not allowed".into());
        }
    }
    Ok(())
}

/// Resolve a client path inside the workspace. Accepts relative paths and absolute paths that
/// stay under the root; rejects `..`, drive prefixes, and symlinks pointing outside.
///
/// Path edges fixed for Windows (M6.2):
/// * an empty path or a bare root separator (`/`, `\`) means the workspace root — the UI's
///   "default preview target" is `/`, which `Path::join` would otherwise turn into the drive
///   root on Windows and reject as an escape;
/// * a *rooted but driveless* path (`\docs\a.txt`, `/docs/a.txt` on Windows) is treated as
///   workspace-relative instead of resolving to `<drive>:\docs\a.txt`;
/// * `..` is still rejected before joining so neither form can escape.
pub fn resolve_in_workspace(root: &Path, input: &str) -> Result<(PathBuf, PathBuf), String> {
    let root_real =
        fs::canonicalize(root).map_err(|error| format!("fs.workspace-unavailable: {error}"))?;
    let trimmed = input.trim();
    reject_unsafe_components(Path::new(trimmed))?;
    let candidate = if is_bare_root(trimmed) {
        root_real.clone()
    } else {
        let raw = Path::new(trimmed);
        if raw.is_absolute() {
            raw.to_path_buf()
        } else if raw.has_root() {
            // Windows rooted-but-driveless path: strip the separator so `join` keeps the root.
            root_real.join(trimmed.trim_start_matches(['/', '\\']))
        } else {
            root_real.join(raw)
        }
    };
    let resolved = match fs::canonicalize(&candidate) {
        Ok(path) => path,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            let parent = candidate
                .parent()
                .ok_or_else(|| "fs.invalid-path: missing parent".to_string())?;
            let parent_real =
                fs::canonicalize(parent).map_err(|error| format!("fs.invalid-path: {error}"))?;
            let name = candidate
                .file_name()
                .ok_or_else(|| "fs.invalid-path: missing file name".to_string())?;
            parent_real.join(name)
        }
        Err(error) => return Err(format!("fs.invalid-path: {error}")),
    };
    if !resolved.starts_with(&root_real) {
        return Err("fs.outside-workspace: path escapes the workspace".into());
    }
    Ok((root_real, resolved))
}

/// True for `""`, `/`, `\`, `//`, … — every form the UI may send for "the workspace root".
fn is_bare_root(input: &str) -> bool {
    input.is_empty() || input.chars().all(|ch| ch == '/' || ch == '\\')
}

fn ensure_no_symlink(root: &Path, path: &Path) -> Result<(), String> {
    // The resolved path itself (when it exists) must not be a link: following a link on write
    // could modify a file outside the workspace even if the canonical target currently is inside.
    if let Ok(metadata) = fs::symlink_metadata(path) {
        if metadata.file_type().is_symlink() {
            return Err("fs.symlink: refusing to write through a symbolic link".into());
        }
    }
    let parent = path.parent().unwrap_or(root);
    for ancestor in parent.ancestors() {
        if ancestor == root {
            break;
        }
        if let Ok(metadata) = fs::symlink_metadata(ancestor) {
            if metadata.file_type().is_symlink() {
                return Err("fs.symlink: refusing to traverse a symbolic link".into());
            }
        }
    }
    Ok(())
}

fn entry_value(root: &Path, path: &Path, metadata: &fs::Metadata) -> J {
    let is_dir = metadata.is_dir();
    json!({
        "name": path.file_name().map(|name| name.to_string_lossy().to_string()).unwrap_or_default(),
        "path": crate::pathutil::normalize(path),
        "relativePath": relative_name(root, path),
        "kind": if is_dir { "directory" } else { "file" },
        "size": if is_dir { 0 } else { metadata.len() },
        "mtimeMs": modified_ms(metadata),
        "isSymlink": metadata.file_type().is_symlink(),
    })
}

/// One directory level (or a bounded recursive tree when `depth > 1`).
pub fn list(root: &Path, input: Option<&str>, depth: usize) -> Result<J, String> {
    let (root_real, dir) = resolve_in_workspace(root, input.unwrap_or(""))?;
    if !dir.is_dir() {
        return Err("fs.not-a-directory".into());
    }
    let depth = depth.clamp(0, MAX_TREE_DEPTH);
    let ignores = Ignores::load(&root_real);
    let mut entries = Vec::new();
    if depth <= 1 {
        collect_entries(&root_real, &dir, &ignores, &mut entries);
    } else {
        walk_entries(&root_real, &dir, &ignores, 0, depth, &mut entries);
    }
    entries.sort_by(|left, right| {
        let left_dir = left.get("kind").and_then(J::as_str) == Some("directory");
        let right_dir = right.get("kind").and_then(J::as_str) == Some("directory");
        right_dir.cmp(&left_dir).then_with(|| {
            left.get("name")
                .and_then(J::as_str)
                .unwrap_or("")
                .to_lowercase()
                .cmp(
                    &right
                        .get("name")
                        .and_then(J::as_str)
                        .unwrap_or("")
                        .to_lowercase(),
                )
        })
    });
    let truncated = entries.len() >= MAX_TREE_ENTRIES;
    entries.truncate(MAX_TREE_ENTRIES);
    Ok(json!({
        "path": crate::pathutil::normalize(&dir),
        "relativePath": relative_name(&root_real, &dir),
        "entries": entries,
        "truncated": truncated,
    }))
}

fn collect_entries(root: &Path, dir: &Path, ignores: &Ignores, out: &mut Vec<J>) {
    let Ok(read) = fs::read_dir(dir) else {
        return;
    };
    for item in read.flatten().take(MAX_TREE_ENTRIES) {
        let path = item.path();
        let Ok(metadata) = fs::symlink_metadata(&path) else {
            continue;
        };
        let name = item.file_name().to_string_lossy().to_string();
        let relative = relative_name(root, &path);
        if ignores.is_ignored(&relative, &name, metadata.is_dir()) {
            continue;
        }
        out.push(entry_value(root, &path, &metadata));
    }
}

fn walk_entries(
    root: &Path,
    dir: &Path,
    ignores: &Ignores,
    level: usize,
    max_depth: usize,
    out: &mut Vec<J>,
) {
    if level >= max_depth || out.len() >= MAX_TREE_ENTRIES {
        return;
    }
    let Ok(read) = fs::read_dir(dir) else {
        return;
    };
    for item in read.flatten() {
        if out.len() >= MAX_TREE_ENTRIES {
            return;
        }
        let path = item.path();
        let Ok(metadata) = fs::symlink_metadata(&path) else {
            continue;
        };
        let name = item.file_name().to_string_lossy().to_string();
        let relative = relative_name(root, &path);
        if ignores.is_ignored(&relative, &name, metadata.is_dir()) {
            continue;
        }
        let is_dir = metadata.is_dir();
        out.push(entry_value(root, &path, &metadata));
        if is_dir && !metadata.file_type().is_symlink() {
            walk_entries(root, &path, ignores, level + 1, max_depth, out);
        }
    }
}

/// UTF-8 text read with binary detection and a byte cap.
pub fn read(root: &Path, input: &str, max_bytes: Option<u64>) -> Result<J, String> {
    let (root_real, path) = resolve_in_workspace(root, input)?;
    let metadata = fs::metadata(&path).map_err(|error| format!("fs.read: {error}"))?;
    if !metadata.is_file() {
        // The UI may ask to preview the workspace root (`/`) or a directory entry; report that
        // distinctly so the client can clear the preview instead of showing a raw error.
        return Err(if metadata.is_dir() {
            "fs.is-directory".into()
        } else {
            "fs.not-a-file".into()
        });
    }
    let limit = max_bytes.unwrap_or(MAX_READ_BYTES).clamp(1, MAX_READ_BYTES);
    let path_text = path.to_string_lossy().to_string();
    let mut value = crate::files::read_text_file(&path_text, None, Some(limit))
        .map_err(|error| format!("fs.read: {error}"))?;
    if let Some(object) = value.as_object_mut() {
        object.insert("path".into(), json!(crate::pathutil::normalize(&path)));
        object.insert(
            "relativePath".into(),
            json!(relative_name(&root_real, &path)),
        );
        object.insert("mtimeMs".into(), json!(modified_ms(&metadata)));
    }
    Ok(value)
}

/// Atomic write inside the workspace (same-directory temp + rename).
pub fn write(root: &Path, input: &str, content: &str) -> Result<J, String> {
    if content.len() > MAX_WRITE_BYTES {
        return Err(format!("fs.too-large: limit is {MAX_WRITE_BYTES} bytes"));
    }
    let (root_real, path) = resolve_in_workspace(root, input)?;
    if path.is_dir() {
        // A bare root `/` (or any directory) is never a file target; writing it would otherwise
        // create a sibling of the workspace root via the temp+rename path.
        return Err("fs.is-directory".into());
    }
    ensure_no_symlink(&root_real, &path)?;
    let parent = path
        .parent()
        .ok_or_else(|| "fs.invalid-path: missing parent".to_string())?;
    if !parent.is_dir() {
        return Err("fs.parent-missing: parent directory does not exist".into());
    }
    let name = path
        .file_name()
        .map(|name| name.to_string_lossy().to_string())
        .unwrap_or_else(|| "file".to_string());
    let temp = parent.join(format!(
        ".{name}.{}-{}.tmp",
        std::process::id(),
        chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0)
    ));
    let result = (|| -> Result<(), String> {
        let mut file = fs::File::create(&temp).map_err(|error| error.to_string())?;
        file.write_all(content.as_bytes())
            .map_err(|error| error.to_string())?;
        file.flush().map_err(|error| error.to_string())?;
        drop(file);
        fs::rename(&temp, &path).map_err(|error| error.to_string())
    })();
    if let Err(error) = result {
        let _ = fs::remove_file(&temp);
        return Err(format!("fs.write: {error}"));
    }
    let metadata = fs::metadata(&path).map_err(|error| format!("fs.write: {error}"))?;
    Ok(json!({
        "path": crate::pathutil::normalize(&path),
        "relativePath": relative_name(&root_real, &path),
        "bytesWritten": content.len(),
        "mtimeMs": modified_ms(&metadata),
    }))
}

/// Filename or content search with an ignore-aware walk and a hard result cap.
pub fn search(
    root: &Path,
    query: &str,
    scope: Option<&str>,
    mode: &str,
    limit: usize,
    case_sensitive: bool,
) -> Result<J, String> {
    let query = query.trim();
    if query.is_empty() {
        return Err("fs.search: query is required".into());
    }
    let (root_real, start) = resolve_in_workspace(root, scope.unwrap_or(""))?;
    if !start.is_dir() {
        return Err("fs.search: scope is not a directory".into());
    }
    let limit = limit.clamp(1, MAX_SEARCH_RESULTS);
    let needle = if case_sensitive {
        query.to_string()
    } else {
        query.to_lowercase()
    };
    let ignores = Ignores::load(&root_real);
    let mut items = Vec::new();
    let mut files_seen = 0usize;
    let mut stack = vec![start];
    let mut truncated = false;
    'walk: while let Some(dir) = stack.pop() {
        let Ok(read) = fs::read_dir(&dir) else {
            continue;
        };
        for entry in read.flatten() {
            let path = entry.path();
            let Ok(metadata) = fs::symlink_metadata(&path) else {
                continue;
            };
            let name = entry.file_name().to_string_lossy().to_string();
            let relative = relative_name(&root_real, &path);
            if ignores.is_ignored(&relative, &name, metadata.is_dir()) {
                continue;
            }
            if metadata.is_dir() {
                if !metadata.file_type().is_symlink()
                    && relative.matches('/').count() < MAX_TREE_DEPTH
                {
                    stack.push(path);
                }
                continue;
            }
            if !metadata.is_file() {
                continue;
            }
            files_seen += 1;
            if files_seen > MAX_SEARCH_FILES {
                truncated = true;
                break 'walk;
            }
            let normalized_name = if case_sensitive {
                name.clone()
            } else {
                name.to_lowercase()
            };
            if mode == "file" {
                if normalized_name.contains(&needle) {
                    items.push(json!({
                        "path": crate::pathutil::normalize(&path),
                        "relativePath": relative,
                        "line": J::Null,
                        "preview": name,
                    }));
                }
            } else if metadata.len() <= MAX_SEARCH_FILE_BYTES {
                let Ok(bytes) = fs::read(&path) else {
                    continue;
                };
                if bytes.contains(&0) {
                    continue;
                }
                let text = String::from_utf8_lossy(&bytes);
                for (index, line) in text.lines().enumerate() {
                    let haystack = if case_sensitive {
                        line.to_string()
                    } else {
                        line.to_lowercase()
                    };
                    if haystack.contains(&needle) {
                        items.push(json!({
                            "path": crate::pathutil::normalize(&path),
                            "relativePath": relative,
                            "line": index + 1,
                            "preview": line.trim().chars().take(240).collect::<String>(),
                        }));
                        break;
                    }
                }
            }
            if items.len() >= limit {
                truncated = true;
                break 'walk;
            }
        }
    }
    Ok(json!({
        "items": items,
        "truncated": truncated,
        "query": query,
        "mode": if mode == "file" { "file" } else { "content" },
    }))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_dir(tag: &str) -> PathBuf {
        let path = std::env::temp_dir().join(format!(
            "zcode-fs-{tag}-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|duration| duration.as_nanos())
                .unwrap_or(0)
        ));
        fs::create_dir_all(&path).unwrap();
        path
    }

    #[test]
    fn list_skips_builtin_and_zcodeignore_directories() {
        let root = temp_dir("list");
        fs::create_dir_all(root.join("src")).unwrap();
        fs::create_dir_all(root.join("node_modules/pkg")).unwrap();
        fs::create_dir_all(root.join("generated")).unwrap();
        fs::write(root.join("src/main.rs"), "fn main() {}\n").unwrap();
        fs::write(root.join("README.md"), "hi\n").unwrap();
        fs::write(root.join("node_modules/pkg/index.js"), "x\n").unwrap();
        fs::write(root.join(".zcodeignore"), "generated/\n*.tmp\n").unwrap();
        fs::write(root.join("debug.tmp"), "x\n").unwrap();

        let listed = list(&root, None, 1).unwrap();
        let names: Vec<&str> = listed["entries"]
            .as_array()
            .unwrap()
            .iter()
            .filter_map(|entry| entry["name"].as_str())
            .collect();
        assert!(names.contains(&"src"), "{names:?}");
        assert!(names.contains(&"README.md"), "{names:?}");
        assert!(!names.contains(&"node_modules"), "{names:?}");
        assert!(!names.contains(&"generated"), "{names:?}");
        assert!(!names.contains(&"debug.tmp"), "{names:?}");
        // Directories sort before files.
        assert_eq!(names[0], "src");

        let recursive = list(&root, None, 3).unwrap();
        assert!(recursive["entries"]
            .as_array()
            .unwrap()
            .iter()
            .any(|entry| entry["relativePath"] == "src/main.rs"));
        fs::remove_dir_all(root).ok();
    }

    #[test]
    fn read_and_write_stay_inside_the_workspace() {
        let root = temp_dir("readwrite");
        fs::create_dir_all(root.join("docs")).unwrap();
        fs::write(root.join("docs/a.txt"), "hello fs\n").unwrap();

        let text = read(&root, "docs/a.txt", None).unwrap();
        assert_eq!(text["content"], "hello fs\n");
        assert_eq!(text["relativePath"], "docs/a.txt");
        assert_eq!(text["isBinary"], false);

        let written = write(&root, "docs/b.txt", "line one\nline two\n").unwrap();
        assert_eq!(written["bytesWritten"], 18);
        assert_eq!(
            fs::read_to_string(root.join("docs/b.txt")).unwrap(),
            "line one\nline two\n"
        );

        assert!(write(&root, "../escape.txt", "x").is_err());
        assert!(write(&root, "/etc/passwd", "x").is_err());
        assert!(read(&root, "../outside", None).is_err());

        fs::write(root.join("blob.bin"), [0u8, 1, 2, 3]).unwrap();
        let binary = read(&root, "blob.bin", None).unwrap();
        assert_eq!(binary["isBinary"], true);
        assert_eq!(binary["content"], "");
        fs::remove_dir_all(root).ok();
    }

    #[cfg(unix)]
    #[test]
    fn write_refuses_symlinked_files_and_directories() {
        use std::os::unix::fs::symlink;
        let root = temp_dir("symlink");
        let outside = temp_dir("symlink-outside");
        fs::write(outside.join("secret.txt"), "secret\n").unwrap();
        symlink(outside.join("secret.txt"), root.join("link.txt")).unwrap();
        symlink(&outside, root.join("link-dir")).unwrap();

        assert!(write(&root, "link.txt", "overwrite").is_err());
        assert!(write(&root, "link-dir/new.txt", "x").is_err());
        assert!(read(&root, "link-dir/secret.txt", None).is_err());
        fs::remove_dir_all(root).ok();
        fs::remove_dir_all(outside).ok();
    }

    #[test]
    fn search_matches_file_names_and_contents_with_a_cap() {
        let root = temp_dir("search");
        fs::create_dir_all(root.join("src")).unwrap();
        fs::write(root.join("src/lib.rs"), "pub fn needle() {}\n").unwrap();
        fs::write(root.join("needle.txt"), "plain\n").unwrap();
        fs::write(root.join("other.txt"), "one\nNEEDLE here\n").unwrap();

        let by_name = search(&root, "needle", None, "file", 10, false).unwrap();
        assert_eq!(by_name["items"].as_array().unwrap().len(), 1);

        let by_content = search(&root, "needle", None, "content", 10, false).unwrap();
        let items = by_content["items"].as_array().unwrap();
        assert_eq!(items.len(), 2, "{items:?}");
        assert!(items.iter().any(|item| item["line"] == 1));

        let capped = search(&root, "needle", None, "content", 1, false).unwrap();
        assert_eq!(capped["items"].as_array().unwrap().len(), 1);
        assert_eq!(capped["truncated"], true);
        assert!(search(&root, " ", None, "content", 10, false).is_err());
        fs::remove_dir_all(root).ok();
    }

    #[test]
    fn resolve_accepts_absolute_paths_inside_the_root() {
        let root = temp_dir("absolute");
        let file = root.join("a.txt");
        fs::write(&file, "x").unwrap();
        let (_, resolved) = resolve_in_workspace(&root, file.to_str().unwrap()).unwrap();
        assert_eq!(resolved, fs::canonicalize(&file).unwrap());
        fs::remove_dir_all(root).ok();
    }

    #[test]
    fn bare_root_separator_addresses_the_workspace_root() {
        let root = temp_dir("root-sep");
        fs::write(root.join("README.md"), "# e2e workspace\n").unwrap();
        // The UI's default preview label is "/"; every spelling must resolve to the root.
        for input in ["", "/", "//", "\\", "\\\\"] {
            let (root_real, resolved) = resolve_in_workspace(&root, input).unwrap();
            assert_eq!(resolved, fs::canonicalize(&root).unwrap(), "input={input:?}");
            assert_eq!(root_real, fs::canonicalize(&root).unwrap());
        }
        let listed = list(&root, Some("/"), 1).unwrap();
        assert_eq!(listed["relativePath"], "");
        assert!(listed["entries"]
            .as_array()
            .unwrap()
            .iter()
            .any(|entry| entry["name"] == "README.md"));
        fs::remove_dir_all(root).ok();
    }

    #[test]
    fn reading_a_directory_is_reported_distinctly() {
        let root = temp_dir("read-dir");
        fs::create_dir_all(root.join("sub")).unwrap();
        // Root and nested directory reads must not surface as raw IO errors or "not-a-file".
        assert_eq!(read(&root, "", None).unwrap_err(), "fs.is-directory");
        assert_eq!(read(&root, "/", None).unwrap_err(), "fs.is-directory");
        assert_eq!(read(&root, "sub", None).unwrap_err(), "fs.is-directory");
        assert_eq!(write(&root, "", "x").unwrap_err(), "fs.is-directory");
        fs::remove_dir_all(root).ok();
    }

    #[test]
    fn traversal_is_rejected_for_every_separator_spelling() {
        let root = temp_dir("traversal");
        for input in ["../escape", "..", "sub/../../escape"] {
            assert!(
                resolve_in_workspace(&root, input).is_err(),
                "input={input:?} must be rejected"
            );
        }
        #[cfg(windows)]
        assert!(resolve_in_workspace(&root, r"..\escape").is_err());
        fs::remove_dir_all(root).ok();
    }

    #[cfg(windows)]
    #[test]
    fn windows_rooted_driveless_paths_stay_inside_the_workspace() {
        let root = temp_dir("win-rooted");
        fs::create_dir_all(root.join("docs")).unwrap();
        fs::write(root.join("docs/a.txt"), "hi\n").unwrap();
        // `\docs\a.txt` is rooted but has no drive; it must mean the workspace, not C:\docs.
        let (_, resolved) = resolve_in_workspace(&root, r"\docs\a.txt").unwrap();
        assert_eq!(resolved, fs::canonicalize(root.join("docs/a.txt")).unwrap());
        assert!(resolve_in_workspace(&root, r"\..\escape").is_err());
        fs::remove_dir_all(root).ok();
    }
}
