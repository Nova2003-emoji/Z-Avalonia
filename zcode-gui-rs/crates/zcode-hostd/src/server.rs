//! stdio NDJSON server: one request per task, one writer, graceful EOF/shutdown.

use std::io;
use std::sync::Arc;
use std::time::Duration;

use serde_json::{json, Value};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::sync::mpsc;
use tokio::task::JoinSet;
use zcode_rpc::{encode_frame, parse_frame, Incoming, Response};

use crate::host::Host;

pub async fn run<R>(
    host: Arc<Host>,
    reader: R,
    out_tx: mpsc::UnboundedSender<Value>,
    mut out_rx: mpsc::UnboundedReceiver<Value>,
) -> io::Result<()>
where
    R: tokio::io::AsyncRead + Unpin,
{
    let trace = host.config.log_rpc;
    let writer_tx = out_tx.clone();
    let writer = tokio::spawn(async move {
        let mut stdout = tokio::io::BufWriter::new(tokio::io::stdout());
        while let Some(value) = out_rx.recv().await {
            if value.is_null() {
                break;
            }
            let bytes = match encode_frame(&value) {
                Ok(bytes) => bytes,
                Err(error) => {
                    eprintln!("[hostd] encode error: {error}");
                    continue;
                }
            };
            if stdout.write_all(&bytes).await.is_err() {
                break;
            }
            if stdout.flush().await.is_err() {
                break;
            }
        }
    });

    let (shutdown_tx, mut shutdown_rx) = tokio::sync::watch::channel(false);
    let mut tasks: JoinSet<()> = JoinSet::new();
    let mut lines = BufReader::new(reader).lines();

    loop {
        tokio::select! {
            _ = shutdown_rx.changed() => break,
            line = lines.next_line() => {
                let line = match line {
                    Ok(Some(line)) => line,
                    Ok(None) => break,
                    Err(error) => {
                        eprintln!("[hostd] stdin read error: {error}");
                        break;
                    }
                };
                if line.trim().is_empty() {
                    continue;
                }
                if trace {
                    eprintln!("[hostd] <- {}", truncate(&line));
                }
                match parse_frame(&line) {
                    Ok(Incoming::Request(request)) => {
                        if trace {
                            eprintln!("[hostd] rpc {} id={:?}", request.method, request.id);
                        }
                        let host = host.clone();
                        let tx = out_tx.clone();
                        let shutdown = shutdown_tx.clone();
                        tasks.spawn(async move {
                            let (result, stop) = host.dispatch(&request.method, request.params).await;
                            let response = match result {
                                Ok(value) => Response::success(request.id, value),
                                Err(error) => Response::failure(request.id, error),
                            };
                            let value = match serde_json::to_value(&response) {
                                Ok(value) => value,
                                Err(error) => {
                                    eprintln!("[hostd] response encode error: {error}");
                                    return;
                                }
                            };
                            let _ = tx.send(value);
                            if stop {
                                let _ = shutdown.send(true);
                            }
                        });
                    }
                    Ok(Incoming::Notification(notification)) => {
                        if trace {
                            eprintln!("[hostd] notification {}", notification.method);
                        }
                    }
                    Err(error) => {
                        let value = json!({
                            "jsonrpc": "2.0",
                            "id": null,
                            "error": error,
                        });
                        let _ = out_tx.send(value);
                    }
                }
            }
        }
    }

    // Give in-flight handlers a bounded window to finish and enqueue their responses. A stuck
    // agent call must not keep the process alive after the UI went away.
    let drain = async { while tasks.join_next().await.is_some() {} };
    if tokio::time::timeout(Duration::from_secs(3), drain)
        .await
        .is_err()
    {
        tasks.abort_all();
    }

    host.shutdown().await;
    // Sentinel: the bus sender is owned by `host` (and possibly its pump), so channel closure
    // alone would keep the writer task alive until every Arc<Host> is dropped.
    let _ = out_tx.send(Value::Null);
    drop(out_tx);
    drop(writer_tx);
    if tokio::time::timeout(Duration::from_secs(2), writer)
        .await
        .is_err()
    {
        eprintln!("[hostd] stdout writer did not finish in time");
    }
    Ok(())
}

fn truncate(line: &str) -> String {
    const LIMIT: usize = 400;
    if line.len() <= LIMIT {
        line.to_string()
    } else {
        format!("{}…", &line[..LIMIT])
    }
}
