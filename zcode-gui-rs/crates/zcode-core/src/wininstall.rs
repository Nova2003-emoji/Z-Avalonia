//! Windows official ZCode install discovery.
//!
//! The official desktop package does not ship a local server. Its window host resolves the
//! bundled agent as `<install>/resources/glm/zcode-agent.exe` (native) and falls back to
//! `<install>/resources/glm/zcode.cjs` (node bundle). This module finds that install without
//! relying on the Electron host:
//!   1. `ZCODE_INSTALL_DIR` (explicit, also usable on Linux for tests);
//!   2. registry Uninstall entries (HKCU/HKLM + WOW6432Node), `InstallLocation`/`DisplayIcon`;
//!   3. standard per-user/per-machine install directories;
//!   4. `ZCode.exe` on PATH;
//!   5. `%USERPROFILE%\.zcode\server\agents\glm` (agent-only fallback).
//!
//! `inspect_install_dir` is platform independent so the candidate logic is unit tested on Linux.
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AgentRuntime {
    /// `<resources>/glm/zcode-agent.exe` — run it directly with `app-server --stdio`.
    NativeExe,
    /// `<resources>/glm/zcode.cjs` — run through ZCode.exe with ELECTRON_RUN_AS_NODE=1
    /// (or a plain node.exe when no Electron binary is available).
    NodeBundle,
}

#[derive(Debug, Clone)]
pub struct WindowsInstall {
    pub app_dir: PathBuf,
    pub app_exe: Option<PathBuf>,
    pub agent: PathBuf,
    pub runtime: AgentRuntime,
    /// `<resources>/config/provider/zcode-builtin.json` (or a compatible location). The official
    /// host passes this via ZCODE_BUILTIN_PROVIDER_CONFIG_FILE; without it the node agent exits
    /// with "无法定位 CLI ZCode Built-in Provider Config".
    pub builtin_provider_config: Option<PathBuf>,
    /// Human-readable discovery source for startup logs.
    pub source: String,
}

impl WindowsInstall {
    pub fn describe(&self) -> String {
        format!(
            "{} ({}; source={}; agent={}; app={}; builtin={})",
            self.app_dir.display(),
            match self.runtime {
                AgentRuntime::NativeExe => "native",
                AgentRuntime::NodeBundle => "node-bundle",
            },
            self.source,
            self.agent.display(),
            self.app_exe
                .as_ref()
                .map(|p| p.display().to_string())
                .unwrap_or_else(|| "<none>".into()),
            self.builtin_provider_config
                .as_ref()
                .map(|p| p.display().to_string())
                .unwrap_or_else(|| "<none>".into()),
        )
    }
}

/// Inspect one installation directory. Accepts either the app root (`ZCode.exe` + `resources/`)
/// or the `resources` directory itself.
pub fn inspect_install_dir(dir: &Path, source: &str) -> Option<WindowsInstall> {
    let (app_dir, resources) = normalize_layout(dir)?;
    let app_exe = find_app_exe(&app_dir);
    let (agent, runtime) = find_agent(&resources)?;
    let builtin_provider_config = find_builtin_provider_config(&resources);
    Some(WindowsInstall {
        app_dir,
        app_exe,
        agent,
        runtime,
        builtin_provider_config,
        source: source.to_string(),
    })
}

fn find_builtin_provider_config(resources: &Path) -> Option<PathBuf> {
    for rel in [
        "config/provider/zcode-builtin.json",
        "glm/provider/zcode-builtin.json",
        "provider/zcode-builtin.json",
    ] {
        let p = resources.join(rel);
        if p.is_file() {
            return Some(p);
        }
    }
    // The official host resolves `resourcesPath/config/provider/zcode-builtin.json`; custom
    // portable layouts may put it elsewhere. Prefer a path containing config/provider.
    find_file_recursive(resources, "zcode-builtin.json", 5)
}

fn normalize_layout(dir: &Path) -> Option<(PathBuf, PathBuf)> {
    if !dir.is_dir() {
        return None;
    }
    // Explicitly pointed at `resources`.
    if dir
        .file_name()
        .and_then(|n| n.to_str())
        .map(|n| n.eq_ignore_ascii_case("resources"))
        == Some(true)
    {
        if let Some(parent) = dir.parent() {
            return Some((parent.to_path_buf(), dir.to_path_buf()));
        }
    }
    let resources = dir.join("resources");
    if resources.is_dir() {
        return Some((dir.to_path_buf(), resources));
    }
    // Explicitly pointed at `resources/glm`.
    if dir
        .file_name()
        .and_then(|n| n.to_str())
        .map(|n| n.eq_ignore_ascii_case("glm"))
        == Some(true)
    {
        if let Some(resources) = dir.parent() {
            let app_dir = resources
                .parent()
                .map(Path::to_path_buf)
                .unwrap_or_else(|| resources.to_path_buf());
            return Some((app_dir, resources.to_path_buf()));
        }
    }
    // Pointed at a directory that itself contains `glm/` (e.g. the `resources` directory).
    if dir.join("glm").is_dir() {
        let app_dir = dir
            .parent()
            .and_then(|p| p.parent())
            .map(Path::to_path_buf)
            .unwrap_or_else(|| dir.to_path_buf());
        return Some((app_dir, dir.to_path_buf()));
    }
    None
}

fn find_app_exe(app_dir: &Path) -> Option<PathBuf> {
    for name in ["ZCode.exe", "zcode.exe", "ZCode GUI.exe"] {
        let p = app_dir.join(name);
        if p.is_file() {
            return Some(p);
        }
    }
    None
}

fn find_agent(resources: &Path) -> Option<(PathBuf, AgentRuntime)> {
    // Exact layout used by the official packaged host (descriptor: bundledResourceDir="glm",
    // native entry "zcode-agent.exe", node bundle "zcode.cjs").
    let candidates: [(&str, AgentRuntime); 6] = [
        ("glm/zcode-agent.exe", AgentRuntime::NativeExe),
        ("glm/zcode.cjs", AgentRuntime::NodeBundle),
        ("glm/zcode-agent", AgentRuntime::NativeExe),
        ("agents/glm/zcode-agent.exe", AgentRuntime::NativeExe),
        (
            "bundled-agents/win32-x64/glm/zcode-agent.exe",
            AgentRuntime::NativeExe,
        ),
        (
            "bundled-agents/win32-x64/glm/zcode.cjs",
            AgentRuntime::NodeBundle,
        ),
    ];
    for (rel, runtime) in candidates {
        let p = resources.join(rel);
        if p.is_file() {
            return Some((p, runtime));
        }
    }
    // Custom/portable layouts: bounded search, prefer native exe and paths containing "glm".
    let found = find_file_recursive(resources, "zcode-agent.exe", 4)
        .or_else(|| find_file_recursive(resources, "zcode.cjs", 4));
    found.map(|p| {
        let runtime = if p
            .file_name()
            .and_then(|n| n.to_str())
            .map(|n| n.eq_ignore_ascii_case("zcode-agent.exe"))
            .unwrap_or(false)
        {
            AgentRuntime::NativeExe
        } else {
            AgentRuntime::NodeBundle
        };
        (p, runtime)
    })
}

fn find_file_recursive(root: &Path, name: &str, depth: usize) -> Option<PathBuf> {
    if depth == 0 {
        return None;
    }
    let Ok(entries) = std::fs::read_dir(root) else {
        return None;
    };
    let mut dirs = Vec::new();
    for entry in entries.flatten() {
        let path = entry.path();
        if path.is_file()
            && path
                .file_name()
                .and_then(|n| n.to_str())
                .map(|n| n.eq_ignore_ascii_case(name))
                .unwrap_or(false)
        {
            return Some(path);
        }
        if path.is_dir() {
            dirs.push(path);
        }
    }
    // Prefer a `glm` directory over arbitrary siblings.
    dirs.sort_by_key(|p| {
        !p.file_name()
            .and_then(|n| n.to_str())
            .map(|n| n.eq_ignore_ascii_case("glm"))
            .unwrap_or(false)
    });
    for dir in dirs {
        if let Some(p) = find_file_recursive(&dir, name, depth - 1) {
            return Some(p);
        }
    }
    None
}

fn push_candidate(
    out: &mut Vec<(PathBuf, String)>,
    seen: &mut std::collections::HashSet<PathBuf>,
    dir: Option<PathBuf>,
    source: &str,
) {
    let Some(dir) = dir else { return };
    let key = dir.to_string_lossy().to_ascii_lowercase();
    let key = PathBuf::from(key);
    if dir.is_dir() && seen.insert(key) {
        out.push((dir, source.to_string()));
    }
}

/// Discover the official Windows installation. Returns `None` when no usable install is found.
pub fn discover_windows_install(home: &Path) -> Option<WindowsInstall> {
    let mut candidates: Vec<(PathBuf, String)> = Vec::new();
    let mut seen = std::collections::HashSet::new();

    if let Some(dir) = std::env::var_os("ZCODE_INSTALL_DIR").filter(|v| !v.is_empty()) {
        push_candidate(
            &mut candidates,
            &mut seen,
            Some(PathBuf::from(dir)),
            "ZCODE_INSTALL_DIR",
        );
    }

    #[cfg(target_os = "windows")]
    {
        for (dir, source) in registry_install_dirs() {
            push_candidate(&mut candidates, &mut seen, Some(dir), &source);
        }
        for (dir, source) in default_install_dirs() {
            push_candidate(&mut candidates, &mut seen, Some(dir), &source);
        }
        for (dir, source) in path_install_dirs() {
            push_candidate(&mut candidates, &mut seen, Some(dir), &source);
        }
    }

    // Agent-only fallback: the host also checks ~/.zcode/server/agents/glm.
    for dir in [
        home.join(".zcode/server/agents/glm"),
        home.join(".zcode/agents/glm"),
    ] {
        push_candidate(&mut candidates, &mut seen, Some(dir), "user agent dir");
    }

    for (dir, source) in candidates {
        if let Some(install) = inspect_install_dir(&dir, &source) {
            return Some(install);
        }
    }
    None
}

#[cfg(target_os = "windows")]
fn default_install_dirs() -> Vec<(PathBuf, String)> {
    let mut out = Vec::new();
    let mut push = |key: &str, sub: &str, source: &str| {
        if let Some(base) = std::env::var_os(key).filter(|v| !v.is_empty()) {
            out.push((PathBuf::from(base).join(sub), source.to_string()));
        }
    };
    push(
        "LOCALAPPDATA",
        "Programs/ZCode",
        "LOCALAPPDATA/Programs/ZCode",
    );
    push(
        "LOCALAPPDATA",
        "Programs/zcode",
        "LOCALAPPDATA/Programs/zcode",
    );
    push("LOCALAPPDATA", "ZCode", "LOCALAPPDATA/ZCode");
    push("ProgramFiles", "ZCode", "ProgramFiles/ZCode");
    push("ProgramW6432", "ZCode", "ProgramW6432/ZCode");
    push("ProgramFiles(x86)", "ZCode", "ProgramFiles(x86)/ZCode");
    out
}

#[cfg(target_os = "windows")]
fn path_install_dirs() -> Vec<(PathBuf, String)> {
    let Some(path) = std::env::var_os("PATH") else {
        return Vec::new();
    };
    std::env::split_paths(&path)
        .filter(|p| p.join("ZCode.exe").is_file() || p.join("zcode.exe").is_file())
        .map(|p| (p, "PATH".to_string()))
        .collect()
}

#[cfg(target_os = "windows")]
fn registry_install_dirs() -> Vec<(PathBuf, String)> {
    use winreg::enums::{HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ};
    use winreg::RegKey;

    let mut out = Vec::new();
    let roots = [
        ("HKCU", RegKey::predef(HKEY_CURRENT_USER)),
        ("HKLM", RegKey::predef(HKEY_LOCAL_MACHINE)),
    ];
    let uninstall_paths = [
        r"Software\Microsoft\Windows\CurrentVersion\Uninstall",
        r"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
    ];
    for (root_name, root) in roots {
        for sub in uninstall_paths {
            let Ok(key) = root.open_subkey_with_flags(sub, KEY_READ) else {
                continue;
            };
            for name in key.enum_keys().flatten() {
                let Ok(entry) = key.open_subkey_with_flags(&name, KEY_READ) else {
                    continue;
                };
                let display: String = entry.get_value("DisplayName").unwrap_or_default();
                if !display.to_ascii_lowercase().contains("zcode") {
                    continue;
                }
                if let Ok(loc) = entry.get_value::<String, _>("InstallLocation") {
                    let loc = loc.trim();
                    if !loc.is_empty() {
                        out.push((
                            PathBuf::from(loc),
                            format!("{root_name} uninstall/{name}:InstallLocation"),
                        ));
                    }
                }
                if let Ok(icon) = entry.get_value::<String, _>("DisplayIcon") {
                    if let Some(dir) = dir_from_command(&icon) {
                        out.push((dir, format!("{root_name} uninstall/{name}:DisplayIcon")));
                    }
                }
                if let Ok(cmd) = entry.get_value::<String, _>("UninstallString") {
                    if let Some(dir) = dir_from_command(&cmd) {
                        out.push((dir, format!("{root_name} uninstall/{name}:UninstallString")));
                    }
                }
            }
        }
    }
    out
}

/// Extract an install directory from `"C:\...\ZCode.exe",0` or a quoted command line.
/// Parsing is separator-agnostic so it can be unit tested on Linux.
pub fn dir_from_command(raw: &str) -> Option<PathBuf> {
    let cleaned = raw.trim().trim_start_matches('"');
    let lower = cleaned.to_ascii_lowercase();
    let end = lower
        .find(".exe")
        .map(|pos| pos + 4)
        .or_else(|| cleaned.find(','))
        .unwrap_or(cleaned.len());
    let exe = &cleaned[..end];
    let sep = exe.rfind(['\\', '/'])?;
    let dir = &exe[..sep];
    if dir.is_empty() {
        None
    } else {
        Some(PathBuf::from(dir))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "zcode-wininstall-{tag}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn prefers_native_agent() {
        let root = temp_dir("native");
        std::fs::create_dir_all(root.join("resources/glm")).unwrap();
        std::fs::create_dir_all(root.join("resources/config/provider")).unwrap();
        std::fs::write(root.join("ZCode.exe"), b"").unwrap();
        std::fs::write(root.join("resources/glm/zcode-agent.exe"), b"").unwrap();
        std::fs::write(root.join("resources/glm/zcode.cjs"), b"").unwrap();
        std::fs::write(
            root.join("resources/config/provider/zcode-builtin.json"),
            b"{}",
        )
        .unwrap();
        let found = inspect_install_dir(&root, "test").expect("install");
        assert_eq!(found.runtime, AgentRuntime::NativeExe);
        assert_eq!(found.agent, root.join("resources/glm/zcode-agent.exe"));
        assert_eq!(
            found.app_exe.as_deref(),
            Some(root.join("ZCode.exe").as_path())
        );
        assert_eq!(
            found.builtin_provider_config.as_deref(),
            Some(
                root.join("resources/config/provider/zcode-builtin.json")
                    .as_path()
            )
        );
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn falls_back_to_node_bundle() {
        let root = temp_dir("node");
        std::fs::create_dir_all(root.join("resources/glm")).unwrap();
        std::fs::write(root.join("ZCode.exe"), b"").unwrap();
        std::fs::write(root.join("resources/glm/zcode.cjs"), b"").unwrap();
        let found = inspect_install_dir(&root, "test").expect("install");
        assert_eq!(found.runtime, AgentRuntime::NodeBundle);
        assert_eq!(found.agent, root.join("resources/glm/zcode.cjs"));
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn accepts_resources_dir_and_custom_layout() {
        let root = temp_dir("custom");
        std::fs::create_dir_all(root.join("resources/vendor/glm")).unwrap();
        std::fs::write(root.join("ZCode.exe"), b"").unwrap();
        std::fs::write(root.join("resources/vendor/glm/zcode-agent.exe"), b"").unwrap();
        let found = inspect_install_dir(&root.join("resources"), "test").expect("install");
        assert_eq!(found.runtime, AgentRuntime::NativeExe);
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn rejects_dir_without_agent() {
        let root = temp_dir("empty");
        std::fs::write(root.join("ZCode.exe"), b"").unwrap();
        assert!(inspect_install_dir(&root, "test").is_none());
        std::fs::remove_dir_all(root).ok();
    }

    #[test]
    fn parses_display_icon_command() {
        assert_eq!(
            dir_from_command(r#""C:\Program Files\ZCode\ZCode.exe",0"#),
            Some(PathBuf::from(r"C:\Program Files\ZCode"))
        );
        assert_eq!(
            dir_from_command(r"C:\Program Files\ZCode\ZCode.exe,0"),
            Some(PathBuf::from(r"C:\Program Files\ZCode"))
        );
    }

    #[test]
    fn accepts_glm_dir_directly() {
        let root = temp_dir("glmdir");
        std::fs::create_dir_all(root.join("resources/glm")).unwrap();
        std::fs::write(root.join("resources/glm/zcode-agent.exe"), b"").unwrap();
        let found = inspect_install_dir(&root.join("resources/glm"), "test").expect("install");
        assert_eq!(found.agent, root.join("resources/glm/zcode-agent.exe"));
        std::fs::remove_dir_all(root).ok();
    }
}
