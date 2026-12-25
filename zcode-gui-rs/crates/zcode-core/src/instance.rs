//! Per-profile single-instance guard for host-stdio mode.
//!
//! Two hosts sharing one `~/.zcode` profile would open the same agent DB concurrently. This uses
//! an exclusive lock file (Windows share_mode 0 / POSIX flock); the official desktop does not take
//! the lock, so this only protects multiple Tauri host instances. Concurrent official desktop +
//! Tauri still needs the real-machine SQLite/lock verification.

use std::fs::OpenOptions;
use std::io::Write;
use std::path::{Path, PathBuf};

pub struct InstanceGuard {
    _file: std::fs::File,
    pub path: PathBuf,
}

#[cfg(target_os = "windows")]
pub fn acquire(home: &Path) -> Result<InstanceGuard, String> {
    acquire_named(home, "gui-host.lock")
}

/// Named variant used by `zcode-hostd` (`hostd.lock`) so the Tauri shell and the Avalonia host
/// can each enforce their own single-instance rule without colliding on one file.
#[cfg(target_os = "windows")]
pub fn acquire_named(home: &Path, name: &str) -> Result<InstanceGuard, String> {
    use std::os::windows::fs::OpenOptionsExt;
    let path = home.join(".zcode").join(name);
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|e| format!("create {}: {e}", parent.display()))?;
    }
    match OpenOptions::new()
        .write(true)
        .create(true)
        .truncate(true)
        .share_mode(0)
        .open(&path)
    {
        Ok(mut file) => {
            let _ = writeln!(file, "pid={}", std::process::id());
            Ok(InstanceGuard { _file: file, path })
        }
        Err(e) if e.raw_os_error() == Some(32) => Err(format!(
            "another ZCode GUI host is already running (profile lock {})",
            path.display()
        )),
        Err(e) => Err(format!("acquire profile lock {}: {e}", path.display())),
    }
}

#[cfg(unix)]
pub fn acquire(home: &Path) -> Result<InstanceGuard, String> {
    acquire_named(home, "gui-host.lock")
}

#[cfg(unix)]
pub fn acquire_named(home: &Path, name: &str) -> Result<InstanceGuard, String> {
    use std::os::fd::AsRawFd;
    use std::os::unix::fs::OpenOptionsExt;
    let path = home.join(".zcode").join(name);
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|e| format!("create {}: {e}", parent.display()))?;
    }
    let mut file = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .mode(0o600)
        .open(&path)
        .map_err(|e| format!("acquire profile lock {}: {e}", path.display()))?;
    // flock is released automatically when the descriptor closes (including process exit).
    let rc = unsafe { libc::flock(file.as_raw_fd(), libc::LOCK_EX | libc::LOCK_NB) };
    if rc != 0 {
        let err = std::io::Error::last_os_error();
        if err.raw_os_error() == Some(libc::EWOULDBLOCK) {
            return Err(format!(
                "another ZCode GUI host is already running (profile lock {})",
                path.display()
            ));
        }
        return Err(format!("acquire profile lock {}: {err}", path.display()));
    }
    file.set_len(0)
        .and_then(|_| writeln!(file, "pid={}", std::process::id()))
        .map_err(|e| format!("write profile lock {}: {e}", path.display()))?;
    Ok(InstanceGuard { _file: file, path })
}

#[cfg(target_os = "windows")]
pub fn show_already_running() {
    use windows_sys::Win32::UI::WindowsAndMessaging::{MessageBoxW, MB_ICONINFORMATION, MB_OK};
    fn wide(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }
    let text = wide("ZCode GUI 已经在运行。\n\n同一个用户配置不能同时启动多个实例。");
    let caption = wide("ZCode GUI");
    unsafe {
        MessageBoxW(
            std::ptr::null_mut(),
            text.as_ptr(),
            caption.as_ptr(),
            MB_OK | MB_ICONINFORMATION,
        );
    }
}

#[cfg(unix)]
pub fn show_already_running() {
    eprintln!("[zcode-gui] ZCode GUI 已经在运行，同一个用户配置不能同时启动多个实例。");
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_home() -> PathBuf {
        let home = std::env::temp_dir().join(format!(
            "zcode-instance-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        std::fs::create_dir_all(&home).unwrap();
        home
    }

    #[test]
    fn named_locks_do_not_collide() {
        let home = temp_home();
        let _gui = acquire(&home).expect("gui lock");
        let _hostd = acquire_named(&home, "hostd.lock").expect("hostd lock");
        assert!(home.join(".zcode/hostd.lock").is_file());
    }

    #[test]
    fn second_acquire_reports_already_running() {
        let home = temp_home();
        let guard = acquire(&home).expect("first acquire");
        match acquire(&home) {
            Ok(_) => panic!("second acquire unexpectedly succeeded"),
            Err(error) => assert!(
                error.contains("already running"),
                "unexpected error: {error}"
            ),
        }
        drop(guard);
        let _ = std::fs::remove_dir_all(&home);
    }

    #[cfg(unix)]
    #[test]
    fn lock_is_released_when_the_guard_drops() {
        let home = temp_home();
        let guard = acquire(&home).expect("first acquire");
        drop(guard);
        let guard = acquire(&home).expect("acquire after release");
        drop(guard);
        let _ = std::fs::remove_dir_all(&home);
    }
}
