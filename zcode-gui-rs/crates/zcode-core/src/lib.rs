//! Headless ZCode domain core.
//!
//! Every domain module lives here, physically, in `crates/zcode-core/src`. `zcode-hostd`
//! depends on this crate; there is exactly one copy of each module (no path-attribute shims).
//!
//! Everything in this crate is UI-agnostic: no `tauri`, no windows/webviews, no renderer frames.
//! Event delivery goes through [`event::EventSink`]; the [`remote`] manager is likewise driven by
//! that sink and plain callbacks instead of a concrete transport.

#![recursion_limit = "512"]

pub mod agent;
pub mod automation;
pub mod commitmsg;
pub mod crash;
pub mod credsec;
pub mod daemon;
pub mod diagnostics;
pub mod event;
pub mod files;
pub mod filewatch;
pub mod fsservice;
pub mod git;
pub mod hostdb;
pub mod hostsvc;
pub mod instance;
pub mod mcp;
pub mod memory;
pub mod oauth;
pub mod offpeak;
pub mod pathutil;
pub mod project_icons;
pub mod projectdata;
pub mod proto;
pub mod remote;
pub mod skills;
pub mod subagents;
pub mod systemopen;
pub mod taskgroups;
pub mod provider_models;
pub mod terminal;
pub mod usage_detail;
pub mod wininstall;
#[cfg(target_os = "windows")]
pub mod winjob;
pub mod worktree;
