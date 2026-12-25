//! End-to-end stdio contract test: spawn the real binary, speak NDJSON, verify stdout purity
//! and clean shutdown. No agent is started by these methods.

use std::io::{BufRead, BufReader, Write};
use std::process::{Command, Stdio};
use std::time::Duration;

use serde_json::{json, Value};

fn hostd_command(home: &std::path::Path, workspace: &std::path::Path) -> Command {
    let mut command = Command::new(env!("CARGO_BIN_EXE_zcode-hostd"));
    command
        .arg(format!("--home={}", home.display()))
        .arg(format!("--workspace={}", workspace.display()))
        .arg("--no-reaper")
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null());
    command
}

fn send(stdin: &mut impl Write, value: Value) {
    let mut line = serde_json::to_vec(&value).unwrap();
    line.push(b'\n');
    stdin.write_all(&line).unwrap();
    stdin.flush().unwrap();
}

fn read_until_id(stdout: &mut impl BufRead, id: &str) -> Value {
    loop {
        let value = read(stdout);
        if value["id"] == json!(id) {
            return value;
        }
    }
}

fn read(stdout: &mut impl BufRead) -> Value {
    let mut line = String::new();
    stdout.read_line(&mut line).unwrap();
    assert!(!line.trim().is_empty(), "hostd closed stdout unexpectedly");
    serde_json::from_str(line.trim()).unwrap_or_else(|error| panic!("bad frame {line:?}: {error}"))
}

#[test]
fn hello_ping_metrics_and_shutdown_over_stdio() {
    let home = tempfile::tempdir().unwrap();
    let workspace = tempfile::tempdir().unwrap();
    let mut child = hostd_command(home.path(), workspace.path())
        .spawn()
        .expect("spawn hostd");
    let mut stdin = child.stdin.take().unwrap();
    let mut stdout = BufReader::new(child.stdout.take().unwrap());

    send(
        &mut stdin,
        json!({"jsonrpc": "2.0", "id": "1", "method": "host.hello", "params": {}}),
    );
    let hello = read(&mut stdout);
    assert_eq!(hello["id"], "1");
    assert_eq!(hello["result"]["protocol"], "zcode.domain/1");
    assert_eq!(hello["result"]["agent"]["state"], "cold");
    assert_eq!(hello["result"]["agentMode"], "shared");
    assert!(hello["result"]["limits"]["maxFrameBytes"].as_u64().unwrap() > 0);

    send(
        &mut stdin,
        json!({"jsonrpc": "2.0", "id": "2", "method": "host.ping", "params": {}}),
    );
    let ping = read(&mut stdout);
    assert_eq!(ping["result"]["pong"], true);

    send(
        &mut stdin,
        json!({"jsonrpc": "2.0", "id": "3", "method": "host.metrics", "params": {}}),
    );
    let metrics = read(&mut stdout);
    assert_eq!(metrics["result"]["hostd"]["pid"], json!(child.id()));
    assert_eq!(metrics["result"]["agent"]["state"], "cold");
    assert!(metrics["result"]["hostd"]["rssMb"].as_u64().unwrap() > 0);

    // Unknown method and malformed frame: errors, but the process stays up.
    send(
        &mut stdin,
        json!({"jsonrpc": "2.0", "id": "4", "method": "nope.nope", "params": {}}),
    );
    let unknown = read(&mut stdout);
    assert_eq!(unknown["error"]["code"], -32601);

    stdin.write_all(b"{not json}\n").unwrap();
    stdin.flush().unwrap();
    let malformed = read(&mut stdout);
    assert_eq!(malformed["id"], Value::Null);
    assert_eq!(malformed["error"]["code"], -32700);

    send(
        &mut stdin,
        json!({"jsonrpc": "2.0", "id": "5", "method": "host.shutdown", "params": {}}),
    );
    let shutdown = read_until_id(&mut stdout, "5");
    assert_eq!(shutdown["result"]["ok"], true);

    drop(stdin);
    let status = wait_timeout(&mut child, Duration::from_secs(10)).expect("hostd exits");
    assert!(status.success(), "exit status: {status:?}");
}

#[test]
fn stdin_eof_exits_cleanly() {
    let home = tempfile::tempdir().unwrap();
    let workspace = tempfile::tempdir().unwrap();
    let mut child = hostd_command(home.path(), workspace.path())
        .spawn()
        .expect("spawn hostd");
    drop(child.stdin.take());
    let status = wait_timeout(&mut child, Duration::from_secs(10)).expect("hostd exits on EOF");
    assert!(status.success());
}

fn wait_timeout(
    child: &mut std::process::Child,
    timeout: Duration,
) -> Option<std::process::ExitStatus> {
    let deadline = std::time::Instant::now() + timeout;
    loop {
        if let Some(status) = child.try_wait().unwrap() {
            return Some(status);
        }
        if std::time::Instant::now() >= deadline {
            let _ = child.kill();
            return None;
        }
        std::thread::sleep(Duration::from_millis(20));
    }
}
