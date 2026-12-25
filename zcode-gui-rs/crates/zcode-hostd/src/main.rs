//! zcode-hostd — headless ZCode host speaking Domain RPC v1 over stdio.
//!
//! stdout carries NDJSON JSON-RPC frames only. Every log line goes to stderr.

#![recursion_limit = "512"]

mod config;
mod events;
mod host;
mod methods;
mod metrics;
mod server;
mod supervisor;
#[cfg(test)]
mod test_support;
mod telemetry;

use tokio::io::BufReader;

use crate::config::Config;
use crate::events::EventBus;
use crate::host::Host;

#[tokio::main]
async fn main() {
    let config = match Config::from_env_and_args(std::env::args().skip(1)) {
        Ok(config) => config,
        Err(error) => {
            eprintln!("[hostd] {error}");
            std::process::exit(2);
        }
    };

    eprintln!(
        "[hostd] start home={} workspace={} mode={} idle_ttl={}s reaper={}",
        config.home.display(),
        config.workspace.display(),
        config.mode.as_str(),
        config.idle_ttl.as_secs(),
        if config.disable_reaper { "off" } else { "on" },
    );

    // One hostd per profile. The Tauri shell uses gui-host.lock; hostd uses its own file so a
    // compatibility build and the Avalonia host cannot silently share the agent database.
    let _instance = match zcode_core::instance::acquire_named(&config.home, "hostd.lock") {
        Ok(guard) => guard,
        Err(error) => {
            eprintln!("[hostd] {error}");
            std::process::exit(3);
        }
    };

    let (out_tx, out_rx) = tokio::sync::mpsc::unbounded_channel();
    let bus = EventBus::new(out_tx.clone());
    let host = Host::new(config, bus);
    let stdin = BufReader::new(tokio::io::stdin());

    if let Err(error) = server::run(host, stdin, out_tx, out_rx).await {
        eprintln!("[hostd] fatal: {error}");
        std::process::exit(1);
    }
    eprintln!("[hostd] exit");
}
