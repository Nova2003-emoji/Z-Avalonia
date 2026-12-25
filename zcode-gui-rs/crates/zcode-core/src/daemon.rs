//! Rust daemon client — direct binary SocketProtocol over WS (tokio-tungstenite).
//! Ports the semantics validated in zcode-shim.js: one WS message == one 13-byte frame
//! (finding #13), request args array-wrapped for the daemon ProxyChannel apply (#14),
//! EventListen args raw (#24), listen settle on 201 OR first 204 (#25), and the v4
//! hello/clientHello bootstrap bound to the shim clientId (#16/#22).
use crate::proto::*;
use futures_util::{SinkExt, StreamExt};
use serde_json::Value as J;
use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::Arc;
use std::time::Duration;
use tokio::sync::{mpsc, oneshot, Mutex};
use tokio_tungstenite::tungstenite::Message as WsMessage;

#[derive(Debug, Clone)]
pub struct DaemonError {
    pub message: String,
    /// RPC error code from the daemon. Kept for diagnostics; `Display` shows only `message`.
    #[allow(dead_code)]
    pub code: Option<String>,
}

impl std::fmt::Display for DaemonError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}", self.message)
    }
}

impl std::error::Error for DaemonError {}

type Pending = Mutex<HashMap<u32, oneshot::Sender<Result<Value, DaemonError>>>>;
type EventSinks = Mutex<HashMap<u32, mpsc::UnboundedSender<Value>>>;

pub struct Inner {
    tx: mpsc::UnboundedSender<Vec<u8>>,
    next_id: AtomicU32,
    pending: Pending,
    events: EventSinks,
    initialized: AtomicBool,
    /// Set when the WS read ends, the writer fails, or the last `DaemonHandle` is dropped; the
    /// host uses it to reconnect.
    closed: tokio::sync::watch::Sender<bool>,
    pub client_id: String,
    hello: Mutex<Option<J>>,
    init: Mutex<Option<J>>,
}

/// Owns the reader/writer task handles for one connection.
///
/// The tasks themselves only hold `Arc<Inner>`, so they can never observe the last handle going
/// away; keeping the `JoinHandle`s here (shared by `DaemonHandle::clone`) makes the *last* clone
/// abort them. This must not live in `Inner`: `Inner` is kept alive by the very tasks we want to
/// stop, so `Drop for Inner` would never run.
struct Tasks {
    reader: tokio::task::JoinHandle<()>,
    writer: tokio::task::JoinHandle<()>,
    /// A clone of `Inner::closed`, used to notify `closed_receiver()` waiters when the tasks are
    /// aborted before they can set the flag themselves.
    closed: tokio::sync::watch::Sender<bool>,
}

impl Drop for Tasks {
    fn drop(&mut self) {
        let _ = self.closed.send(true);
        self.reader.abort();
        self.writer.abort();
    }
}

#[derive(Clone)]
pub struct DaemonHandle {
    inner: Arc<Inner>,
    /// Teardown guard shared between clones; aborts the reader/writer tasks (and thereby closes
    /// the WS socket) when the last `DaemonHandle` is dropped.
    _tasks: Arc<Tasks>,
}

impl DaemonHandle {
    pub fn client_id(&self) -> &str {
        &self.inner.client_id
    }

    /// Watch channel that turns `true` once the underlying WS connection is gone.
    pub fn closed_receiver(&self) -> tokio::sync::watch::Receiver<bool> {
        self.inner.closed.subscribe()
    }

    /// Sends one frame to the daemon WS.
    fn send_frame(&self, frame: Vec<u8>) -> Result<(), DaemonError> {
        self.inner.tx.send(frame).map_err(|_| DaemonError {
            message: "daemon connection closed".into(),
            code: None,
        })
    }

    async fn wait_init(&self) {
        for _ in 0..500 {
            if self.inner.initialized.load(Ordering::SeqCst) {
                return;
            }
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    }

    pub async fn request(
        &self,
        channel: &str,
        method: &str,
        arg: Value,
    ) -> Result<Value, DaemonError> {
        self.request_with(arg, channel, method).await
    }

    async fn request_with(
        &self,
        arg: Value,
        channel: &str,
        method: &str,
    ) -> Result<Value, DaemonError> {
        self.wait_init().await;
        let id = self.inner.next_id.fetch_add(1, Ordering::SeqCst);
        let (tx, rx) = oneshot::channel();
        self.inner.pending.lock().await.insert(id, tx);
        let frame = encode_request(id, channel, method, &arg);
        if let Err(e) = self.send_frame(frame) {
            self.inner.pending.lock().await.remove(&id);
            return Err(e);
        }
        match tokio::time::timeout(Duration::from_secs(60), rx).await {
            Ok(Ok(res)) => res,
            // The pending sender vanished without answering: the connection (and with it the
            // pending map) is gone. Report that instead of a misleading 60s timeout.
            Ok(Err(_)) => {
                self.inner.pending.lock().await.remove(&id);
                Err(DaemonError {
                    message: "daemon connection closed".into(),
                    code: None,
                })
            }
            Err(_) => {
                self.inner.pending.lock().await.remove(&id);
                Err(DaemonError {
                    message: format!("daemon timeout: {channel}.{method}"),
                    code: None,
                })
            }
        }
    }

    /// EventListen(102): raw arg; first 204 or 201 settles; further 204s go to the returned receiver.
    pub async fn listen(
        &self,
        channel: &str,
        event: &str,
        arg: Value,
    ) -> Result<(u32, mpsc::UnboundedReceiver<Value>), DaemonError> {
        self.wait_init().await;
        let id = self.inner.next_id.fetch_add(1, Ordering::SeqCst);
        let (tx, rx) = oneshot::channel();
        self.inner.pending.lock().await.insert(id, tx);
        let (ev_tx, ev_rx) = mpsc::unbounded_channel();
        self.inner.events.lock().await.insert(id, ev_tx);
        let frame = encode_listen(id, channel, event, &arg);
        if let Err(e) = self.send_frame(frame) {
            self.inner.pending.lock().await.remove(&id);
            self.inner.events.lock().await.remove(&id);
            return Err(e);
        }
        match tokio::time::timeout(Duration::from_secs(60), rx).await {
            Ok(Ok(Ok(_))) => Ok((id, ev_rx)),
            Ok(Ok(Err(e))) => {
                self.inner.events.lock().await.remove(&id);
                Err(e)
            }
            // The pending sender vanished without answering: the connection is gone.
            Ok(Err(_)) => {
                self.inner.pending.lock().await.remove(&id);
                self.inner.events.lock().await.remove(&id);
                Err(DaemonError {
                    message: "daemon connection closed".into(),
                    code: None,
                })
            }
            Err(_) => {
                self.inner.pending.lock().await.remove(&id);
                self.inner.events.lock().await.remove(&id);
                Err(DaemonError {
                    message: format!("daemon listen timeout: {channel}.{event}"),
                    code: None,
                })
            }
        }
    }

    pub async fn dispose_listen(&self, id: u32) {
        self.inner.events.lock().await.remove(&id);
        let _ = self.send_frame(encode_dispose(id));
    }

    /// v4 handshake: hello + clientHello bound to this clientId (mimics the shim bootstrap).
    pub async fn bootstrap_hello(&self) -> Result<(), DaemonError> {
        let hello = self
            .request("zcode-agent", "helloConversationV4", Value::Undefined)
            .await?;
        let hello_json = value_to_json(&hello);
        println!(
            "[zcode-gui] hello ok — protocolVersion {} clientMode {}",
            hello_json
                .get("protocolVersion")
                .and_then(|v| v.as_u64())
                .unwrap_or(0),
            hello_json
                .get("clientMode")
                .and_then(|v| v.as_str())
                .unwrap_or("?")
        );
        *self.inner.hello.lock().await = Some(hello_json);
        let client_hello = json_to_value(&serde_json::json!({
            "kind": "clientHello",
            "protocolVersion": 3,
            "clientId": self.inner.client_id,
            "clientKind": "web",
            "appVersion": "3.19.0-shim",
        }));
        let init = self
            .request("zcode-agent", "initializeConversationV4", client_hello)
            .await?;
        *self.inner.init.lock().await = Some(value_to_json(&init));
        println!("[zcode-gui] clientHello accepted — v4 unlocked");
        Ok(())
    }

    pub async fn hello_json(&self) -> Option<J> {
        self.inner.hello.lock().await.clone()
    }

    pub async fn init_json(&self) -> Option<J> {
        self.inner.init.lock().await.clone()
    }
}

/// Fails every in-flight request with [`DaemonError`] so callers do not sit out the 60s timeout
/// once the connection is gone. Idempotent: draining an empty map is a no-op, and the `remove`
/// that `request_with`/`listen` run on their own exit paths is harmless afterwards.
async fn fail_pending(inner: &Inner, message: &str) {
    let pending: Vec<_> = inner
        .pending
        .lock()
        .await
        .drain()
        .map(|(_, tx)| tx)
        .collect();
    for tx in pending {
        let _ = tx.send(Err(DaemonError {
            message: message.to_string(),
            code: None,
        }));
    }
}

/// Connect to the daemon ([ws_url] must include ?token=) and spawn reader/writer tasks.
pub async fn connect(
    ws_url: &str,
    headers: &[(String, String)],
    client_id: String,
) -> Result<DaemonHandle, String> {
    use tokio_tungstenite::tungstenite::client::IntoClientRequest;
    let mut req = ws_url
        .into_client_request()
        .map_err(|e| format!("bad ws url: {e}"))?;
    use tokio_tungstenite::tungstenite::http::header::{HeaderName, HeaderValue};
    for (k, v) in headers {
        if let (Ok(name), Ok(val)) = (k.parse::<HeaderName>(), v.parse::<HeaderValue>()) {
            req.headers_mut().insert(name, val);
        }
    }
    let (ws, _resp) = tokio_tungstenite::connect_async(req)
        .await
        .map_err(|e| format!("ws connect: {e}"))?;
    let (mut sink, mut stream) = ws.split();
    let (tx, mut rx) = mpsc::unbounded_channel::<Vec<u8>>();
    let (closed, _) = tokio::sync::watch::channel(false);
    let closed_for_tasks = closed.clone();
    let inner = Arc::new(Inner {
        tx,
        next_id: AtomicU32::new(1),
        pending: Mutex::new(HashMap::new()),
        events: Mutex::new(HashMap::new()),
        initialized: AtomicBool::new(false),
        closed,
        client_id,
        hello: Mutex::new(None),
        init: Mutex::new(None),
    });
    // writer: WS messages are exactly one frame each
    let inner_w = inner.clone();
    let writer = tokio::spawn(async move {
        while let Some(frame) = rx.recv().await {
            if sink.send(WsMessage::Binary(frame.into())).await.is_err() {
                break;
            }
        }
        let _ = inner_w.closed.send(true);
        // A broken socket usually surfaces here first; fail anything in flight so callers do not
        // wait out the 60s timeout.
        fail_pending(&inner_w, "daemon connection closed").await;
    });
    // reader: demux by id (settle pending / fan out 204 to event sinks)
    let inner_r = inner.clone();
    let reader = tokio::spawn(async move {
        while let Some(msg) = stream.next().await {
            let Ok(WsMessage::Binary(bytes)) = msg else {
                continue;
            };
            let Ok((_frame, values)) = decode_frame(&bytes) else {
                eprintln!("[zcode-gui] daemon frame decode error ({}B)", bytes.len());
                continue;
            };
            // the RPC message type/id live in the payload's first value array ([type,id,...]);
            // the 13-byte transport header byte0 is always 1 (Regular) — finding #13
            let Some(Value::Array(parts)) = values.first() else {
                continue;
            };
            let rpc_type = match parts.first() {
                Some(Value::Int(i)) => *i as u8,
                _ => continue,
            };
            let rpc_id = match parts.get(1) {
                Some(Value::Int(i)) => *i,
                _ => 0,
            };
            let payload = values.get(1).cloned().unwrap_or(Value::Undefined);
            match rpc_type {
                MSG_INITIALIZE => {
                    inner_r.initialized.store(true, Ordering::SeqCst);
                }
                MSG_PROMISE_SUCCESS => {
                    if let Some(tx) = inner_r.pending.lock().await.remove(&rpc_id) {
                        let _ = tx.send(Ok(payload));
                    }
                }
                MSG_PROMISE_ERROR | MSG_PROMISE_ERROR_OBJ => {
                    let json = value_to_json(&payload);
                    let err = DaemonError {
                        message: json
                            .get("message")
                            .and_then(|m| m.as_str())
                            .unwrap_or("daemon error")
                            .to_string(),
                        code: json
                            .get("code")
                            .and_then(|c| c.as_str())
                            .map(|s| s.to_string()),
                    };
                    if let Some(tx) = inner_r.pending.lock().await.remove(&rpc_id) {
                        let _ = tx.send(Err(err));
                    }
                }
                MSG_EVENT_FIRE => {
                    // first 204 may double as the subscribe ack (finding #25), then fan out
                    if let Some(tx) = inner_r.pending.lock().await.remove(&rpc_id) {
                        let _ = tx.send(Ok(payload.clone()));
                    }
                    if let Some(ev) = inner_r.events.lock().await.get(&rpc_id) {
                        let _ = ev.send(payload);
                    }
                }
                other => {
                    eprintln!("[zcode-gui] daemon unexpected rpc type {other} id {rpc_id}");
                }
            }
        }
        eprintln!("[zcode-gui] daemon WS read ended");
        let _ = inner_r.closed.send(true);
        fail_pending(&inner_r, "daemon connection closed").await;
    });
    Ok(DaemonHandle {
        inner,
        _tasks: Arc::new(Tasks {
            reader,
            writer,
            closed: closed_for_tasks,
        }),
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use futures_util::StreamExt;
    use tokio_tungstenite::tungstenite::Message as WsMessage;

    fn test_inner() -> Inner {
        let (tx, _rx) = mpsc::unbounded_channel::<Vec<u8>>();
        let (closed, _) = tokio::sync::watch::channel(false);
        Inner {
            tx,
            next_id: AtomicU32::new(1),
            pending: Mutex::new(HashMap::new()),
            events: Mutex::new(HashMap::new()),
            initialized: AtomicBool::new(true),
            closed,
            client_id: "test-client".into(),
            hello: Mutex::new(None),
            init: Mutex::new(None),
        }
    }

    /// A dead connection must fail every in-flight request, not leave it to the 60s timeout.
    #[tokio::test]
    async fn fail_pending_errors_every_in_flight_request() {
        let inner = test_inner();
        let (tx1, rx1) = oneshot::channel();
        let (tx2, rx2) = oneshot::channel();
        {
            let mut pending = inner.pending.lock().await;
            pending.insert(1, tx1);
            pending.insert(2, tx2);
        }

        fail_pending(&inner, "daemon connection closed").await;

        for rx in [rx1, rx2] {
            let err = rx
                .await
                .expect("pending sender must answer")
                .expect_err("in-flight request must fail");
            assert_eq!(err.message, "daemon connection closed");
        }
        assert!(inner.pending.lock().await.is_empty());

        // Both the reader and the writer exit path call this; a second drain must be a no-op.
        fail_pending(&inner, "daemon connection closed").await;
        assert!(inner.pending.lock().await.is_empty());
    }

    /// Dropping the last `DaemonHandle` must abort the reader/writer tasks and close the socket.
    /// Without the teardown both tasks keep `Arc<Inner>` (and the writer's `rx.recv()`, since
    /// `Inner` owns the sender) alive forever, leaking one connection per failed bootstrap.
    #[tokio::test]
    async fn dropping_handle_aborts_tasks_and_closes_socket() {
        let listener = tokio::net::TcpListener::bind(("127.0.0.1", 0))
            .await
            .expect("bind loopback");
        let port = listener.local_addr().expect("loopback addr").port();
        let (peer_closed_tx, peer_closed_rx) = oneshot::channel::<()>();
        tokio::spawn(async move {
            let Ok((stream, _)) = listener.accept().await else {
                return;
            };
            let Ok(mut ws) = tokio_tungstenite::accept_async(stream).await else {
                return;
            };
            // Run until the client side goes away (clean close, EOF or transport error).
            while let Some(Ok(msg)) = ws.next().await {
                if matches!(msg, WsMessage::Close(_)) {
                    break;
                }
            }
            let _ = peer_closed_tx.send(());
        });

        let url = format!("ws://127.0.0.1:{port}/?token=test");
        let handle = tokio::time::timeout(
            Duration::from_secs(10),
            connect(&url, &[], "test-client".into()),
        )
        .await
        .expect("connect timed out")
        .expect("connect to loopback daemon");
        let mut closed = handle.closed_receiver();

        drop(handle);

        // The teardown guard flips the flag the host's reconnect monitor waits on.
        tokio::time::timeout(Duration::from_secs(10), closed.changed())
            .await
            .expect("closed flag was never set after DaemonHandle drop")
            .expect("closed watch channel dropped");
        assert!(*closed.borrow());

        // ...and the server observes the socket actually ending, i.e. the tasks were aborted.
        tokio::time::timeout(Duration::from_secs(10), peer_closed_rx)
            .await
            .expect("reader/writer tasks still hold the socket after DaemonHandle drop")
            .expect("peer task ended without signalling");
    }
}
