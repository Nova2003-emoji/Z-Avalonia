//! Hostd process configuration (CLI + environment).

use std::path::PathBuf;
use std::time::Duration;

use crate::supervisor::AgentMode;

#[derive(Debug, Clone)]
pub struct Config {
    pub home: PathBuf,
    pub workspace: PathBuf,
    pub mode: AgentMode,
    pub idle_ttl: Duration,
    /// Grace period for one agent's graceful stdin shutdown before the process tree is killed.
    pub grace: Duration,
    pub disable_reaper: bool,
    /// Disable the automation scheduler tick (tests, offline profiles).
    pub disable_automation: bool,
    pub log_rpc: bool,
}

impl Default for Config {
    fn default() -> Self {
        Self {
            home: zcode_core::pathutil::home_dir(),
            workspace: std::env::current_dir().unwrap_or_else(|_| PathBuf::from(".")),
            mode: AgentMode::Shared,
            idle_ttl: Duration::from_secs(600),
            grace: Duration::from_millis(1800),
            disable_reaper: false,
            disable_automation: false,
            log_rpc: false,
        }
    }
}

impl Config {
    pub fn from_env_and_args(args: impl IntoIterator<Item = String>) -> Result<Self, String> {
        let mut config = Config::default();

        if let Ok(value) = std::env::var("ZCODE_HOSTD_HOME") {
            if !value.trim().is_empty() {
                config.home = PathBuf::from(value);
            }
        }
        if let Ok(value) = std::env::var("ZCODE_HOST_WORKSPACE") {
            if !value.trim().is_empty() {
                config.workspace = PathBuf::from(value);
            }
        }
        if let Ok(value) = std::env::var("ZCODE_HOSTD_AGENT_MODE") {
            config.mode = AgentMode::parse(&value)
                .ok_or_else(|| format!("invalid ZCODE_HOSTD_AGENT_MODE: {value}"))?;
        }
        if let Ok(value) = std::env::var("ZCODE_HOSTD_IDLE_TTL_SECS") {
            let secs: u64 = value
                .parse()
                .map_err(|_| format!("invalid ZCODE_HOSTD_IDLE_TTL_SECS: {value}"))?;
            config.idle_ttl = Duration::from_secs(secs);
        }
        if let Ok(value) = std::env::var("ZCODE_HOSTD_TRACE") {
            config.log_rpc = matches!(value.as_str(), "1" | "true" | "yes");
        }
        if let Ok(value) = std::env::var("ZCODE_HOSTD_DISABLE_AUTOMATION") {
            config.disable_automation = matches!(value.as_str(), "1" | "true" | "yes");
        }

        for arg in args {
            let (key, value) = match arg.split_once('=') {
                Some((key, value)) => (key, Some(value.to_string())),
                None => (arg.as_str(), None),
            };
            match key {
                "--home" => {
                    config.home = PathBuf::from(required(key, value)?);
                }
                "--workspace" => {
                    config.workspace = PathBuf::from(required(key, value)?);
                }
                "--agent-mode" => {
                    let value = required(key, value)?;
                    config.mode = AgentMode::parse(&value)
                        .ok_or_else(|| format!("invalid --agent-mode: {value}"))?;
                }
                "--idle-ttl" => {
                    let secs: u64 = required(key, value)?.parse().map_err(|_| {
                        "--idle-ttl expects seconds (or 0 to disable idle reaping)".to_string()
                    })?;
                    config.idle_ttl = Duration::from_secs(secs);
                }
                "--grace-ms" => {
                    let ms: u64 = required(key, value)?
                        .parse()
                        .map_err(|_| "--grace-ms expects milliseconds".to_string())?;
                    config.grace = Duration::from_millis(ms);
                }
                "--no-reaper" => config.disable_reaper = true,
                "--no-automation" => config.disable_automation = true,
                "--trace" => config.log_rpc = true,
                "--version" | "-V" => {
                    println!("zcode-hostd {}", env!("CARGO_PKG_VERSION"));
                    std::process::exit(0);
                }
                "--help" | "-h" => {
                    println!(
                        "zcode-hostd {}\n\
                         stdio NDJSON JSON-RPC host for ZCode.\n\n\
                         Options:\n\
                           --home=<path>          profile home (default: $HOME)\n\
                           --workspace=<path>     default workspace (default: cwd)\n\
                           --agent-mode=shared|per-workspace\n\
                           --idle-ttl=<seconds>   idle agent TTL (0 disables reaping)\n\
                           --grace-ms=<ms>        agent shutdown grace\n\
                           --no-reaper            disable the background idle reaper\n\
                           --no-automation        disable the automation scheduler\n\
                           --trace                log RPC frames to stderr",
                        env!("CARGO_PKG_VERSION")
                    );
                    std::process::exit(0);
                }
                other => return Err(format!("unknown argument: {other}")),
            }
        }

        if config.idle_ttl.is_zero() {
            config.disable_reaper = true;
        }
        Ok(config)
    }
}

fn required(key: &str, value: Option<String>) -> Result<String, String> {
    value.ok_or_else(|| format!("{key} requires a value ({key}=...)"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_flags_and_modes() {
        let config = Config::from_env_and_args(vec![
            "--home=/tmp/zc-home".into(),
            "--workspace=/tmp/zc-ws".into(),
            "--agent-mode=per-workspace".into(),
            "--idle-ttl=30".into(),
            "--grace-ms=10".into(),
            "--trace".into(),
        ])
        .unwrap();
        assert_eq!(config.home, PathBuf::from("/tmp/zc-home"));
        assert_eq!(config.workspace, PathBuf::from("/tmp/zc-ws"));
        assert_eq!(config.mode, AgentMode::PerWorkspace);
        assert_eq!(config.idle_ttl, Duration::from_secs(30));
        assert_eq!(config.grace, Duration::from_millis(10));
        assert!(config.log_rpc);
    }

    #[test]
    fn rejects_bad_values() {
        assert!(Config::from_env_and_args(vec!["--agent-mode=pool".into()]).is_err());
        assert!(Config::from_env_and_args(vec!["--idle-ttl=soon".into()]).is_err());
        assert!(Config::from_env_and_args(vec!["--unknown".into()]).is_err());
    }

    #[test]
    fn zero_ttl_disables_reaping() {
        let config = Config::from_env_and_args(vec!["--idle-ttl=0".into()]).unwrap();
        assert!(config.disable_reaper);
    }
}
