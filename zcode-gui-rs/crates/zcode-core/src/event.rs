//! Decoupling point between domain code and whatever transports events to a UI.
//!
//! Domain modules (`terminal`, `filewatch`, …) must not know about Tauri's `AppHandle` or the
//! hostd stdout writer. They emit through this trait; the shell provides the implementation:
//!
//! * `zcode-hostd` wraps a stdout event bus (Domain RPC `evt.*`),
//! * the Tauri compatibility shell wraps the legacy `zshim-frame` emitter,
//! * tests use [`NullSink`].

use serde_json::Value;
use std::sync::Arc;

/// Receives domain events.
///
/// `emit` carries Domain RPC v1 events (`evt.pty.data`, `evt.fs.changed`, …).
/// `emit_legacy` carries the pre-Domain-RPC renderer events (`onDynamicData`, …) so the Tauri
/// compatibility shell can keep its MessagePort frames without leaking them into domain code.
pub trait EventSink: Send + Sync {
    fn emit(&self, topic: &str, payload: Value);

    /// Legacy renderer event delivery. Default no-op: hostd has no MessagePort renderer.
    fn emit_legacy(&self, _channel: &str, _event: &str, _listener: u32, _payload: &Value) {}

    /// Whether the UI connection still accepts events. Hostd overrides this with its writer
    /// state so background watchers can stop early.
    fn is_open(&self) -> bool {
        true
    }
}

pub type SharedSink = Arc<dyn EventSink>;

/// Sink for unit tests and headless runs that do not need event delivery.
#[derive(Debug, Default, Clone, Copy)]
pub struct NullSink;

impl EventSink for NullSink {
    fn emit(&self, _topic: &str, _payload: Value) {}
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn null_sink_accepts_every_event() {
        let sink = NullSink;
        sink.emit("evt.pty.data", json!({"ptyId": "p1"}));
        sink.emit_legacy("terminal", "onDynamicData", 1, &json!("x"));
        assert!(sink.is_open());
    }

    #[test]
    fn shared_sink_is_object_safe() {
        let sink: SharedSink = Arc::new(NullSink);
        sink.emit("evt.agent.status", json!({"state": "cold"}));
    }
}
