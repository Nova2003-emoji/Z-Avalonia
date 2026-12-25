//! Test-only Host factory with an in-memory agent.

use std::path::PathBuf;
use std::sync::Arc;

use serde_json::Value;
use tokio::sync::mpsc;

use crate::config::Config;
use crate::events::EventBus;
use crate::host::Host;
use crate::supervisor::tests::MockFactory;

pub fn test_host(home: PathBuf, workspace: PathBuf) -> (Arc<Host>, Arc<MockFactory>) {
    let (host, factory, _rx) = test_host_with_bus(home, workspace);
    (host, factory)
}

/// Same as [`test_host`] but keeps the event bus receiver so tests can assert `evt.*` frames.
pub fn test_host_with_bus(
    home: PathBuf,
    workspace: PathBuf,
) -> (Arc<Host>, Arc<MockFactory>, mpsc::UnboundedReceiver<Value>) {
    let (tx, rx) = tokio::sync::mpsc::unbounded_channel();
    let bus = EventBus::new(tx);
    let factory = MockFactory::new();
    let config = Config {
        home,
        workspace,
        disable_reaper: true,
        disable_automation: true,
        idle_ttl: std::time::Duration::from_secs(600),
        ..Config::default()
    };
    let host = Host::with_factory(config, bus, factory.clone());
    (host, factory, rx)
}
