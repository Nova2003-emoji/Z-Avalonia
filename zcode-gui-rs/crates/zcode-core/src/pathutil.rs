//! Platform-aware path helpers shared by the host, agent and renderer-facing modules.
//!
//! The choice of variables and fallbacks is made at compile time with `#[cfg]`; the actual
//! paths are read at runtime. That keeps `USERPROFILE`-isolated runs (tests, GUI smoke,
//! alternate profiles) working while removing per-module copies of the same logic.

use std::ffi::OsString;
use std::path::{Path, PathBuf};

/// Home directory for the current platform.
///
/// Windows prefers `USERPROFILE`: Git Bash may set `HOME` to an MSYS path such as
/// `/c/Users/x`, which native Windows APIs cannot use. Unix prefers `HOME`.
pub fn home_dir() -> PathBuf {
    home_from(|key| std::env::var_os(key).filter(|value| !value.is_empty()))
        .unwrap_or_else(|| PathBuf::from("."))
}

fn home_from(mut get: impl FnMut(&str) -> Option<OsString>) -> Option<PathBuf> {
    #[cfg(windows)]
    {
        if let Some(home) = get("USERPROFILE") {
            return Some(PathBuf::from(home));
        }
        if let (Some(drive), Some(path)) = (get("HOMEDRIVE"), get("HOMEPATH")) {
            let mut home = PathBuf::from(drive);
            home.push(path);
            return Some(home);
        }
        get("HOME").map(PathBuf::from)
    }
    #[cfg(not(windows))]
    {
        if let Some(home) = get("HOME") {
            return Some(PathBuf::from(home));
        }
        if let (Some(drive), Some(path)) = (get("HOMEDRIVE"), get("HOMEPATH")) {
            let mut home = PathBuf::from(drive);
            home.push(path);
            return Some(home);
        }
        None
    }
}

/// The ZCode profile directory (`$ZCODE_HOME`, defaulting to `<home>/.zcode`).
///
/// Shared by every M7.0b local sidecar (`project-icons.json`, `exports/`, …) so the Rust host and
/// the Avalonia shell resolve the exact same folder. `home` is the profile home passed to
/// `zcode-hostd` (`--home`), which is the user's home directory in production.
pub fn zcode_home(home: &Path) -> PathBuf {
    std::env::var_os("ZCODE_HOME")
        .filter(|value| !value.is_empty())
        .map(PathBuf::from)
        .unwrap_or_else(|| home.join(".zcode"))
}

/// Per-user state directory for GUI-only state (never `~/.zcode`).
///
/// Windows uses `%APPDATA%`, macOS `~/Library/Application Support`, Linux
/// `$XDG_STATE_HOME` (or `~/.local/state`). `ZCODE_GUI_STATE_DIR` overrides all of them.
pub fn state_dir() -> Option<PathBuf> {
    if let Some(dir) = std::env::var_os("ZCODE_GUI_STATE_DIR").filter(|value| !value.is_empty()) {
        return Some(PathBuf::from(dir));
    }
    #[cfg(windows)]
    {
        std::env::var_os("APPDATA")
            .filter(|value| !value.is_empty())
            .map(|dir| PathBuf::from(dir).join("zcode-gui"))
    }
    #[cfg(target_os = "macos")]
    {
        std::env::var_os("HOME")
            .filter(|value| !value.is_empty())
            .map(|home| PathBuf::from(home).join("Library/Application Support/zcode-gui"))
    }
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        if let Some(state) = std::env::var_os("XDG_STATE_HOME").filter(|value| !value.is_empty()) {
            return Some(PathBuf::from(state).join("zcode-gui"));
        }
        std::env::var_os("HOME")
            .filter(|value| !value.is_empty())
            .map(|home| PathBuf::from(home).join(".local/state/zcode-gui"))
    }
}

/// True when `value` is unambiguously Windows-shaped: drive-qualified (`C:\...`, `C:/...`) or
/// carrying a UNC / verbatim prefix (`\\server\share`, `\\?\...`).
///
/// Only used on non-Windows platforms, where a backslash is an ordinary filename character and
/// must not be treated as a separator for arbitrary input. A leading `//` is deliberately not
/// matched: it is also a valid Unix path root, so folding `//data/ws\evil` would be wrong.
#[cfg(not(windows))]
fn has_windows_path_prefix(value: &str) -> bool {
    if value.starts_with("\\\\") {
        return true;
    }
    let bytes = value.as_bytes();
    bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && bytes[1] == b':'
        && (bytes[2] == b'\\' || bytes[2] == b'/')
}

/// Fold Windows separators to `/` for inputs that are known to use them.
///
/// On Windows every `\` is a separator. Elsewhere `\` is a legal filename character, so only
/// Windows-shaped input (a drive letter or UNC/verbatim prefix) is folded: a Unix path such as
/// `/data/ws\evil` must keep its backslash or containment checks and round-trips break.
#[cfg(windows)]
fn fold_windows_separators(value: &str) -> String {
    value.replace('\\', "/")
}

#[cfg(not(windows))]
fn fold_windows_separators(value: &str) -> String {
    if has_windows_path_prefix(value) {
        value.replace('\\', "/")
    } else {
        value.to_string()
    }
}

/// Render a path for the renderer as a forward-slash string.
///
/// `fs::canonicalize` on Windows returns an extended-length path (`\\?\C:\...`, or
/// `\\?\UNC\server\share`), which would otherwise be serialized as `//?/C:/...`. The verbatim
/// form breaks string comparisons against paths that never went through `canonicalize`, so
/// strip it for ordinary drive and UNC locations. Device-namespace prefixes
/// (`\\?\GLOBALROOT\...`, `\\?\Volume{...}`) keep their marker so they are never mistaken for
/// root-relative paths.
pub fn normalize(path: &Path) -> String {
    let text = fold_windows_separators(&path.to_string_lossy());
    if let Some(rest) = text.strip_prefix("//?/") {
        // The verbatim UNC marker is case-insensitive; otherwise `//?/unc/server/share` would
        // slip past the `//` network check as a relative-looking string.
        if rest
            .get(..4)
            .is_some_and(|marker| marker.eq_ignore_ascii_case("UNC/"))
        {
            return format!("//{}", &rest[4..]);
        }
        // `//?/C:/...` is an ordinary drive path: drop the verbatim marker.
        let bytes = rest.as_bytes();
        if bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' {
            return rest.to_string();
        }
        // `//?/GLOBALROOT/...` and `//?/Volume{...}` address the device namespace. Keep the
        // marker so callers cannot mistake the remainder for a root-relative path.
    }
    text
}

/// Canonicalize when possible, but never return a Windows verbatim path.
pub fn real_or(path: &Path) -> PathBuf {
    match std::fs::canonicalize(path) {
        Ok(real) => match real.to_string_lossy().strip_prefix(r"\\?\") {
            Some(rest) => match rest.strip_prefix(r"UNC\") {
                Some(share) => PathBuf::from(format!(r"\\{share}")),
                None => PathBuf::from(rest),
            },
            None => real,
        },
        Err(_) => path.to_path_buf(),
    }
}

/// Compare two paths after separator/trailing-slash normalization (case-insensitive on Windows).
pub fn same_path(left: &Path, right: &Path) -> bool {
    fn comparable(path: &Path) -> String {
        let mut text = normalize(path);
        while text.len() > 1 && text.ends_with('/') {
            text.pop();
        }
        #[cfg(windows)]
        {
            text = text.to_lowercase();
        }
        text
    }
    comparable(left) == comparable(right)
}

/// True when `workspace` is `root` or lives under it.
///
/// Windows renderers may send paths with either separator and differ in drive-letter case, so
/// Windows-shaped strings are normalized on every platform. On Unix a backslash is an ordinary
/// filename character, so `/data/ws\evil` is *not* considered to live under `/data/ws`.
pub fn path_within(workspace: &str, root: &str) -> bool {
    fn canonical(value: &str) -> String {
        let mut text = fold_windows_separators(value);
        while text.len() > 1 && text.ends_with('/') {
            text.pop();
        }
        #[cfg(windows)]
        text.make_ascii_lowercase();
        text
    }
    let workspace = canonical(workspace);
    let root = canonical(root);
    if root == "/" {
        return workspace.starts_with('/');
    }
    workspace == root || workspace.starts_with(&format!("{root}/"))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;

    fn env_map(pairs: &[(&str, &str)]) -> HashMap<String, OsString> {
        pairs
            .iter()
            .map(|(key, value)| ((*key).to_string(), OsString::from(value)))
            .collect()
    }

    #[cfg(windows)]
    #[test]
    fn home_prefers_userprofile_on_windows() {
        let env = env_map(&[
            ("USERPROFILE", r"C:\Users\alice"),
            ("HOME", "/c/Users/alice"),
        ]);
        assert_eq!(
            home_from(|key| env.get(key).cloned()),
            Some(PathBuf::from(r"C:\Users\alice"))
        );
    }

    #[cfg(windows)]
    #[test]
    fn home_falls_back_to_homedrive() {
        let env = env_map(&[("HOMEDRIVE", "D:"), ("HOMEPATH", r"\Users\alice")]);
        assert_eq!(
            home_from(|key| env.get(key).cloned()),
            Some(PathBuf::from(r"D:\Users\alice"))
        );
    }

    #[cfg(not(windows))]
    #[test]
    fn home_prefers_home_on_unix() {
        let env = env_map(&[("HOME", "/home/alice"), ("USERPROFILE", r"C:\Users\alice")]);
        assert_eq!(
            home_from(|key| env.get(key).cloned()),
            Some(PathBuf::from("/home/alice"))
        );
    }

    #[test]
    fn normalize_strips_windows_verbatim_prefix() {
        assert_eq!(
            normalize(Path::new(r"\\?\C:\work\skill.md")),
            "C:/work/skill.md"
        );
        assert_eq!(
            normalize(Path::new(r"\\?\UNC\server\share\skill.md")),
            "//server/share/skill.md"
        );
        assert_eq!(normalize(Path::new("/data/repo")), "/data/repo");
    }

    #[test]
    fn normalize_handles_mixed_case_unc_and_keeps_device_marker() {
        // The verbatim UNC marker is case-insensitive, including mixed-separator spellings that
        // std parses as `UNC("?", ...)` instead of `VerbatimUNC`.
        assert_eq!(
            normalize(Path::new(r"\\?\unc\server\share\skill.md")),
            "//server/share/skill.md"
        );
        assert_eq!(
            normalize(Path::new("//?/unc/server/share/skill.md")),
            "//server/share/skill.md"
        );
        // Device namespaces keep the marker instead of collapsing into a relative-looking path.
        for device in [
            r"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy1",
            "//?/GLOBALROOT/Device/HarddiskVolumeShadowCopy1",
            r"\\?\Volume{0a1b2c3d-0000-0000-0000-000000000000}\",
        ] {
            let normalized = normalize(Path::new(device));
            assert!(
                normalized.starts_with("//?/"),
                "device marker dropped: {device} -> {normalized}"
            );
        }
    }

    #[test]
    fn same_path_ignores_trailing_separators() {
        assert!(same_path(Path::new("/w/proj/"), Path::new("/w/proj")));
        assert!(!same_path(Path::new("/w/proj"), Path::new("/w/proj2")));
        #[cfg(windows)]
        assert!(same_path(Path::new(r"d:\w\proj"), Path::new(r"D:\w\proj")));
    }

    #[test]
    fn path_within_handles_separators() {
        assert!(path_within("/w/proj/sub", "/w/proj"));
        assert!(path_within("/w/proj/", "/w/proj"));
        assert!(!path_within("/w/proj2", "/w/proj"));
        assert!(path_within("D:\\repo\\proj\\sub", "D:\\repo\\proj"));
        #[cfg(windows)]
        assert!(path_within("d:/repo/proj/sub", "D:\\repo\\proj"));
    }

    #[cfg(not(windows))]
    #[test]
    fn unix_backslash_is_a_filename_character_not_a_separator() {
        // A directory literally named `ws\evil` is a sibling of `ws`, not a child.
        assert!(!path_within(r"/data/ws\evil", "/data/ws"));
        assert!(!path_within(r"/data/ws", r"/data/ws\evil"));
        assert!(!same_path(
            Path::new(r"/data/ws\evil"),
            Path::new("/data/ws")
        ));
        // normalize must round-trip the real Unix name instead of rewriting it.
        assert_eq!(normalize(Path::new(r"/data/ws\evil")), r"/data/ws\evil");
        // `//` is also a legal Unix root, so it is not treated as a Windows UNC prefix.
        assert!(!path_within(r"//data/ws\evil", r"//data/ws"));
        assert_eq!(normalize(Path::new(r"//data/ws\evil")), r"//data/ws\evil");
        // Windows-shaped strings are still folded on Unix, matching renderer payloads.
        assert_eq!(normalize(Path::new(r"D:\repo\proj")), "D:/repo/proj");
    }
}
