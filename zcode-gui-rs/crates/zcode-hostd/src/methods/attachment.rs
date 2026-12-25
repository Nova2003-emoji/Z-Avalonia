//! Attachment transport: local file / base64 → agent `v4/attachment/{begin,chunk,commit,abort}`.
//!
//! The agent caps one upload at 20 MiB and one decoded chunk at 512 KiB; we use 384 KiB chunks
//! (the official renderer's value) so a chunk's base64 plus both JSON envelopes stay well below
//! the 1 MiB frame limit. A failed transaction always aborts so the agent does not keep staging
//! buffers for an upload the UI already dropped.

use std::path::{Path, PathBuf};
use std::sync::Arc;

use base64::Engine as _;
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use zcode_rpc::{error_codes, RpcError};

use crate::host::Host;
use crate::methods::string_param;

/// Official upload limit (decoded bytes).
pub(crate) const MAX_ATTACHMENT_BYTES: usize = 20 * 1024 * 1024;
/// Decoded chunk size; 384 KiB is divisible by 3, so only the last chunk carries base64 padding.
pub(crate) const ATTACHMENT_CHUNK_BYTES: usize = 384 * 1024;
/// Upper bound accepted by `attachment.read` (decoded bytes).
pub(crate) const MAX_READ_BYTES: u64 = 512 * 1024;

impl Host {
    pub(crate) async fn attachment_upload(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;

        let (bytes, file_name, mime) = load_upload_input(&params)?;

        let upload_id = format!("upload-{}", uuid::Uuid::new_v4().simple());
        let total_bytes = bytes.len();
        let total_chunks = total_bytes.div_ceil(ATTACHMENT_CHUNK_BYTES);
        let checksum = checksum_hex(&bytes);
        let connection_id = agent
            .raw_handle()
            .map(|handle| handle.connection_id().to_string())
            .unwrap_or_else(|| "hostd".to_string());

        let common = json!({
            "connectionId": connection_id,
            "uploadId": upload_id,
            "sessionId": session_id,
        });

        let mut begin = common.clone();
        begin["workspace"] = Host::workspace_shape(&workspace);
        begin["fileName"] = json!(file_name);
        begin["mime"] = json!(mime);
        begin["totalBytes"] = json!(total_bytes);
        begin["totalChunks"] = json!(total_chunks);
        begin["checksum"] = json!(checksum);

        let state = agent
            .request("v4/attachment/begin", begin)
            .await
            .map_err(|error| attachment_error("upload.begin", error))?;

        let result = async {
            if state.get("state").and_then(Value::as_str) == Some("committed") {
                if let Some(reference) = state.get("ref").and_then(Value::as_str) {
                    return Ok(json!({
                        "ref": reference,
                        "uploadId": upload_id,
                        "fileName": file_name,
                        "mime": mime,
                        "totalBytes": total_bytes,
                        "chunks": total_chunks,
                        "checksum": checksum,
                        "alreadyCommitted": true,
                    }));
                }
            }

            let mut next = state
                .get("nextChunkIndex")
                .and_then(Value::as_u64)
                .unwrap_or(0) as usize;
            if next > total_chunks {
                return Err(attachment_error(
                    "upload.begin",
                    format!("agent asked for chunk {next} of {total_chunks}"),
                ));
            }

            let engine = base64::engine::general_purpose::STANDARD;
            while next < total_chunks {
                let start = next * ATTACHMENT_CHUNK_BYTES;
                let end = (start + ATTACHMENT_CHUNK_BYTES).min(total_bytes);
                let mut chunk = common.clone();
                chunk["chunkIndex"] = json!(next);
                chunk["dataBase64"] = json!(engine.encode(&bytes[start..end]));
                let ack = agent
                    .request("v4/attachment/chunk", chunk)
                    .await
                    .map_err(|error| attachment_error("upload.chunk", error))?;
                let advanced = ack
                    .get("nextChunkIndex")
                    .and_then(Value::as_u64)
                    .unwrap_or(0) as usize;
                if advanced != next + 1 {
                    return Err(attachment_error(
                        "upload.chunk",
                        format!("agent advanced to {advanced}, expected {}", next + 1),
                    ));
                }
                next = advanced;
            }

            let committed = agent
                .request("v4/attachment/commit", common.clone())
                .await
                .map_err(|error| attachment_error("upload.commit", error))?;
            let reference = committed
                .get("ref")
                .and_then(Value::as_str)
                .ok_or_else(|| attachment_error("upload.commit", "agent returned no ref"))?;
            Ok(json!({
                "ref": reference,
                "uploadId": upload_id,
                "fileName": file_name,
                "mime": mime,
                "totalBytes": total_bytes,
                "chunks": total_chunks,
                "checksum": checksum,
                "alreadyCommitted": false,
            }))
        }
        .await;

        if result.is_err() {
            // Best effort: the original error is more useful to the caller, so an abort failure
            // is only logged.
            if let Err(error) = agent
                .request("v4/attachment/abort", common.clone())
                .await
            {
                eprintln!("[hostd] attachment abort failed: {error}");
            }
        }
        result
    }

    pub(crate) async fn attachment_read(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let reference = string_param(&params, "ref")
            .ok_or_else(|| RpcError::invalid_params("ref is required"))?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;

        let offset = params
            .get("offset")
            .and_then(Value::as_u64)
            .unwrap_or(0);
        let limit = params
            .get("limit")
            .and_then(Value::as_u64)
            .unwrap_or(64 * 1024)
            .clamp(1, MAX_READ_BYTES);

        let mut payload = json!({
            "workspace": Host::workspace_shape(&workspace),
            "sessionId": session_id,
            "ref": reference,
            "offset": offset,
            "limit": limit,
        });
        copy_row_target(&params, &mut payload);

        let result = agent
            .request("v4/attachment/read", payload)
            .await
            .map_err(|error| attachment_error("read", error))?;
        Ok(json!({
            "sessionId": session_id,
            "ref": reference,
            "dataBase64": result.get("dataBase64").cloned().unwrap_or(json!("")),
            "mediaType": result.get("mediaType").cloned().unwrap_or(json!("")),
            "totalBytes": result.get("totalBytes").cloned().unwrap_or(json!(0)),
            "nextOffset": result.get("nextOffset").cloned().unwrap_or(Value::Null),
        }))
    }

    pub(crate) async fn attachment_stat(
        self: &Arc<Self>,
        params: Value,
    ) -> Result<Value, RpcError> {
        let session_id = string_param(&params, "sessionId")
            .ok_or_else(|| RpcError::invalid_params("sessionId is required"))?;
        let reference = string_param(&params, "ref")
            .ok_or_else(|| RpcError::invalid_params("ref is required"))?;
        let workspace = self.workspace_from_params(&params)?;
        let agent = self.ensure_agent(&workspace).await?;

        // A transcript attachment has row identity, so the agent can report its checkpoint mtime.
        if row_target(&params).is_some() {
            let mut payload = json!({
                "workspace": Host::workspace_shape(&workspace),
                "sessionId": session_id,
                "ref": reference,
                "offset": 0,
                "limit": 1,
            });
            copy_row_target(&params, &mut payload);
            if let Some(index) = params.get("attachmentIndex") {
                payload["attachmentIndex"] = index.clone();
            }
            let result = agent
                .request("v4/conversation/attachmentStat", payload)
                .await
                .map_err(|error| attachment_error("stat", error))?;
            return Ok(json!({
                "sessionId": session_id,
                "ref": reference,
                "mediaType": result.get("mediaType").cloned().unwrap_or(json!("")),
                "totalBytes": result.get("totalBytes").cloned().unwrap_or(json!(0)),
                "mtimeMs": result.get("mtimeMs").cloned().unwrap_or(Value::Null),
            }));
        }

        // Uploaded refs have no stat method; one byte of read carries mediaType/totalBytes.
        let payload = json!({
            "workspace": Host::workspace_shape(&workspace),
            "sessionId": session_id,
            "ref": reference,
            "offset": 0,
            "limit": 1,
        });
        let result = agent
            .request("v4/attachment/read", payload)
            .await
            .map_err(|error| attachment_error("stat", error))?;
        Ok(json!({
            "sessionId": session_id,
            "ref": reference,
            "mediaType": result.get("mediaType").cloned().unwrap_or(json!("")),
            "totalBytes": result.get("totalBytes").cloned().unwrap_or(json!(0)),
            "mtimeMs": Value::Null,
        }))
    }
}

/// `target`/`attachmentIndex` are a pair on the agent wire; forward them only when both exist.
fn copy_row_target(params: &Value, payload: &mut Value) {
    if let Some(target) = row_target(params) {
        payload["target"] = target;
        if let Some(index) = params.get("attachmentIndex") {
            payload["attachmentIndex"] = index.clone();
        }
    }
}

fn row_target(params: &Value) -> Option<Value> {
    let target = params.get("target")?.as_object()?;
    let row_id = target.get("rowId")?.as_i64()?;
    let entity_id = target.get("entityId")?.as_str()?;
    (!entity_id.is_empty()).then(|| json!({"rowId": row_id, "entityId": entity_id}))
}

/// Read the local file (or decode inline base64) and derive a safe file name + media type.
fn load_upload_input(params: &Value) -> Result<(Vec<u8>, String, String), RpcError> {
    let file_path = string_param(params, "filePath");
    let inline = string_param(params, "contentBase64")
        .or_else(|| string_param(params, "dataBase64"));

    let (bytes, derived_name) = match (file_path, inline) {
        (Some(path), None) => read_file(&path)?,
        (None, Some(data)) => {
            let engine = base64::engine::general_purpose::STANDARD;
            let bytes = engine
                .decode(data.as_bytes())
                .map_err(|error| attachment_error("upload.input", format!("invalid base64: {error}")))?;
            if bytes.len() > MAX_ATTACHMENT_BYTES {
                return Err(attachment_error(
                    "upload.input",
                    format!("attachment exceeds {MAX_ATTACHMENT_BYTES} bytes"),
                ));
            }
            (bytes, "attachment.bin".to_string())
        }
        (None, None) => {
            return Err(RpcError::invalid_params(
                "filePath or contentBase64 is required",
            ))
        }
        (Some(_), Some(_)) => {
            return Err(RpcError::invalid_params(
                "filePath and contentBase64 are mutually exclusive",
            ))
        }
    };

    let file_name = string_param(params, "fileName")
        .map(|name| sanitize_file_name(&name))
        .transpose()?
        .unwrap_or_else(|| sanitize_file_name(&derived_name).unwrap_or_else(|_| "attachment.bin".into()));
    let mime = string_param(params, "mime")
        .filter(|mime| is_media_type(mime))
        .unwrap_or_else(|| infer_mime(&file_name).to_string());

    Ok((bytes, file_name, mime))
}

fn read_file(path: &str) -> Result<(Vec<u8>, String), RpcError> {
    let path = PathBuf::from(path);
    let meta = std::fs::metadata(&path).map_err(|error| {
        attachment_error(
            "upload.input",
            format!("cannot read {}: {error}", path.display()),
        )
    })?;
    if !meta.is_file() {
        return Err(attachment_error(
            "upload.input",
            format!("{} is not a regular file", path.display()),
        ));
    }
    if meta.len() > MAX_ATTACHMENT_BYTES as u64 {
        return Err(attachment_error(
            "upload.input",
            format!("attachment exceeds {MAX_ATTACHMENT_BYTES} bytes"),
        ));
    }
    let bytes = std::fs::read(&path).map_err(|error| {
        attachment_error(
            "upload.input",
            format!("cannot read {}: {error}", path.display()),
        )
    })?;
    let name = path
        .file_name()
        .map(|name| name.to_string_lossy().to_string())
        .unwrap_or_else(|| "attachment.bin".to_string());
    Ok((bytes, name))
}

/// The agent only accepts a plain base name; never leak directory components into the wire.
fn sanitize_file_name(name: &str) -> Result<String, RpcError> {
    let base = Path::new(name)
        .file_name()
        .map(|value| value.to_string_lossy().trim().to_string())
        .unwrap_or_default();
    if base.is_empty() {
        return Err(RpcError::invalid_params("fileName is empty"));
    }
    if base.len() > 255 {
        return Err(RpcError::invalid_params("fileName exceeds 255 characters"));
    }
    if base.contains(['/', '\\']) || base.contains("..") {
        return Err(RpcError::invalid_params("fileName must be a plain file name"));
    }
    Ok(base)
}

fn checksum_hex(bytes: &[u8]) -> String {
    let digest = Sha256::digest(bytes);
    format!("sha256:{digest:x}")
}

fn is_media_type(value: &str) -> bool {
    let value = value.trim();
    let Some((kind, subtype)) = value.split_once('/') else {
        return false;
    };
    !kind.is_empty()
        && !subtype.is_empty()
        && !value.contains(char::is_whitespace)
        && value.len() >= 3
        && value.len() <= 255
}

fn infer_mime(name: &str) -> &'static str {
    let extension = Path::new(name)
        .extension()
        .and_then(|value| value.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    match extension.as_str() {
        "png" => "image/png",
        "jpg" | "jpeg" => "image/jpeg",
        "gif" => "image/gif",
        "webp" => "image/webp",
        "bmp" => "image/bmp",
        "svg" => "image/svg+xml",
        "pdf" => "application/pdf",
        "json" => "application/json",
        "csv" => "text/csv",
        "md" | "markdown" => "text/markdown",
        "txt" | "log" | "rs" | "ts" | "tsx" | "js" | "cs" | "py" | "go" | "java" | "toml"
        | "yaml" | "yml" => "text/plain",
        _ => "application/octet-stream",
    }
}

fn attachment_error(stage: &str, message: impl Into<String>) -> RpcError {
    let message = format!("attachment.{stage}: {}", message.into());
    RpcError::domain(
        error_codes::ATTACHMENT_ERROR,
        message,
        "attachment.error",
        false,
        None,
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::test_host;

    fn fake_png() -> Vec<u8> {
        // Minimal PNG header + payload; the mock agent never inspects image bytes.
        vec![0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4]
    }

    #[tokio::test]
    async fn upload_chunks_a_local_file_and_returns_the_agent_ref() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.respond("v4/attachment/begin", json!({
            "uploadId": "u1", "state": "staging", "nextChunkIndex": 0
        }));
        agent.respond("v4/attachment/chunk", json!({
            "uploadId": "u1", "nextChunkIndex": 1
        }));
        agent.respond("v4/attachment/commit", json!({"ref": "att_1"}));

        let file = workspace.path().join("截图.png");
        std::fs::write(&file, fake_png()).unwrap();

        let result = host
            .attachment_upload(json!({
                "sessionId": "s1",
                "filePath": file.to_string_lossy(),
            }))
            .await
            .unwrap();

        assert_eq!(result["ref"], "att_1");
        assert_eq!(result["fileName"], "截图.png");
        assert_eq!(result["mime"], "image/png");
        assert_eq!(result["totalBytes"], fake_png().len());
        assert_eq!(result["chunks"], 1);
        assert_eq!(
            result["checksum"].as_str().unwrap(),
            checksum_hex(&fake_png())
        );

        let requests = factory.agents()[0].requests.lock().unwrap().clone();
        let (_, begin) = requests
            .iter()
            .find(|(method, _)| method == "v4/attachment/begin")
            .unwrap();
        assert_eq!(begin["sessionId"], "s1");
        assert_eq!(begin["totalChunks"], 1);
        assert_eq!(begin["checksum"], checksum_hex(&fake_png()));
        assert_eq!(begin["mime"], "image/png");
        let (_, chunk) = requests
            .iter()
            .find(|(method, _)| method == "v4/attachment/chunk")
            .unwrap();
        assert_eq!(chunk["chunkIndex"], 0);
        assert!(!chunk["dataBase64"].as_str().unwrap().is_empty());
        assert!(requests
            .iter()
            .any(|(method, _)| method == "v4/attachment/commit"));
    }

    #[tokio::test]
    async fn upload_aborts_when_the_agent_reports_bad_progress() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.respond("v4/attachment/begin", json!({
            "uploadId": "u1", "state": "staging", "nextChunkIndex": 0
        }));
        agent.respond("v4/attachment/chunk", json!({
            "uploadId": "u1", "nextChunkIndex": 7
        }));

        let error = host
            .attachment_upload(json!({
                "sessionId": "s1",
                "contentBase64": base64::engine::general_purpose::STANDARD.encode(fake_png()),
                    "fileName": "a.png",
                    "mime": "image/png",
            }))
            .await
            .unwrap_err();
        assert_eq!(error.code, error_codes::ATTACHMENT_ERROR);
        let requests = factory.agents()[0].requests.lock().unwrap().clone();
        assert!(requests
            .iter()
            .any(|(method, _)| method == "v4/attachment/abort"));
    }

    #[tokio::test]
    async fn upload_rejects_files_over_the_limit_before_talking_to_the_agent() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        host.ensure_agent(workspace.path()).await.unwrap();
        let file = workspace.path().join("big.bin");
        std::fs::write(&file, vec![0u8; MAX_ATTACHMENT_BYTES + 1]).unwrap();

        let error = host
            .attachment_upload(json!({
                "sessionId": "s1",
                "filePath": file.to_string_lossy(),
            }))
            .await
            .unwrap_err();
        assert_eq!(error.code, error_codes::ATTACHMENT_ERROR);
        assert!(factory.agents()[0].requests.lock().unwrap().is_empty());
    }

    #[tokio::test]
    async fn stat_uses_the_conversation_method_when_a_row_target_is_present() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.respond("v4/conversation/attachmentStat", json!({
            "mediaType": "text/plain",
            "totalBytes": 99,
            "mtimeMs": 1700
        }));

        let stat = host
            .attachment_stat(json!({
                "sessionId": "s1",
                "ref": "att_1",
                "target": {"rowId": 4, "entityId": "msg_4"},
                "attachmentIndex": 0
            }))
            .await
            .unwrap();
        assert_eq!(stat["mtimeMs"], 1700);
        assert_eq!(stat["totalBytes"], 99);

        let requests = factory.agents()[0].requests.lock().unwrap().clone();
        let (method, params) = requests
            .iter()
            .find(|(method, _)| method == "v4/conversation/attachmentStat")
            .unwrap();
        assert_eq!(method, "v4/conversation/attachmentStat");
        assert_eq!(params["target"]["entityId"], "msg_4");
        assert_eq!(params["attachmentIndex"], 0);
    }

    #[tokio::test]
    async fn read_and_stat_forward_to_the_agent() {
        let home = tempfile::tempdir().unwrap();
        let workspace = tempfile::tempdir().unwrap();
        let (host, factory) = test_host(home.path().to_path_buf(), workspace.path().to_path_buf());
        let agent = {
            host.ensure_agent(workspace.path()).await.unwrap();
            factory.agents()[0].clone()
        };
        agent.respond("v4/attachment/read", json!({
            "dataBase64": "AAEC",
            "mediaType": "image/png",
            "totalBytes": 3,
            "nextOffset": null
        }));

        let read = host
            .attachment_read(json!({"sessionId": "s1", "ref": "att_1", "offset": 0, "limit": 16}))
            .await
            .unwrap();
        assert_eq!(read["dataBase64"], "AAEC");
        assert_eq!(read["totalBytes"], 3);

        let stat = host
            .attachment_stat(json!({"sessionId": "s1", "ref": "att_1"}))
            .await
            .unwrap();
        assert_eq!(stat["mediaType"], "image/png");
        assert_eq!(stat["totalBytes"], 3);
        assert!(stat["mtimeMs"].is_null());

        let requests = factory.agents()[0].requests.lock().unwrap().clone();
        let last_read = requests
            .iter()
            .rev()
            .find(|(method, _)| method == "v4/attachment/read")
            .unwrap();
        assert_eq!(last_read.1["limit"], 1);
    }
}
