//! stdout event bus.
//!
//! Every event is one JSON-RPC notification line. Framing/ordering is owned here: callers pass
//! the topic and the event-specific params, and the bus adds `v`, `epoch` and a monotonic `seq`
//! that the Avalonia client uses to detect gaps after a reconnect.

use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

use serde_json::{json, Map, Value};
use tokio::sync::mpsc;
use zcode_core::event::EventSink;

pub struct EventBus {
    tx: mpsc::UnboundedSender<Value>,
    epoch: String,
    seq: AtomicU64,
    open: AtomicBool,
}

impl EventBus {
    pub fn new(tx: mpsc::UnboundedSender<Value>) -> Arc<Self> {
        let now = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_millis())
            .unwrap_or(0);
        Arc::new(Self {
            tx,
            epoch: format!("h-{}-{now}", std::process::id()),
            seq: AtomicU64::new(0),
            open: AtomicBool::new(true),
        })
    }

    pub fn epoch(&self) -> &str {
        &self.epoch
    }

    pub fn close(&self) {
        self.open.store(false, Ordering::SeqCst);
    }

    /// Emit a fully-formed event. `params` fields are merged into the envelope, so callers can
    /// put `topic`/`subscriptionId`/`payload` at the top level exactly as the contract documents.
    pub fn emit_value(&self, topic: &str, params: Value) {
        if !self.open.load(Ordering::Relaxed) {
            return;
        }
        let seq = self.seq.fetch_add(1, Ordering::Relaxed) + 1;
        let mut object = match params {
            Value::Object(map) => map,
            Value::Null => Map::new(),
            other => {
                let mut map = Map::new();
                map.insert("payload".into(), other);
                map
            }
        };
        object.insert("v".into(), json!(1));
        object.insert("epoch".into(), json!(self.epoch));
        object.insert("seq".into(), json!(seq));
        let frame = json!({
            "jsonrpc": "2.0",
            "method": topic,
            "params": Value::Object(object),
        });
        let _ = self.tx.send(frame);
    }
}

impl EventSink for EventBus {
    fn emit(&self, topic: &str, payload: Value) {
        self.emit_value(topic, payload);
    }

    fn is_open(&self) -> bool {
        self.open.load(Ordering::Relaxed)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn events_carry_monotonic_seq_and_epoch() {
        let (tx, mut rx) = mpsc::unbounded_channel();
        let bus = EventBus::new(tx);
        bus.emit("evt.agent.status", json!({"state": "cold"}));
        bus.emit("evt.session.frame", json!({"topic": "conversation/s1"}));

        let first = rx.try_recv().expect("first");
        let second = rx.try_recv().expect("second");
        assert_eq!(first["method"], "evt.agent.status");
        assert_eq!(first["params"]["seq"], 1);
        assert_eq!(first["params"]["v"], 1);
        assert_eq!(first["params"]["state"], "cold");
        assert!(first["params"]["epoch"].as_str().unwrap().starts_with("h-"));
        assert_eq!(second["params"]["seq"], 2);
        assert_eq!(second["params"]["topic"], "conversation/s1");
    }

    #[test]
    fn closed_bus_drops_events() {
        let (tx, mut rx) = mpsc::unbounded_channel();
        let bus = EventBus::new(tx);
        bus.close();
        assert!(!bus.is_open());
        bus.emit("evt.host.shutdown", json!({}));
        assert!(rx.try_recv().is_err());
    }

    #[test]
    fn scalar_payload_is_wrapped() {
        let (tx, mut rx) = mpsc::unbounded_channel();
        let bus = EventBus::new(tx);
        bus.emit("evt.fs.changed", json!("file.txt"));
        let event = rx.try_recv().unwrap();
        assert_eq!(event["params"]["payload"], "file.txt");
    }
}
