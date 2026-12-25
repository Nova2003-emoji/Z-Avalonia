//! Host-mode local terminal backed by a real PTY (`portable-pty`).
//!
//! Implements the official `ITerminalService` surface: create/write/resize/dispose,
//! `listTerminalIdsUnderPath` and the `onDynamicData`/`onDynamicExit` listeners. Output is
//! buffered until a renderer listener attaches so the first shell prompt is not lost.

use portable_pty::{native_pty_system, CommandBuilder, MasterPty, PtySize};
use crate::event::SharedSink;
use serde_json::{json, Value as J};
use std::collections::{BTreeSet, HashMap};
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

const MAX_PENDING_CHARS: usize = 64 * 1024;

struct Session {
    writer: Arc<Mutex<Box<dyn Write + Send>>>,
    master: Arc<Mutex<Box<dyn MasterPty + Send>>>,
    child: Arc<Mutex<Box<dyn portable_pty::Child + Send + Sync>>>,
    cwd: PathBuf,
    pending: Vec<String>,
    /// Monotonic chunk counter carried by `evt.pty.data` so a client can detect gaps.
    seq: u64,
}

struct Inner {
    next_id: u64,
    sessions: HashMap<String, Session>,
    /// (event, terminal id) -> renderer listener ids.
    listeners: HashMap<(String, String), BTreeSet<u32>>,
}

pub struct Manager {
    sink: SharedSink,
    inner: Mutex<Inner>,
}

impl Drop for Manager {
    fn drop(&mut self) {
        let mut inner = self.inner.lock().unwrap();
        for (_, session) in inner.sessions.drain() {
            if let Ok(mut child) = session.child.lock() {
                let _ = child.kill();
            }
        }
    }
}

impl Manager {
    pub fn new(sink: SharedSink) -> Self {
        Self {
            sink,
            inner: Mutex::new(Inner {
                next_id: 0,
                sessions: HashMap::new(),
                listeners: HashMap::new(),
            }),
        }
    }

    fn emit(&self, event: &str, id: &str, value: &J) {
        let renderers: Vec<u32> = self
            .inner
            .lock()
            .unwrap()
            .listeners
            .get(&(event.to_string(), id.to_string()))
            .map(|ids| ids.iter().copied().collect())
            .unwrap_or_default();
        for renderer_id in renderers {
            self.sink.emit_legacy("terminal", event, renderer_id, value);
        }
        // Hostd has no MessagePort renderer: emit the domain event even when no legacy listener
        // is attached, otherwise a PTY created by the Avalonia client would stay silent.
        let (topic, payload) = match event {
            "onDynamicData" => {
                // `value` is the decoded UTF-8 chunk; `chunkSeq` mirrors the per-PTY counter
                // (the envelope already owns top-level `seq`).
                let seq = self
                    .inner
                    .lock()
                    .unwrap()
                    .sessions
                    .get(id)
                    .map(|session| session.seq)
                    .unwrap_or(0);
                (
                    zcode_rpc::events::PTY_DATA,
                    json!({"ptyId": id, "chunkSeq": seq, "data": value}),
                )
            }
            "onDynamicExit" => (
                zcode_rpc::events::PTY_EXIT,
                json!({"ptyId": id, "code": value.as_i64()}),
            ),
            _ => return,
        };
        self.sink.emit(topic, payload);
    }

    /// Register a renderer listener; replays buffered output for `onDynamicData`.
    pub fn listen(&self, event: &str, id: &str, renderer_id: u32) {
        let pending = {
            let mut inner = self.inner.lock().unwrap();
            inner
                .listeners
                .entry((event.to_string(), id.to_string()))
                .or_default()
                .insert(renderer_id);
            if event == "onDynamicData" {
                inner
                    .sessions
                    .get_mut(id)
                    .map(|session| std::mem::take(&mut session.pending))
                    .unwrap_or_default()
            } else {
                Vec::new()
            }
        };
        for chunk in pending {
            self.emit(event, id, &json!(chunk));
        }
    }

    /// Drop this renderer's subscriptions. Sessions stay alive because the renderer rotates
    /// MessagePorts during startup; explicit `terminal.dispose` (or app exit) reclaims PTYs.
    pub fn stop_for_renderer(&self, renderer_id: u32) {
        let mut inner = self.inner.lock().unwrap();
        for listeners in inner.listeners.values_mut() {
            listeners.remove(&renderer_id);
        }
        inner.listeners.retain(|_, ids| !ids.is_empty());
    }

    pub fn create(
        self: &Arc<Self>,
        cols: u16,
        rows: u16,
        cwd: Option<&str>,
        default_cwd: &str,
    ) -> Result<J, String> {
        let size = PtySize {
            rows: rows.clamp(1, 500),
            cols: cols.clamp(1, 500),
            pixel_width: 0,
            pixel_height: 0,
        };
        let pair = native_pty_system()
            .openpty(size)
            .map_err(|error| format!("openpty: {error}"))?;
        let shell = resolve_shell()?;
        let mut command = CommandBuilder::new(&shell);
        for (key, value) in std::env::vars() {
            if key == "TERM" || key == "COLORTERM" || key == "TERM_PROGRAM" {
                continue;
            }
            command.env(key, value);
        }
        command.env("TERM", "xterm-256color");
        command.env("COLORTERM", "truecolor");
        command.env("TERM_PROGRAM", "zcode");
        let cwd = cwd
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .unwrap_or(default_cwd);
        if Path::new(cwd).is_dir() {
            command.cwd(cwd);
        }
        let child = pair
            .slave
            .spawn_command(command)
            .map_err(|error| format!("spawn {shell}: {error}"))?;
        drop(pair.slave);
        let writer = pair
            .master
            .take_writer()
            .map_err(|error| format!("pty writer: {error}"))?;
        let mut reader = pair
            .master
            .try_clone_reader()
            .map_err(|error| format!("pty reader: {error}"))?;

        let id = {
            let mut inner = self.inner.lock().unwrap();
            let id = inner.next_id.to_string();
            inner.next_id += 1;
            id
        };
        let child = Arc::new(Mutex::new(child));
        let session = Session {
            writer: Arc::new(Mutex::new(writer)),
            master: Arc::new(Mutex::new(pair.master)),
            child: child.clone(),
            cwd: PathBuf::from(cwd),
            pending: Vec::new(),
            seq: 0,
        };
        self.inner
            .lock()
            .unwrap()
            .sessions
            .insert(id.clone(), session);

        // Output reader: decode UTF-8 incrementally so multibyte characters split across reads
        // are not corrupted.
        let manager = self.clone();
        let read_id = id.clone();
        std::thread::spawn(move || {
            let mut pending_bytes: Vec<u8> = Vec::new();
            let mut buffer = [0u8; 8192];
            loop {
                let read = match reader.read(&mut buffer) {
                    Ok(0) => break,
                    Ok(read) => read,
                    Err(_) => break,
                };
                pending_bytes.extend_from_slice(&buffer[..read]);
                let text = decode_utf8_prefix(&mut pending_bytes);
                if !text.is_empty() {
                    manager.push_output(&read_id, text);
                }
            }
            if !pending_bytes.is_empty() {
                manager.push_output(
                    &read_id,
                    String::from_utf8_lossy(&pending_bytes).into_owned(),
                );
            }
        });

        // Exit watcher: poll `try_wait` so dispose can still take the child lock.
        let manager = self.clone();
        let wait_id = id.clone();
        std::thread::spawn(move || loop {
            let status = match child.lock() {
                Ok(mut child) => child.try_wait(),
                Err(_) => return,
            };
            match status {
                Ok(Some(status)) => {
                    let code = status.exit_code() as i64;
                    manager.emit("onDynamicExit", &wait_id, &json!(code));
                    if let Ok(mut inner) = manager.inner.lock() {
                        if let Some(session) = inner.sessions.remove(&wait_id) {
                            if let Ok(mut child) = session.child.lock() {
                                let _ = child.kill();
                            }
                        }
                    }
                    return;
                }
                Ok(None) => std::thread::sleep(std::time::Duration::from_millis(120)),
                Err(_) => return,
            }
        });

        Ok(json!({
            "id": id,
            "shell": shell,
            "fontFamily": "ui-monospace, SFMono-Regular, Menlo, Consolas, monospace",
            "fontFamilySource": "fallback",
            "fontSize": 13,
        }))
    }

    fn push_output(&self, id: &str, text: String) {
        {
            let mut inner = self.inner.lock().unwrap();
            if let Some(session) = inner.sessions.get_mut(id) {
                session.seq += 1;
                let total: usize = session.pending.iter().map(String::len).sum();
                if total < MAX_PENDING_CHARS {
                    session.pending.push(text.clone());
                }
            }
        }
        // Always emit: a domain-sink consumer (hostd `evt.pty.data`) must see live output even
        // though it never registers a legacy MessagePort listener. `emit` is a no-op for the
        // legacy channel when no renderer is attached.
        self.emit("onDynamicData", id, &json!(text));
    }

    pub fn write(&self, id: &str, data: &str) -> Result<J, String> {
        let writer = {
            let inner = self.inner.lock().unwrap();
            inner
                .sessions
                .get(id)
                .map(|session| session.writer.clone())
                .ok_or_else(|| format!("terminal not found: {id}"))?
        };
        let mut writer = writer.lock().map_err(|_| "terminal writer poisoned")?;
        writer
            .write_all(data.as_bytes())
            .and_then(|_| writer.flush())
            .map_err(|error| format!("terminal write: {error}"))?;
        Ok(J::Null)
    }

    pub fn resize(&self, id: &str, cols: u16, rows: u16) -> Result<J, String> {
        let master = {
            let inner = self.inner.lock().unwrap();
            inner
                .sessions
                .get(id)
                .map(|session| session.master.clone())
                .ok_or_else(|| format!("terminal not found: {id}"))?
        };
        let master = master.lock().map_err(|_| "terminal master poisoned")?;
        master
            .resize(PtySize {
                rows: rows.clamp(1, 500),
                cols: cols.clamp(1, 500),
                pixel_width: 0,
                pixel_height: 0,
            })
            .map_err(|error| format!("terminal resize: {error}"))?;
        Ok(J::Null)
    }

    pub fn dispose(&self, id: &str) -> Result<J, String> {
        let session = self.inner.lock().unwrap().sessions.remove(id);
        if let Some(session) = session {
            if let Ok(mut child) = session.child.lock() {
                let _ = child.kill();
            }
        }
        Ok(J::Null)
    }

    /// Close every PTY (host shutdown). Killing the child before dropping the master is what
    /// guarantees zero orphan shells: the reader/wait threads then observe EOF/exit and stop.
    pub fn close_all(&self) {
        let sessions = {
            let mut inner = self.inner.lock().unwrap();
            inner.listeners.clear();
            std::mem::take(&mut inner.sessions)
        };
        for (_, session) in sessions {
            if let Ok(mut child) = session.child.lock() {
                let _ = child.kill();
            }
        }
    }

    /// Live terminal ids (tests/diagnostics).
    pub fn ids(&self) -> Vec<String> {
        let inner = self.inner.lock().unwrap();
        let mut ids: Vec<String> = inner.sessions.keys().cloned().collect();
        ids.sort();
        ids
    }

    pub fn list_under(&self, path: &str) -> J {
        let target = crate::pathutil::normalize(&crate::pathutil::real_or(Path::new(path)));
        let inner = self.inner.lock().unwrap();
        J::Array(
            inner
                .sessions
                .iter()
                .filter(|(_, session)| {
                    let cwd = crate::pathutil::normalize(&crate::pathutil::real_or(&session.cwd));
                    crate::pathutil::path_within(&cwd, &target)
                })
                .map(|(id, _)| json!(id))
                .collect(),
        )
    }
}

/// Decode the longest valid UTF-8 prefix, keeping an incomplete trailing sequence for the next
/// read (invalid bytes become U+FFFD and are dropped).
fn decode_utf8_prefix(buffer: &mut Vec<u8>) -> String {
    let mut out = String::new();
    loop {
        match std::str::from_utf8(buffer) {
            Ok(text) => {
                out.push_str(text);
                buffer.clear();
                return out;
            }
            Err(error) => {
                let valid = error.valid_up_to();
                if valid > 0 {
                    out.push_str(std::str::from_utf8(&buffer[..valid]).unwrap_or_default());
                    buffer.drain(..valid);
                    continue;
                }
                match error.error_len() {
                    Some(len) => {
                        out.push('\u{FFFD}');
                        buffer.drain(..len.min(buffer.len()));
                    }
                    None => return out,
                }
            }
        }
    }
}

#[cfg(target_os = "windows")]
fn resolve_shell() -> Result<String, String> {
    if let Some(shell) = find_in_path("pwsh.exe") {
        return Ok(shell);
    }
    if let Some(shell) = find_in_path("powershell.exe") {
        return Ok(shell);
    }
    if let Ok(shell) = std::env::var("COMSPEC") {
        if Path::new(&shell).is_file() {
            return Ok(shell);
        }
    }
    Ok("cmd.exe".into())
}

#[cfg(target_os = "windows")]
fn find_in_path(name: &str) -> Option<String> {
    let path = std::env::var_os("PATH")?;
    std::env::split_paths(&path)
        .map(|dir| dir.join(name))
        .find(|candidate| candidate.is_file())
        .map(|candidate| candidate.to_string_lossy().to_string())
}

#[cfg(not(target_os = "windows"))]
fn resolve_shell() -> Result<String, String> {
    fn executable(path: &str) -> bool {
        use std::os::unix::fs::PermissionsExt;
        std::fs::metadata(path)
            .map(|meta| meta.is_file() && meta.permissions().mode() & 0o111 != 0)
            .unwrap_or(false)
    }
    let env_shell = std::env::var("SHELL").ok();
    for candidate in [
        env_shell.as_deref(),
        Some("/bin/zsh"),
        Some("/bin/bash"),
        Some("/bin/sh"),
    ]
    .into_iter()
    .flatten()
    {
        if executable(candidate) {
            return Ok(candidate.to_string());
        }
    }
    Err("no usable shell found for terminal".into())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn utf8_prefix_keeps_incomplete_sequences() {
        let mut buffer = Vec::new();
        buffer.extend_from_slice("hi 你".as_bytes());
        buffer.truncate(buffer.len() - 1);
        assert_eq!(decode_utf8_prefix(&mut buffer), "hi ");
        assert_eq!(buffer.len(), 2);
        buffer.push("你".as_bytes()[2]);
        assert_eq!(decode_utf8_prefix(&mut buffer), "你");
    }
}
