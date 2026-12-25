//! Cross-platform "open in editor / file manager" helpers (M6.4).
//!
//! Everything runs through `std::process::Command` with an argument vector — never a shell
//! string — and only after the path is proven absolute, existing and canonical. The editor is
//! chosen from a fixed allowlist of detected executables, so a caller cannot smuggle an arbitrary
//! program or a leading `-` option into the launch.

use serde_json::{json, Value as J};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};

/// One detected integration.
#[derive(Debug, Clone)]
pub struct Editor {
    pub id: &'static str,
    pub label: &'static str,
    pub program: PathBuf,
    pub kind: &'static str,
}

fn executable_names(id: &str) -> &'static [&'static str] {
    match id {
        "vscode" => {
            if cfg!(windows) {
                &["code.exe", "code.cmd"]
            } else {
                &["code"]
            }
        }
        "cursor" => {
            if cfg!(windows) {
                &["cursor.exe", "cursor.cmd"]
            } else {
                &["cursor"]
            }
        }
        "windsurf" => {
            if cfg!(windows) {
                &["windsurf.exe", "windsurf.cmd"]
            } else {
                &["windsurf"]
            }
        }
        _ => &[],
    }
}

fn which(names: &[&str]) -> Option<PathBuf> {
    let path = std::env::var_os("PATH")?;
    for dir in std::env::split_paths(&path) {
        for name in names {
            let candidate = dir.join(name);
            if candidate.is_file() {
                return Some(candidate);
            }
            #[cfg(windows)]
            {
                // `PATH` entries often omit the extension for cmd shims.
                for ext in ["exe", "cmd", "bat"] {
                    let candidate = dir.join(format!("{name}.{ext}"));
                    if candidate.is_file() {
                        return Some(candidate);
                    }
                }
            }
        }
    }
    None
}

/// Detected editors, stable order (VS Code first, then Cursor, then Windsurf).
pub fn editors() -> Vec<Editor> {
    let mut detected = Vec::new();
    for (id, label) in [
        ("vscode", "Visual Studio Code"),
        ("cursor", "Cursor"),
        ("windsurf", "Windsurf"),
    ] {
        if let Some(program) = which(executable_names(id)) {
            detected.push(Editor {
                id,
                label,
                program,
                kind: "editor",
            });
        }
    }
    detected
}

pub fn editors_json() -> J {
    let editors: Vec<J> = editors()
        .into_iter()
        .map(|editor| {
            json!({
                "id": editor.id,
                "label": editor.label,
                "kind": editor.kind,
                "available": true,
            })
        })
        .collect();
    json!({ "editors": editors, "platform": std::env::consts::OS })
}

/// Validate a user-supplied path: absolute, no control characters, must exist, and canonical.
pub fn validate_path(path: &str, expect_dir: Option<bool>) -> Result<PathBuf, String> {
    if path.chars().any(|c| c.is_control()) {
        return Err("system: path contains control characters".into());
    }
    let trimmed = path.trim();
    if trimmed.is_empty() {
        return Err("system: path is required".into());
    }
    if trimmed.chars().any(|c| c.is_control()) {
        return Err("system: path contains control characters".into());
    }
    let raw = Path::new(trimmed);
    if !raw.is_absolute() {
        return Err("system: path must be absolute".into());
    }
    if trimmed.contains("..") {
        return Err("system: path must not contain '..'".into());
    }
    let canonical = raw
        .canonicalize()
        .map_err(|error| format!("system: path does not exist: {error}"))?;
    if let Some(dir) = expect_dir {
        if dir && !canonical.is_dir() {
            return Err("system: path is not a directory".into());
        }
        if !dir && !canonical.is_file() {
            return Err("system: path is not a file".into());
        }
    }
    Ok(canonical)
}

fn program_command(program: &Path) -> Command {
    #[cfg(windows)]
    {
        let is_script = program
            .extension()
            .and_then(|value| value.to_str())
            .map(|value| value.eq_ignore_ascii_case("cmd") || value.eq_ignore_ascii_case("bat"))
            .unwrap_or(false);
        if is_script {
            use std::os::windows::process::CommandExt;
            const CREATE_NO_WINDOW: u32 = 0x0800_0000;
            let mut command = Command::new("cmd");
            command.arg("/C").arg(program).creation_flags(CREATE_NO_WINDOW);
            return command;
        }
    }
    Command::new(program)
}

fn spawn(mut command: Command) -> Result<(), String> {
    command
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    command
        .spawn()
        .map(|_| ())
        .map_err(|error| format!("system: launch failed: {error}"))
}

pub fn open_in_editor(editor_id: &str, path: &str) -> Result<J, String> {
    let id = editor_id.trim().to_ascii_lowercase();
    let target = validate_path(path, Some(false))?;
    let editor = editors()
        .into_iter()
        .find(|editor| editor.id == id)
        .ok_or_else(|| format!("system: editor '{editor_id}' is not installed"))?;
    let mut command = program_command(&editor.program);
    command.arg(&target);
    spawn(command)?;
    Ok(json!({
        "opened": true,
        "editor": editor.id,
        "path": target,
    }))
}

pub fn open_in_file_manager(path: &str) -> Result<J, String> {
    let target = validate_path(path, None)?;
    #[cfg(target_os = "windows")]
    let command = {
        let mut command = Command::new("explorer");
        command.arg(&target);
        command
    };
    #[cfg(target_os = "macos")]
    let command = {
        let mut command = Command::new("open");
        command.arg(&target);
        command
    };
    #[cfg(all(unix, not(target_os = "macos")))]
    let command = {
        let program = which(&["xdg-open"])
            .or_else(|| which(&["gio"]))
            .ok_or_else(|| "system: no file manager launcher (xdg-open/gio) available".to_string())?;
        let mut command = program_command(&program);
        if program.file_name().and_then(|value| value.to_str()) == Some("gio") {
            command.arg("open");
        }
        command.arg(&target);
        command
    };
    spawn(command)?;
    Ok(json!({
        "opened": true,
        "path": target,
        "kind": "file-manager",
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        let now = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|duration| duration.as_millis())
            .unwrap_or(0);
        let dir = std::env::temp_dir().join(format!(
            "zcode-systemopen-{tag}-{}-{}",
            std::process::id(),
            now
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn editors_json_is_stable_and_aot_safe() {
        let value = editors_json();
        assert!(value["editors"].is_array());
        assert_eq!(value["platform"], std::env::consts::OS);
        for editor in value["editors"].as_array().unwrap() {
            assert!(editor["id"].is_string());
            assert!(editor["label"].is_string());
            assert_eq!(editor["available"], true);
        }
    }

    #[test]
    fn validates_absolute_existing_paths_only() {
        let dir = temp_dir("path");
        let file = dir.join("note.txt");
        std::fs::write(&file, "x").unwrap();
        assert!(validate_path(file.to_str().unwrap(), Some(false)).is_ok());
        assert!(validate_path(dir.to_str().unwrap(), Some(true)).is_ok());
        assert!(validate_path("relative/file.txt", None).is_err());
        assert!(validate_path("../escape", None).is_err());
        assert!(validate_path(&format!("{}\n", file.display()), None).is_err());
        assert!(validate_path(dir.join("missing.txt").to_str().unwrap(), None).is_err());
        assert!(validate_path(file.to_str().unwrap(), Some(true)).is_err());
        std::fs::remove_dir_all(&dir).ok();
    }

    #[test]
    fn unknown_editor_is_rejected_before_spawn() {
        let dir = temp_dir("editor");
        let file = dir.join("note.txt");
        std::fs::write(&file, "x").unwrap();
        assert!(open_in_editor("not-an-editor", file.to_str().unwrap()).is_err());
        assert!(open_in_editor("vscode", "relative.txt").is_err());
        std::fs::remove_dir_all(&dir).ok();
    }
}
