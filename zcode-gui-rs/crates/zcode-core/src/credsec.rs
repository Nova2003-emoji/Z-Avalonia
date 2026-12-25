//! Credential store and cipher for the official ZCode credential container.
//!
//! The official ZCode desktop (Apache-2.0, `packages/shared/src/credential-security`)
//! stores `~/.zcode/v2/credentials.json` as a JSON key/value map whose values are
//! `enc:v2:<source>:<fingerprint>:<iv>.<tag>.<ciphertext>` (base64url parts) or plaintext.
//! `<source>` is `env` (AES key = sha256 of a 32–4096 byte secret from
//! `ZCODE_CREDENTIAL_SECRET`, `ZCODE_CREDENTIAL_SECRET_FILE`, or a sibling
//! `credential-secret` file) or `os` (32-byte key in the OS store, Windows Credential
//! Manager entry `"<sha256(path)>.ZCode Credential Encryption"`).
//!
//! The host must speak this format because the official agent reads the same file and
//! delegates encryption/decryption back to us over `interaction/requestCredentialCipher`.
//! This module is a Rust port of the documented behavior; keep the wire format and key
//! derivation byte-compatible.

use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use base64::Engine;
use serde_json::{Map, Value as J};
use sha2::{Digest, Sha256};
use std::fs;
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{Duration, Instant};
use uuid::Uuid;

const SYSTEM_PREFIX: &str = "enc:v2:";
const LEGACY_PREFIX: &str = "enc:v1:";
const SOURCE_FILE: &str = "credential-source";
const OS_SOURCE_MARKER: &str = "os\n";
const SECRET_FILE: &str = "credential-secret";
const FINGERPRINT_LEN: usize = 24;
/// The managed `credential-secret` is a short key, never a large file. Reading it through a
/// length check keeps a planted symlink to a huge file from exhausting memory.
const MAX_SECRET_BYTES: u64 = 4096;
/// Sanity ceiling for the JSON container. A credential container is tiny; refusing an absurd
/// size keeps a planted regular file/symlink from reading gigabytes into memory.
const MAX_CONTAINER_BYTES: u64 = 64 * 1024 * 1024;
/// The source marker is exactly `"os\n"`; anything larger is malformed.
const MAX_MARKER_BYTES: u64 = 64;
/// How long a publisher waits for another creator's fallback lock before giving up. The lock
/// is held only across one `rename`, so a wait this long means the holder is stalled.
const LOCK_WAIT: Duration = Duration::from_secs(10);

/// Serializes read-modify-write cycles inside this process. The official desktop and CLI
/// use cross-process file locks; the host README already requires the official desktop to
/// be closed while this shell runs, so a process mutex is sufficient here.
static STORE_LOCK: Mutex<()> = Mutex::new(());
/// Serializes first-time publication of the private `credential-secret`. It must be distinct
/// from [`STORE_LOCK`]: `update_many` already holds that lock when it calls `encrypt()`, and
/// `std::sync::Mutex` is not re-entrant.
static KEY_LOCK: Mutex<()> = Mutex::new(());

#[derive(Debug, Clone)]
pub struct CredError {
    pub code: &'static str,
    pub message: String,
}

impl CredError {
    pub fn unavailable(message: impl Into<String>) -> Self {
        Self {
            code: "CREDENTIAL_SECURE_STORAGE_UNAVAILABLE",
            message: message.into(),
        }
    }

    pub fn decrypt(message: impl Into<String>) -> Self {
        Self {
            code: "ZCODE_CREDENTIAL_DECRYPT_FAILED",
            message: format!("凭据解密失败：{}", message.into()),
        }
    }

    pub fn store(message: impl Into<String>) -> Self {
        Self {
            code: "CREDENTIAL_STORE_INVALID",
            message: message.into(),
        }
    }
}

impl std::fmt::Display for CredError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.message)
    }
}

impl std::error::Error for CredError {}

#[derive(Debug, Clone)]
pub struct CredentialStore {
    path: PathBuf,
}

impl CredentialStore {
    /// Resolve the shared credential container for a ZCode home:
    /// `ZCODE_CREDENTIALS_FILE` (absolute) → `ZCODE_DATA_BASE_DIR/.zcode/v2/credentials.json`
    /// → `<home>/.zcode/v2/credentials.json`.
    pub fn resolve(home: &Path) -> Self {
        if let Some(file) = std::env::var_os("ZCODE_CREDENTIALS_FILE") {
            let path = PathBuf::from(file);
            if path.is_absolute() {
                return Self { path };
            }
            eprintln!("[credsec] ignoring relative ZCODE_CREDENTIALS_FILE");
        }
        if let Some(base) = std::env::var_os("ZCODE_DATA_BASE_DIR") {
            let base = PathBuf::from(base);
            if base.is_absolute() {
                return Self {
                    path: base.join(".zcode").join("v2").join("credentials.json"),
                };
            }
        }
        Self {
            path: home.join(".zcode").join("v2").join("credentials.json"),
        }
    }

    fn dir(&self) -> PathBuf {
        self.path
            .parent()
            .map(Path::to_path_buf)
            .unwrap_or_else(|| PathBuf::from("."))
    }

    /// Raw JSON container (values still encrypted), creating no file.
    pub fn load_raw(&self) -> Result<Map<String, J>, CredError> {
        let text = match self.container_text()? {
            Some(text) => text,
            None => return Ok(Map::new()),
        };
        let parsed: J = serde_json::from_str(&text)
            .map_err(|error| CredError::store(format!("parse credentials: {error}")))?;
        match parsed {
            J::Object(map) => Ok(map),
            _ => Err(CredError::store("credentials container is not an object")),
        }
    }

    /// Decrypted value for one key. Plaintext values pass through (official migration path).
    pub fn get(&self, key: &str) -> Result<Option<String>, CredError> {
        let raw = self.load_raw()?;
        match raw.get(key).and_then(J::as_str) {
            Some(value) => self.decrypt(value).map(Some),
            None => Ok(None),
        }
    }

    pub fn get_many(&self, keys: &[&str]) -> Result<Map<String, J>, CredError> {
        let raw = self.load_raw()?;
        let mut out = Map::new();
        for key in keys {
            let value = match raw.get(*key).and_then(J::as_str) {
                Some(value) => self.decrypt(value)?,
                None => continue,
            };
            out.insert((*key).to_string(), J::String(value));
        }
        Ok(out)
    }

    /// Encrypt and commit updates atomically. `None` removes the key.
    pub fn update_many(&self, updates: &[(String, Option<String>)]) -> Result<(), CredError> {
        let _guard = STORE_LOCK
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        let mut raw = self.load_raw()?;
        for (key, value) in updates {
            match value {
                Some(value) => {
                    let sealed = self.encrypt(value)?;
                    raw.insert(key.clone(), J::String(sealed));
                }
                None => {
                    raw.remove(key);
                }
            }
        }
        self.write_raw(&raw)
    }

    /// Create the credential directory before the first encryption.
    ///
    /// `encrypt` publishes `credential-secret` next to the container and does not create the
    /// directory itself; a fresh profile (or an isolated test HOME) has no `.zcode/v2` yet.
    pub fn ensure_dir(&self) -> Result<(), CredError> {
        let dir = self.dir();
        if !dir.exists() {
            fs::create_dir_all(&dir)
                .map_err(|error| CredError::store(format!("create {}: {error}", dir.display())))?;
            #[cfg(unix)]
            {
                use std::os::unix::fs::PermissionsExt;
                let _ = fs::set_permissions(&dir, fs::Permissions::from_mode(0o700));
            }
        }
        Ok(())
    }

    fn write_raw(&self, map: &Map<String, J>) -> Result<(), CredError> {
        self.ensure_dir()?;
        let text = serde_json::to_string_pretty(&J::Object(map.clone()))
            .map_err(|error| CredError::store(format!("serialize credentials: {error}")))?;
        write_private(&self.path, text.as_bytes())
            .map_err(|error| CredError::store(format!("write credentials: {error}")))
    }

    // ---- cipher ---------------------------------------------------------

    pub fn encrypt(&self, value: &str) -> Result<String, CredError> {
        let key = self.key_material(true)?;
        Ok(format!(
            "{SYSTEM_PREFIX}{}:{}:{}",
            key.source,
            fingerprint(&key.key),
            seal(value, &key.key)
        ))
    }

    pub fn decrypt(&self, value: &str) -> Result<String, CredError> {
        if !value.starts_with(SYSTEM_PREFIX) {
            if value.starts_with("enc:") && !value.starts_with(LEGACY_PREFIX) {
                return Err(CredError::decrypt("unsupported encrypted credential"));
            }
            if let Some(payload) = value.strip_prefix(LEGACY_PREFIX) {
                return self.decrypt_legacy(payload);
            }
            // Plaintext values are returned unchanged (official compatibility path).
            return Ok(value.to_string());
        }
        let rest = value.strip_prefix(SYSTEM_PREFIX).unwrap_or(value);
        let parts: Vec<&str> = rest.split(':').collect();
        if parts.len() != 3 || parts.iter().any(|part| part.is_empty()) {
            return Err(CredError::decrypt("invalid credential envelope"));
        }
        let source = parts[0];
        let recorded = parts[1];
        if !matches!(source, "os" | "env") || recorded.len() != FINGERPRINT_LEN {
            return Err(CredError::decrypt("invalid credential envelope"));
        }
        if !recorded.bytes().all(|b| b.is_ascii_hexdigit()) {
            return Err(CredError::decrypt("invalid credential fingerprint"));
        }
        let key = self.key_material(false)?;
        if key.source != source {
            return Err(CredError::unavailable(
                "credential key source changed; restore the original credential-secret or OS entry",
            ));
        }
        if fingerprint(&key.key) != recorded {
            return Err(CredError::unavailable(
                "credential key does not match the stored fingerprint",
            ));
        }
        open(parts[2], &key.key)
    }

    fn decrypt_legacy(&self, payload: &str) -> Result<String, CredError> {
        for key in legacy_keys(self.dir().as_path()) {
            if let Ok(plain) = open(payload, &key) {
                return Ok(plain);
            }
        }
        Err(CredError::decrypt("legacy credential key mismatch"))
    }

    fn key_material(&self, create: bool) -> Result<KeyMaterial, CredError> {
        // Explicit environment configuration always wins, including over an OS-pinned store.
        if let Some(secret) = self.explicit_env_secret()? {
            return Ok(key_from_secret(&secret));
        }
        let pinned = self.source_is_pinned()?;
        // An unreadable container must never look like an empty one: the records we cannot see
        // may be bound to a key we are about to replace. Only a missing file means "no records".
        let raw = self.container_text()?.unwrap_or_default();
        let scan = scan_container(&raw);
        if pinned || scan.has_os {
            // Bound to the OS key: the private `credential-secret` must not shadow it. The
            // official loader skips the managed file in its `useOs` branch so a leftover
            // private secret cannot make existing `enc:v2:os` records unreadable.
            return self.os_key();
        }
        match self.read_managed_secret()? {
            ManagedSecret::Valid(secret) => return Ok(key_from_secret(&secret)),
            // A reader must report the unusable file (with its path) rather than pretending no
            // key exists; only a publisher may repair it, and only after the container has been
            // proved free of encrypted records.
            ManagedSecret::Invalid if !create => {
                return Err(unusable_secret_error(&self.dir().join(SECRET_FILE)))
            }
            ManagedSecret::Absent | ManagedSecret::Invalid => {}
        }
        if !scan.parsed {
            // The container is not valid JSON. Its records cannot be enumerated, so publishing a
            // key could silently orphan ciphertext; refuse and name the file instead.
            return Err(self.damaged_container_error());
        }
        if scan.has_encrypted {
            return Err(self.missing_secret_error(scan.has_env));
        }
        if create {
            // Unbound store: publish a private file key, matching the Desktop fallback.
            // The official Desktop/CLI discover `credential-secret` before creating an OS key,
            // so both sides stay on the same source.
            let _guard = KEY_LOCK
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            // Re-check under the lock: another writer may have published a usable secret while
            // we waited. Use that key even if it also wrote encrypted records; only when no key
            // exists do we refuse to publish over the records.
            let secret = match self.read_managed_secret()? {
                ManagedSecret::Valid(secret) => secret,
                ManagedSecret::Absent | ManagedSecret::Invalid => {
                    let raw = self.container_text()?.unwrap_or_default();
                    let scan = scan_container(&raw);
                    if !scan.parsed {
                        return Err(self.damaged_container_error());
                    }
                    if scan.has_encrypted {
                        return Err(self.missing_secret_error(scan.has_env));
                    }
                    // Another creator may have published while this one waited for the lock. The
                    // publication path itself atomically moves aside an empty/invalid leftover
                    // (with a backup) before installing the fresh secret.
                    self.publish_private_secret()?
                }
            };
            return Ok(key_from_secret(&secret));
        }
        Err(CredError::unavailable(format!(
            "credential store has no accessible key (no credential-secret, OS store unavailable): {}",
            self.dir().join(SECRET_FILE).display()
        )))
    }

    /// Read the credential container as text. `Ok(None)` means only that the file does not
    /// exist; every other failure (EACCES, EIO, a Windows sharing violation, invalid UTF-8, a
    /// non-regular file) is surfaced. The official loader does the same, so an unreadable
    /// container can never be mistaken for an unbound/empty one.
    fn container_text(&self) -> Result<Option<String>, CredError> {
        match read_regular_file(&self.path, MAX_CONTAINER_BYTES) {
            Ok(RegularFileRead::Absent) => Ok(None),
            Ok(RegularFileRead::File(_, bytes)) => {
                String::from_utf8(bytes).map(Some).map_err(|_| {
                    CredError::unavailable(format!(
                        "read {}: contents are not valid UTF-8",
                        self.path.display()
                    ))
                })
            }
            Ok(RegularFileRead::NotRegular) => Err(CredError::unavailable(format!(
                "read {}: not a regular file",
                self.path.display()
            ))),
            Ok(RegularFileRead::TooLarge) => Err(CredError::unavailable(format!(
                "read {}: larger than the {}-byte container limit",
                self.path.display(),
                MAX_CONTAINER_BYTES
            ))),
            Err(error) => Err(CredError::unavailable(format!(
                "read {}: {error}",
                self.path.display()
            ))),
        }
    }

    /// Whether `credential-source` pins the directory to the OS store. Only a missing marker
    /// means "not pinned"; unreadable or malformed markers are reported instead of ignored.
    fn source_is_pinned(&self) -> Result<bool, CredError> {
        let path = self.dir().join(SOURCE_FILE);
        match read_regular_file(&path, MAX_MARKER_BYTES) {
            Ok(RegularFileRead::Absent) => Ok(false),
            Ok(RegularFileRead::File(_, bytes)) => match String::from_utf8(bytes) {
                Ok(value) if value == OS_SOURCE_MARKER => Ok(true),
                Ok(_) => Err(CredError::unavailable(format!(
                    "{} is not a valid credential source marker (expected \"os\\n\")",
                    path.display()
                ))),
                Err(_) => Err(CredError::unavailable(format!(
                    "{} is not a valid credential source marker (not UTF-8)",
                    path.display()
                ))),
            },
            // A directory, FIFO or device at the marker path is not a marker. Reading it could
            // block forever, so it is rejected from its metadata instead.
            Ok(RegularFileRead::NotRegular) => Err(CredError::unavailable(format!(
                "{} is not a regular file",
                path.display()
            ))),
            Ok(RegularFileRead::TooLarge) => Err(CredError::unavailable(format!(
                "{} is not a valid credential source marker (too large)",
                path.display()
            ))),
            Err(error) => Err(CredError::unavailable(format!(
                "read {}: {error}",
                path.display()
            ))),
        }
    }

    /// A private key is required but absent while the container still holds ciphertext.
    /// Refusing here is deliberate: publishing a new key would silently orphan every record
    /// encrypted with the old one.
    fn missing_secret_error(&self, env_encrypted: bool) -> CredError {
        let store = if env_encrypted {
            "env-encrypted"
        } else {
            "encrypted"
        };
        CredError::unavailable(format!(
            "credential-secret is missing or unusable for an {store} store ({}) and encrypted \
             records exist; refusing to publish a replacement key because the existing ciphertext \
             would become undecryptable. Restore the original credential-secret (do not delete or \
             replace it) and retry",
            self.dir().join(SECRET_FILE).display()
        ))
    }

    /// The container exists but is not valid JSON, so its records cannot be inspected. This is
    /// deliberately distinct from [`Self::missing_secret_error`]: we do not know whether
    /// ciphertext is present, and publishing a fresh key could orphan it.
    fn damaged_container_error(&self) -> CredError {
        CredError::unavailable(format!(
            "credential container at {} is damaged or unreadable as JSON, so it cannot be \
             determined whether encrypted records exist; refusing to publish a replacement \
             credential-secret because that could make existing ciphertext undecryptable. \
             Repair or restore the container (or set ZCODE_CREDENTIAL_SECRET to the original \
             key) and retry",
            self.path.display()
        ))
    }

    /// Publish a fresh private key exclusively, then return the key that is actually on disk.
    /// The no-overwrite publication in [`write_private_exclusive`] is the winner-take-all step:
    /// if a concurrent creator (in this process or another) already published, the loser
    /// re-reads that file instead of encrypting with a discarded key. Without this, one of the
    /// ciphertexts written back by the caller would be bound to a lost key and permanently
    /// undecryptable.
    fn publish_private_secret(&self) -> Result<Vec<u8>, CredError> {
        let path = self.dir().join(SECRET_FILE);
        let mut secret = [0u8; 32];
        rand::RngCore::fill_bytes(&mut rand::rng(), &mut secret);
        let encoded = URL_SAFE_NO_PAD.encode(secret);
        write_private_exclusive(&path, encoded.as_bytes()).map_err(|error| {
            CredError::unavailable(format!("publish credential-secret: {error}"))
        })?;
        // Re-read instead of trusting our candidate: a concurrent publisher may have won, and
        // an empty leftover may still be settling. `private_secret` retries briefly and
        // validates the length.
        match self.private_secret()? {
            Some(secret) => Ok(secret),
            None => Err(CredError::unavailable(
                "credential-secret disappeared after publication",
            )),
        }
    }

    /// Explicit `ZCODE_CREDENTIAL_SECRET` / `ZCODE_CREDENTIAL_SECRET_FILE` only. The sibling
    /// `credential-secret` is deliberately not consulted here: it is the managed fallback and
    /// must lose to an OS-bound store (see [`Self::key_material`]).
    fn explicit_env_secret(&self) -> Result<Option<Vec<u8>>, CredError> {
        if let Ok(value) = std::env::var("ZCODE_CREDENTIAL_SECRET") {
            if !value.trim().is_empty() {
                return Ok(Some(value.into_bytes()));
            }
        }
        if let Ok(path) = std::env::var("ZCODE_CREDENTIAL_SECRET_FILE") {
            let path = path.trim();
            if !path.is_empty() {
                match read_regular_file(Path::new(path), MAX_SECRET_BYTES) {
                    Ok(RegularFileRead::File(_, bytes)) => {
                        validate_secret(&bytes)?;
                        return Ok(Some(bytes));
                    }
                    Ok(RegularFileRead::Absent) => {
                        return Err(CredError::unavailable(format!(
                            "read ZCODE_CREDENTIAL_SECRET_FILE: {path} does not exist"
                        )))
                    }
                    Ok(RegularFileRead::NotRegular) => {
                        return Err(CredError::unavailable(format!(
                            "read ZCODE_CREDENTIAL_SECRET_FILE: {path} is not a regular file"
                        )))
                    }
                    Ok(RegularFileRead::TooLarge) => {
                        return Err(CredError::unavailable(format!(
                            "read ZCODE_CREDENTIAL_SECRET_FILE: {} is larger than {} bytes",
                            path, MAX_SECRET_BYTES
                        )))
                    }
                    Err(error) => {
                        return Err(CredError::unavailable(format!(
                            "read ZCODE_CREDENTIAL_SECRET_FILE: {error}"
                        )))
                    }
                }
            }
        }
        Ok(None)
    }

    /// The sibling `credential-secret`, the managed fallback key.
    ///
    /// Readers do not hold [`KEY_LOCK`], and an earlier claim+rename fallback could briefly
    /// (or, after a crash, permanently) leave a zero-length file here. An empty file is not a
    /// usable key: retry briefly so a read racing a live publisher observes the finished
    /// secret, then report it as absent. That lets callers republish instead of hard-failing
    /// with an irrecoverable "must be 32–4096 bytes" error.
    fn private_secret(&self) -> Result<Option<Vec<u8>>, CredError> {
        match self.read_managed_secret()? {
            ManagedSecret::Valid(secret) => Ok(Some(secret)),
            ManagedSecret::Absent => Ok(None),
            ManagedSecret::Invalid => Err(unusable_secret_error(&self.dir().join(SECRET_FILE))),
        }
    }

    /// Classify the managed secret file without forcing callers to distinguish "missing" from
    /// "empty crash placeholder" (both are absent) or "non-empty but unusable".
    ///
    /// Only a regular file can be a key. A FIFO (opening/reading it would block forever), a
    /// device, a directory or an oversized file is `Invalid`. On Unix a file readable by group
    /// or others (`mode & 0o077 != 0`) is also `Invalid`, matching the official cipher, which
    /// treats a loosely permissioned key as unavailable. Empty placeholders are still classified
    /// as `Absent` so a crashed publication can be repaired.
    fn read_managed_secret(&self) -> Result<ManagedSecret, CredError> {
        let path = self.dir().join(SECRET_FILE);
        for attempt in 0..4 {
            match read_regular_file(&path, MAX_SECRET_BYTES) {
                Ok(RegularFileRead::Absent) => return Ok(ManagedSecret::Absent),
                Ok(RegularFileRead::NotRegular) | Ok(RegularFileRead::TooLarge) => {
                    return Ok(ManagedSecret::Invalid)
                }
                Ok(RegularFileRead::File(metadata, bytes)) => {
                    if bytes.is_empty() {
                        if attempt < 3 {
                            std::thread::sleep(Duration::from_millis(10));
                            continue;
                        }
                        return Ok(ManagedSecret::Absent);
                    }
                    if !(32..=4096).contains(&bytes.len()) {
                        return Ok(ManagedSecret::Invalid);
                    }
                    if !secret_permissions_are_private(&metadata) {
                        return Ok(ManagedSecret::Invalid);
                    }
                    return Ok(ManagedSecret::Valid(bytes));
                }
                Err(error) => {
                    return Err(CredError::unavailable(format!(
                        "read {}: {error}",
                        path.display()
                    )))
                }
            }
        }
        Ok(ManagedSecret::Absent)
    }

    #[cfg(target_os = "windows")]
    fn os_key(&self) -> Result<KeyMaterial, CredError> {
        let path = std::path::absolute(&self.path).unwrap_or_else(|_| self.path.clone());
        let target = format!(
            "{}.ZCode Credential Encryption",
            hex_lower(&Sha256::digest(path.to_string_lossy().as_bytes()))
        );
        let encoded = read_windows_credential(&target)?;
        let key = URL_SAFE_NO_PAD
            .decode(encoded.trim())
            .map_err(|_| CredError::unavailable("OS credential key is not base64url"))?;
        if key.len() != 32 {
            return Err(CredError::unavailable(
                "OS credential key has an invalid length",
            ));
        }
        let mut key_bytes = [0u8; 32];
        key_bytes.copy_from_slice(&key);
        Ok(KeyMaterial {
            key: key_bytes,
            source: "os",
        })
    }

    #[cfg(not(target_os = "windows"))]
    fn os_key(&self) -> Result<KeyMaterial, CredError> {
        // Linux/macOS OS stores (Secret Service / Keychain) are not implemented. A store
        // pinned to `os` on those platforms needs the official app or ZCODE_CREDENTIAL_SECRET.
        Err(CredError::unavailable(
            "OS credential store is not supported on this platform; set ZCODE_CREDENTIAL_SECRET",
        ))
    }
}

struct KeyMaterial {
    key: [u8; 32],
    source: &'static str,
}

/// State of the managed `credential-secret` file as observed by a reader/publisher.
enum ManagedSecret {
    /// A usable 32–4096 byte secret.
    Valid(Vec<u8>),
    /// Missing, or a zero-length crash placeholder that stayed empty through the retries.
    Absent,
    /// Non-empty but outside the accepted length range.
    Invalid,
}

fn unusable_secret_error(path: &Path) -> CredError {
    CredError::unavailable(format!(
        "credential-secret at {} must be 32–4096 bytes in a private (0600) regular file",
        path.display()
    ))
}

/// What the container says about encrypted records.
///
/// The official loader inspects decoded record values, not the raw text: a plaintext value such
/// as `"use enc: for encrypted data"` must not be mistaken for ciphertext. Only when the
/// container cannot be parsed do we fall back to a raw substring match, and `parsed == false`
/// then tells callers the answer is a guess that must not be used to publish a new key.
#[derive(Debug, Clone, Copy, Default)]
struct ContainerScan {
    parsed: bool,
    has_encrypted: bool,
    has_env: bool,
    has_os: bool,
}

fn scan_container(text: &str) -> ContainerScan {
    if text.trim().is_empty() {
        return ContainerScan {
            parsed: true,
            ..ContainerScan::default()
        };
    }
    match serde_json::from_str::<J>(text) {
        Ok(J::Object(map)) => {
            let mut scan = ContainerScan {
                parsed: true,
                ..ContainerScan::default()
            };
            for value in map.values() {
                let Some(value) = value.as_str() else {
                    continue;
                };
                if value.starts_with(SYSTEM_PREFIX) {
                    scan.has_encrypted = true;
                    if value.starts_with("enc:v2:env:") {
                        scan.has_env = true;
                    }
                    if value.starts_with("enc:v2:os:") {
                        scan.has_os = true;
                    }
                } else if value.starts_with(LEGACY_PREFIX) {
                    scan.has_encrypted = true;
                }
            }
            scan
        }
        _ => ContainerScan {
            parsed: false,
            has_encrypted: text.contains("enc:"),
            has_env: text.contains("enc:v2:env:"),
            has_os: text.contains("enc:v2:os:"),
        },
    }
}

/// Whether the key file is owner-only. The official cipher treats a `credential-secret` that is
/// readable by group/others as unusable; on non-Unix platforms there is no POSIX mode to check.
fn secret_permissions_are_private(metadata: &fs::Metadata) -> bool {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        metadata.permissions().mode() & 0o077 == 0
    }
    #[cfg(not(unix))]
    {
        let _ = metadata;
        true
    }
}

/// Result of reading a credential file that is only ever allowed to be a regular file.
enum RegularFileRead {
    Absent,
    NotRegular,
    TooLarge,
    File(fs::Metadata, Vec<u8>),
}

/// Read `path` only when it is a regular file, without following a late replacement into a
/// blocking or unbounded read. On Unix the open uses `O_NONBLOCK`: if the path is swapped for a
/// FIFO between the metadata check and the open, the open still returns promptly and the
/// post-open `fstat` rejects it. Symlinks to regular files are followed, like `fs::metadata`.
fn read_regular_file(path: &Path, max_len: u64) -> std::io::Result<RegularFileRead> {
    let metadata = match fs::metadata(path) {
        Ok(metadata) => metadata,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            return Ok(RegularFileRead::Absent)
        }
        Err(error) => return Err(error),
    };
    if !metadata.is_file() {
        return Ok(RegularFileRead::NotRegular);
    }
    if metadata.len() > max_len {
        return Ok(RegularFileRead::TooLarge);
    }
    #[cfg(unix)]
    let file = {
        use std::os::unix::fs::OpenOptionsExt;
        fs::OpenOptions::new()
            .read(true)
            .custom_flags(libc::O_NONBLOCK)
            .open(path)
    };
    #[cfg(not(unix))]
    let file = fs::File::open(path);
    let file = match file {
        Ok(file) => file,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            return Ok(RegularFileRead::Absent)
        }
        Err(error) if is_not_regular_open_error(&error) => return Ok(RegularFileRead::NotRegular),
        Err(error) => return Err(error),
    };
    let metadata = file.metadata()?;
    if !metadata.is_file() {
        return Ok(RegularFileRead::NotRegular);
    }
    let mut bytes = Vec::new();
    // Bound the read even if the file grows after the metadata check.
    file.take(max_len.saturating_add(1))
        .read_to_end(&mut bytes)?;
    if bytes.len() as u64 > max_len {
        return Ok(RegularFileRead::TooLarge);
    }
    Ok(RegularFileRead::File(metadata, bytes))
}

/// A directory reached through a race between `fs::metadata` and the open. FIFOs open with
/// `O_NONBLOCK`, so they are caught by the post-open `is_file` check instead.
#[cfg(unix)]
fn is_not_regular_open_error(error: &std::io::Error) -> bool {
    error.raw_os_error() == Some(libc::EISDIR)
}

#[cfg(not(unix))]
fn is_not_regular_open_error(_error: &std::io::Error) -> bool {
    false
}

/// `env` source key = sha256 of the raw secret bytes (env value, secret file content, or the
/// managed `credential-secret` content).
fn key_from_secret(secret: &[u8]) -> KeyMaterial {
    let mut hasher = Sha256::new();
    hasher.update(secret);
    KeyMaterial {
        key: hasher.finalize().into(),
        source: "env",
    }
}

fn validate_secret(bytes: &[u8]) -> Result<(), CredError> {
    if !(32..=4096).contains(&bytes.len()) {
        return Err(CredError::unavailable(
            "credential-secret must be 32–4096 bytes",
        ));
    }
    Ok(())
}

fn fingerprint(key: &[u8; 32]) -> String {
    hex_lower(&Sha256::digest(key))[..FINGERPRINT_LEN].to_string()
}

fn hex_lower(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        use std::fmt::Write as _;
        let _ = write!(out, "{byte:02x}");
    }
    out
}

fn seal(value: &str, key: &[u8; 32]) -> String {
    use aes_gcm::aead::Aead;
    use aes_gcm::{Aes256Gcm, KeyInit, Nonce};
    let cipher = Aes256Gcm::new(key.into());
    let mut iv = [0u8; 12];
    rand::RngCore::fill_bytes(&mut rand::rng(), &mut iv);
    let sealed = cipher
        .encrypt(Nonce::from_slice(&iv), value.as_bytes())
        .expect("aes-gcm encrypt");
    // aes-gcm appends the 16-byte tag; the official envelope stores it separately.
    let (ciphertext, tag) = sealed.split_at(sealed.len() - 16);
    format!(
        "{}.{}.{}",
        URL_SAFE_NO_PAD.encode(iv),
        URL_SAFE_NO_PAD.encode(tag),
        URL_SAFE_NO_PAD.encode(ciphertext)
    )
}

fn open(payload: &str, key: &[u8; 32]) -> Result<String, CredError> {
    use aes_gcm::aead::Aead;
    use aes_gcm::{Aes256Gcm, KeyInit, Nonce};
    let parts: Vec<&str> = payload.split('.').collect();
    if parts.len() != 3 || parts.iter().any(|part| part.is_empty()) {
        return Err(CredError::decrypt("invalid ciphertext"));
    }
    let iv = URL_SAFE_NO_PAD
        .decode(parts[0])
        .map_err(|_| CredError::decrypt("invalid iv"))?;
    let tag = URL_SAFE_NO_PAD
        .decode(parts[1])
        .map_err(|_| CredError::decrypt("invalid tag"))?;
    let ciphertext = URL_SAFE_NO_PAD
        .decode(parts[2])
        .map_err(|_| CredError::decrypt("invalid ciphertext"))?;
    if iv.len() != 12 || tag.len() != 16 {
        return Err(CredError::decrypt("invalid ciphertext lengths"));
    }
    let mut combined = ciphertext;
    combined.extend_from_slice(&tag);
    let cipher = Aes256Gcm::new(key.into());
    let plain = cipher
        .decrypt(Nonce::from_slice(&iv), combined.as_slice())
        .map_err(|_| CredError::decrypt("authentication failed"))?;
    String::from_utf8(plain).map_err(|_| CredError::decrypt("plaintext is not utf-8"))
}

/// Legacy `enc:v1` keys: sha256 of the secret (or the historical fallback derivation).
fn legacy_keys(dir: &Path) -> Vec<[u8; 32]> {
    let secret = std::env::var("ZCODE_CREDENTIAL_SECRET")
        .ok()
        .filter(|value| !value.trim().is_empty())
        .or_else(|| {
            let path = dir.join(SECRET_FILE);
            match read_regular_file(&path, MAX_SECRET_BYTES) {
                Ok(RegularFileRead::File(_, bytes)) => String::from_utf8(bytes)
                    .ok()
                    .filter(|value| !value.trim().is_empty()),
                _ => None,
            }
        });
    let platform = match std::env::consts::OS {
        "windows" => "win32",
        "macos" => "darwin",
        other => other,
    };
    let home = crate::pathutil::home_dir();
    let username = std::env::var("USER")
        .or_else(|_| std::env::var("USERNAME"))
        .unwrap_or_else(|_| "unknown".to_string());
    let fallback = format!(
        "zcode-credential-fallback:{platform}:{}:{username}",
        home.to_string_lossy()
    );
    let mut candidates: Vec<String> = Vec::new();
    if let Some(secret) = secret {
        candidates.push(secret.clone());
        candidates.push(secret.trim().to_string());
    }
    candidates.push(fallback);
    let mut keys: Vec<[u8; 32]> = Vec::new();
    for candidate in candidates {
        let digest: [u8; 32] = Sha256::digest(candidate.as_bytes()).into();
        if !keys.contains(&digest) {
            keys.push(digest);
        }
    }
    keys
}

fn write_private(path: &Path, bytes: &[u8]) -> std::io::Result<()> {
    let tmp = path.with_extension(format!(
        "tmp.{}.{}",
        std::process::id(),
        URL_SAFE_NO_PAD.encode(rand::random::<[u8; 6]>())
    ));
    write_tmp_private(&tmp, bytes)?;
    fs::rename(&tmp, path).inspect_err(|_| {
        let _ = fs::remove_file(&tmp);
    })
}

/// Publish `bytes` at `path` without ever overwriting a usable existing secret and without ever
/// exposing a zero-length or partially written file at `path`. The temporary file is fully
/// written and synced first; publication then either `hard_link`s it into place (atomic, and
/// `AlreadyExists` means another creator won) or, on filesystems that reject hard links, installs
/// it at a target it has just verified is absent (a non-replacing rename where the platform
/// supports one) while holding an exclusive lock file (see [`publish_without_link`]).
///
/// `hard_link` is not supported everywhere: FAT/exFAT, some FUSE/CIFS/NAS mounts and other
/// restricted filesystems reject it (often with `EPERM`, not just `EOPNOTSUPP`), and
/// `ZCODE_DATA_BASE_DIR` / `ZCODE_CREDENTIALS_FILE` may point at one. Those filesystems must
/// still be able to publish a first-time key, so a rejected link falls back to
/// [`publish_without_link`] instead of making key creation fail forever.
fn write_private_exclusive(path: &Path, bytes: &[u8]) -> std::io::Result<()> {
    let tmp = path.with_extension(format!(
        "tmp.{}.{}",
        std::process::id(),
        URL_SAFE_NO_PAD.encode(rand::random::<[u8; 6]>())
    ));
    // The temporary file is only removed once this thread has successfully created and fully
    // written it; a name collision with another writer therefore never deletes their file.
    write_tmp_private(&tmp, bytes)?;
    let result = link_or_publish(path, &tmp);
    // On success `tmp` was renamed to `path` (or linked from it); on `AlreadyExists` the caller
    // keeps the winner's file. Either way this thread's temporary name can go.
    let _ = fs::remove_file(&tmp);
    result
}

fn link_or_publish(path: &Path, tmp: &Path) -> std::io::Result<()> {
    link_or_publish_with(path, tmp, &mut || {})
}

fn link_or_publish_with(path: &Path, tmp: &Path, hook: &mut dyn FnMut()) -> std::io::Result<()> {
    // Bounded: a fresh zero-length placeholder may only be moved aside after it is observed to
    // persist, so this cannot spin forever against a well-behaved creator.
    for _ in 0..4 {
        match fs::hard_link(tmp, path) {
            Ok(()) => return Ok(()),
            Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => {
                match inspect_existing_with(path, &mut *hook)? {
                    // Another creator published a usable secret, or a concurrent publisher's
                    // complete key was discovered while quarantining. The caller re-reads it.
                    ExistingSecret::Published => return Ok(()),
                    // A crash placeholder/invalid leftover was moved aside; retry the link.
                    ExistingSecret::EmptyPlaceholder | ExistingSecret::Missing => continue,
                }
            }
            Err(link_error) => {
                // The fallback's advisory lock is only cross-process safe on a local filesystem.
                // Check the mount type before publishing a key we might have to trust.
                ensure_local_filesystem(path)?;
                return publish_without_link_with(
                    path,
                    tmp,
                    &link_error,
                    &mut *hook,
                    &|from: &Path, to: &Path| fs::hard_link(from, to),
                );
            }
        }
    }
    Err(std::io::Error::new(
        std::io::ErrorKind::AlreadyExists,
        "credential-secret kept reverting to an empty placeholder",
    ))
}

/// What currently sits at the target path.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ExistingSecret {
    /// A complete secret of a plausible length: keep it, never overwrite.
    Published,
    /// A zero-length crash placeholder or a non-empty invalid file was moved aside so
    /// publication can proceed (the invalid file is kept as `<path>.invalid-<uuid>.bak`).
    EmptyPlaceholder,
    /// Nothing at the path.
    Missing,
}

fn inspect_existing(path: &Path) -> std::io::Result<ExistingSecret> {
    inspect_existing_with(path, &mut || {})
}

/// Inspect the target and make room for publication when it holds an unusable leftover.
///
/// A live publisher never leaves a zero-length file at the target (it links/renames complete
/// files), so an empty file that persists through the retries is crash residue. Even then the
/// placeholder is not unlinked by name: between the read that observed it and the unlink a
/// concurrent publisher may have renamed a complete secret into place, and `remove_file` would
/// silently destroy that key. Instead [`take_unusable_secret`] renames whatever is actually
/// there to a unique name and inspects those bytes.
fn inspect_existing_with(path: &Path, hook: &mut dyn FnMut()) -> std::io::Result<ExistingSecret> {
    for attempt in 0..3 {
        match read_regular_file(path, MAX_SECRET_BYTES) {
            Ok(RegularFileRead::File(metadata, bytes)) => {
                if validate_secret(&bytes).is_ok() && secret_permissions_are_private(&metadata) {
                    return Ok(ExistingSecret::Published);
                }
                if !bytes.is_empty() {
                    return take_unusable_secret(path);
                }
                if attempt < 2 {
                    std::thread::sleep(Duration::from_millis(10));
                    continue;
                }
                // Test-only injection point: a regression test can block here until another
                // publisher has written a complete secret, then verify it is not destroyed.
                hook();
                return take_unusable_secret(path);
            }
            Ok(RegularFileRead::Absent) => return Ok(ExistingSecret::Missing),
            // A FIFO, device, directory or oversized file is not a key. Move it aside without
            // reading it (reading could block forever) and let publication proceed.
            Ok(RegularFileRead::NotRegular) | Ok(RegularFileRead::TooLarge) => {
                return take_unusable_secret(path)
            }
            Err(error) => return Err(error),
        }
    }
    Ok(ExistingSecret::EmptyPlaceholder)
}

/// Atomically move whatever is at `path` to a unique backup name, then classify the bytes that
/// were actually taken.
///
/// - Empty: drop the quarantine and let publication proceed.
/// - Complete secret: a concurrent publisher won between our read and the rename. Put it back;
///   if a newer file has since been recreated at `path`, keep the quarantined key under
///   `.key-recovery-<uuid>.bak` and return an error naming it instead of reporting success.
/// - Non-empty but invalid: keep `<path>.invalid-<uuid>.bak` (owner-only) as evidence and let
///   publication proceed. The caller only reaches this path when the container has no encrypted
///   records, so no ciphertext depends on the discarded key.
fn take_unusable_secret(path: &Path) -> std::io::Result<ExistingSecret> {
    take_unusable_secret_with(path, &mut || {})
}

fn take_unusable_secret_with(
    path: &Path,
    before_restore: &mut dyn FnMut(),
) -> std::io::Result<ExistingSecret> {
    let backup = backup_path(path, "invalid");
    match fs::rename(path, &backup) {
        Ok(()) => {}
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            return Ok(ExistingSecret::Missing)
        }
        Err(error) => return Err(error),
    }
    let bytes = match read_regular_file(&backup, MAX_SECRET_BYTES) {
        Ok(RegularFileRead::File(_, bytes)) => {
            // Key material must never be left readable by group/others just because the original
            // file was. The rename preserved its mode, so tighten it here.
            restrict_private(&backup);
            bytes
        }
        Ok(RegularFileRead::Absent) => {
            let _ = fs::remove_file(&backup);
            return Ok(ExistingSecret::EmptyPlaceholder);
        }
        // A FIFO, device or directory cannot be a usable key. Keep it aside (not read, so it
        // cannot block) and let publication proceed.
        Ok(RegularFileRead::NotRegular) => return Ok(ExistingSecret::EmptyPlaceholder),
        // A regular file larger than any valid key is still quarantined; keep it owner-only in
        // case it holds key bytes.
        Ok(RegularFileRead::TooLarge) => {
            restrict_private(&backup);
            return Ok(ExistingSecret::EmptyPlaceholder);
        }
        Err(error) => {
            let _ = restore_quarantined(path, &backup);
            return Err(error);
        }
    };
    if bytes.is_empty() {
        let _ = fs::remove_file(&backup);
        return Ok(ExistingSecret::EmptyPlaceholder);
    }
    if validate_secret(&bytes).is_ok() {
        before_restore();
        let restore_error = match restore_quarantined(path, &backup) {
            Ok(true) => return Ok(ExistingSecret::Published),
            // A complete key was quarantined, but another publisher recreated the target before
            // we could put it back. Fall through to preserve the key under a recovery name.
            Ok(false) => None,
            // The filesystem supports neither hard links nor non-replacing rename, so the key
            // could not be installed. Preserve it too instead of dropping it.
            Err(error) => Some(error),
        };
        let recovery = preserve_recovery(path, &backup);
        eprintln!(
            "[credsec] a complete credential-secret was quarantined but could not be restored \
             (the target was recreated or the filesystem rejected the install); the key is \
             preserved at {} — restore it to recover data encrypted with it",
            recovery.display()
        );
        let detail = match restore_error {
            Some(error) => format!(": {error}"),
            None => String::new(),
        };
        return Err(std::io::Error::other(format!(
            "credential-secret was preserved at {} because it could not be reinstalled{}; \
             refusing to continue until the keys are reconciled",
            recovery.display(),
            detail
        )));
    }
    // Non-empty but invalid: retain the backup, allow a fresh key to be published.
    Ok(ExistingSecret::EmptyPlaceholder)
}

/// Rename a quarantined key to an obvious recovery name and keep it owner-only. Returns the
/// path actually used (the original backup name if the rename fails).
fn preserve_recovery(path: &Path, backup: &Path) -> PathBuf {
    let recovery = backup_path(path, "key-recovery");
    let recovery = match fs::rename(backup, &recovery) {
        Ok(()) => recovery,
        Err(_) => backup.to_path_buf(),
    };
    restrict_private(&recovery);
    recovery
}

/// Put a quarantined file back at `path` without clobbering a publisher that recreated it.
/// Returns `true` when the quarantined bytes are now at `path`, and `false` when an already
/// complete file won; in the latter case the quarantine is deliberately left on disk as a
/// recovery copy (a live publisher may already have encrypted with those bytes).
fn restore_quarantined(path: &Path, quarantine: &Path) -> std::io::Result<bool> {
    match fs::hard_link(quarantine, path) {
        Ok(()) => {
            let _ = fs::remove_file(quarantine);
            Ok(true)
        }
        Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => Ok(false),
        Err(_) => {
            // Filesystems that reject hard links: install with a non-replacing rename. If a
            // target reappeared meanwhile the quarantined key is left on disk and reported as
            // the loser, never renamed over the newcomer.
            match rename_noreplace(quarantine, path) {
                Ok(()) => Ok(true),
                Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => Ok(false),
                Err(error) => Err(error),
            }
        }
    }
}

/// Tighten a quarantined file to owner-only. Symlinks are skipped so `chmod` cannot change an
/// unrelated target's mode.
fn restrict_private(path: &Path) {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        if fs::symlink_metadata(path)
            .map(|metadata| metadata.file_type().is_symlink())
            .unwrap_or(false)
        {
            return;
        }
        let _ = fs::set_permissions(path, fs::Permissions::from_mode(0o600));
    }
    #[cfg(not(unix))]
    let _ = path;
}

fn backup_path(path: &Path, kind: &str) -> PathBuf {
    let mut name = path
        .file_name()
        .map(|name| name.to_os_string())
        .unwrap_or_else(|| std::ffi::OsString::from(SECRET_FILE));
    name.push(format!(".{kind}-{}.bak", Uuid::new_v4()));
    path.with_file_name(name)
}

/// Fallback for filesystems that reject `hard_link`.
///
/// The target is never claimed by an empty file: a publisher that wins holds an OS advisory
/// lock on a separate `credential-secret.lock` file and then `rename`s the already-synced `tmp`
/// over a target it has just verified is absent. `rename` of a complete file is atomic, so
/// readers (in this process or any other) see either no secret or the finished secret — never
/// a zero-length or half-written one.
///
/// The lock file alone is not enough for mutual exclusion with the main path: a publisher on
/// [`link_or_publish`] `hard_link`s without taking it. After acquiring the lock this function
/// therefore retries `hard_link` first (adopting on `AlreadyExists`) and only installs the file
/// itself when the link is genuinely unavailable. That final install is a compare-and-swap, not
/// a blind rename: `renameat2(RENAME_NOREPLACE)` on Linux, `renamex_np(RENAME_EXCL)` on macOS
/// and `MoveFileExW` without `REPLACE_EXISTING` on Windows. If a main-path publisher links a
/// complete key into the target between the re-check and the install, the install fails with
/// `AlreadyExists` and the loop adopts that key instead of overwriting it.
///
/// The advisory lock is owned by the OS: it is released when the holder exits, so a crash
/// cannot leave a lock that blocks publication forever (the lock file may remain, but it is
/// unlocked and can be re-acquired). This replaces an mtime/age heuristic, which a filesystem
/// clock skew could misjudge.
///
/// Limitation and mitigation: advisory locks are per host. A credential directory on CIFS/SMB or
/// NFS (especially with `nolock`) or FUSE can let two machines each "hold" the lock and install
/// a different key. [`ensure_local_filesystem`] therefore rejects the fallback on those mounts
/// before a key is published; keep the credential directory on local disk (or set
/// `ZCODE_CREDENTIAL_SECRET`). A filesystem whose mount type we cannot identify remains a
/// residual risk.
///
/// A few filesystems (FAT/exFAT) reject both `hard_link` and non-replacing rename. Every
/// publisher on such a filesystem goes through this lock, so the final plain rename is still
/// serialized within the host; the code logs when it has to take that path.
// Production reaches the fallback through `publish_without_link_with` (with real hooks); this
// convenience wrapper only exists for the tests that exercise the fallback directly.
#[cfg(test)]
fn publish_without_link(
    path: &Path,
    tmp: &Path,
    link_error: &std::io::Error,
) -> std::io::Result<()> {
    publish_without_link_with(
        path,
        tmp,
        link_error,
        &mut || {},
        &|from: &Path, to: &Path| fs::hard_link(from, to),
    )
}

fn publish_without_link_with(
    path: &Path,
    tmp: &Path,
    link_error: &std::io::Error,
    hook: &mut dyn FnMut(),
    link: &dyn Fn(&Path, &Path) -> std::io::Result<()>,
) -> std::io::Result<()> {
    let lock_path = secret_lock_path(path);
    let deadline = Instant::now() + LOCK_WAIT;
    loop {
        // Anyone may have published while we were waiting; adopt that secret instead of
        // overwriting it.
        match inspect_existing(path)? {
            ExistingSecret::Published => return Ok(()),
            ExistingSecret::EmptyPlaceholder | ExistingSecret::Missing => {}
        }
        let lock = open_secret_lock(&lock_path).map_err(|error| {
            std::io::Error::new(
                error.kind(),
                format!("hard_link failed ({link_error}); lock open failed: {error}"),
            )
        })?;
        match lock.try_lock() {
            Ok(()) => {}
            Err(std::fs::TryLockError::WouldBlock) => {
                if Instant::now() >= deadline {
                    return Err(std::io::Error::new(
                        std::io::ErrorKind::TimedOut,
                        format!(
                            "hard_link failed ({link_error}); {} is held by another creator",
                            lock_path.display()
                        ),
                    ));
                }
                std::thread::sleep(Duration::from_millis(5));
                continue;
            }
            Err(std::fs::TryLockError::Error(error)) => {
                return Err(publication_lock_error(&lock_path, link_error, error))
            }
        }
        // The main path never takes this lock. Retry the link now so a concurrent
        // `hard_link` publisher that won while we waited is adopted, not overwritten.
        match link(tmp, path) {
            Ok(()) => {
                let _ = lock.unlock();
                return Ok(());
            }
            Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => {
                let _ = lock.unlock();
                return Ok(());
            }
            // Genuinely unsupported: this is why we are in the fallback at all.
            Err(_) => {}
        }
        // We own the lock now. Re-check the target: a fallback creator that held it before us
        // may have published, in which case we adopt that secret.
        match inspect_existing(path)? {
            ExistingSecret::Published => {
                let _ = lock.unlock();
                return Ok(());
            }
            ExistingSecret::EmptyPlaceholder | ExistingSecret::Missing => {}
        }
        // Test-only injection point: the re-check has promised the target is free, but a
        // main-path publisher does not take this lock. A regression test can link a complete
        // key into the target here and verify the install below adopts it instead of
        // overwriting it.
        hook();
        // Snapshot the bytes we are about to publish so the post-publish read can tell whether
        // another writer replaced the target after our install.
        let expected = match fs::read(tmp) {
            Ok(bytes) => bytes,
            Err(error) => {
                let _ = lock.unlock();
                return Err(error);
            }
        };
        // Install without replacing: if another publisher linked a complete key between the
        // re-check above and this point, `AlreadyExists` tells us to adopt it in the next loop
        // iteration instead of renaming over it.
        let result = match rename_noreplace(tmp, path) {
            Ok(()) => Ok(()),
            Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => {
                let _ = lock.unlock();
                continue;
            }
            Err(error) if noreplace_unsupported(&error) => {
                // Last-resort filesystems (FAT/exFAT) reject non-replacing rename. They reject
                // `hard_link` too, so every publisher serializes on this lock and the plain
                // rename cannot race a lock-free main-path publisher here.
                eprintln!(
                    "[credsec] filesystem does not support non-replacing rename; installing \
                     credential-secret with a plain rename under the publication lock"
                );
                fs::rename(tmp, path)
            }
            Err(error) => Err(error),
        };
        let _ = lock.unlock();
        result.map_err(|error| {
            std::io::Error::new(
                error.kind(),
                format!("hard_link failed ({link_error}); rename to target failed: {error}"),
            )
        })?;
        // Publish-then-verify. If the target changed after our install, the caller re-reads it
        // and adopts that key; no ciphertext is encrypted with a key that is not on disk.
        if let Ok(RegularFileRead::File(_, actual)) = read_regular_file(path, MAX_SECRET_BYTES) {
            if actual != expected {
                eprintln!(
                    "[credsec] credential-secret changed during publication; adopting the on-disk key"
                );
            }
        }
        return Ok(());
    }
}

#[cfg(windows)]
#[link(name = "kernel32")]
extern "system" {
    fn MoveFileExW(existing: *const u16, new: *const u16, flags: u32) -> i32;
}

/// Install `from` at `to` only if `to` does not exist (an atomic compare-and-swap). A target
/// that appeared concurrently makes the call fail with
/// [`std::io::ErrorKind::AlreadyExists`]; callers then adopt the existing file instead of
/// renaming over a possibly newer key.
fn rename_noreplace(from: &Path, to: &Path) -> std::io::Result<()> {
    #[cfg(target_os = "linux")]
    {
        use std::ffi::CString;
        use std::os::unix::ffi::OsStrExt;
        let from = CString::new(from.as_os_str().as_bytes()).map_err(|_| {
            std::io::Error::new(
                std::io::ErrorKind::InvalidInput,
                "credential path contains a NUL byte",
            )
        })?;
        let to = CString::new(to.as_os_str().as_bytes()).map_err(|_| {
            std::io::Error::new(
                std::io::ErrorKind::InvalidInput,
                "credential path contains a NUL byte",
            )
        })?;
        // Use the raw syscall rather than glibc's `renameat2` wrapper so an older libc still
        // loads the binary; kernels/filesystems without `RENAME_NOREPLACE` return `EINVAL` or
        // `ENOSYS`, which the caller treats as "fall back to a locked plain rename".
        let result = unsafe {
            libc::syscall(
                libc::SYS_renameat2,
                libc::AT_FDCWD as libc::c_long,
                from.as_ptr(),
                libc::AT_FDCWD as libc::c_long,
                to.as_ptr(),
                libc::RENAME_NOREPLACE as libc::c_long,
            )
        };
        if result == 0 {
            return Ok(());
        }
        Err(std::io::Error::last_os_error())
    }
    #[cfg(target_os = "macos")]
    {
        use std::ffi::CString;
        use std::os::unix::ffi::OsStrExt;
        let from = CString::new(from.as_os_str().as_bytes()).map_err(|_| {
            std::io::Error::new(
                std::io::ErrorKind::InvalidInput,
                "credential path contains a NUL byte",
            )
        })?;
        let to = CString::new(to.as_os_str().as_bytes()).map_err(|_| {
            std::io::Error::new(
                std::io::ErrorKind::InvalidInput,
                "credential path contains a NUL byte",
            )
        })?;
        let result = unsafe { libc::renamex_np(from.as_ptr(), to.as_ptr(), libc::RENAME_EXCL) };
        if result == 0 {
            return Ok(());
        }
        Err(std::io::Error::last_os_error())
    }
    #[cfg(windows)]
    {
        // `MoveFileExW` without `MOVEFILE_REPLACE_EXISTING` is a non-replacing install and is
        // available on every Windows filesystem. Declared at module scope below to avoid
        // enabling another `windows-sys` feature for one function.
        use std::os::windows::ffi::OsStrExt;
        let from: Vec<u16> = from
            .as_os_str()
            .encode_wide()
            .chain(std::iter::once(0))
            .collect();
        let to: Vec<u16> = to
            .as_os_str()
            .encode_wide()
            .chain(std::iter::once(0))
            .collect();
        let ok = unsafe { MoveFileExW(from.as_ptr(), to.as_ptr(), 0) };
        if ok != 0 {
            return Ok(());
        }
        let error = std::io::Error::last_os_error();
        return match error.raw_os_error() {
            // ERROR_FILE_EXISTS / ERROR_ALREADY_EXISTS.
            Some(80) | Some(183) => Err(std::io::Error::new(
                std::io::ErrorKind::AlreadyExists,
                error,
            )),
            _ => Err(error),
        };
    }
    #[cfg(not(any(target_os = "linux", target_os = "macos", windows)))]
    {
        let _ = (from, to);
        Err(std::io::Error::new(
            std::io::ErrorKind::Unsupported,
            "non-replacing rename is not implemented on this platform",
        ))
    }
}

/// Whether a failed [`rename_noreplace`] means the filesystem cannot express the operation at
/// all (rather than "the target exists"). Only then may the caller fall back to a plain rename.
fn noreplace_unsupported(error: &std::io::Error) -> bool {
    #[cfg(any(target_os = "linux", target_os = "macos"))]
    {
        if let Some(code) = error.raw_os_error() {
            return code == libc::EINVAL || code == libc::ENOSYS || code == libc::ENOTSUP;
        }
    }
    #[cfg(not(any(target_os = "linux", target_os = "macos")))]
    {
        let _ = error;
    }
    false
}

/// The fallback's advisory lock is only safe across processes on one host. Refuse network and
/// FUSE mounts before publishing a key there; the error names the directory and the workaround.
fn ensure_local_filesystem(path: &Path) -> std::io::Result<()> {
    if let Some(kind) = forbidden_filesystem(path) {
        let dir = path.parent().unwrap_or_else(|| Path::new("."));
        return Err(std::io::Error::new(
            std::io::ErrorKind::Unsupported,
            format!(
                "credential directory {} is on a {kind} filesystem, where the fallback \
                 publication lock is not safe across hosts; move it to local disk or set \
                 ZCODE_CREDENTIAL_SECRET",
                dir.display()
            ),
        ));
    }
    Ok(())
}

#[cfg(target_os = "linux")]
fn forbidden_filesystem(path: &Path) -> Option<&'static str> {
    use std::ffi::CString;
    use std::os::unix::ffi::OsStrExt;
    let dir = path.parent().unwrap_or_else(|| Path::new("."));
    let dir = CString::new(dir.as_os_str().as_bytes()).ok()?;
    let mut buffer: libc::statfs = unsafe { std::mem::zeroed() };
    if unsafe { libc::statfs(dir.as_ptr(), &mut buffer) } != 0 {
        // Cannot inspect (for example the directory does not exist yet); publication will fail
        // with a more specific error, so do not invent a filesystem type.
        return None;
    }
    forbidden_mount_kind(buffer.f_type as u32)
}

/// Mount magic numbers that make the local advisory lock unsafe: NFS, CIFS/SMB, and FUSE.
#[cfg(target_os = "linux")]
fn forbidden_mount_kind(kind: u32) -> Option<&'static str> {
    match kind {
        0x0000_6969 => Some("NFS"),
        0xFF53_4D42 => Some("CIFS"),
        0xFE53_4D42 => Some("SMB2"),
        0x0000_517B => Some("SMB"),
        0x6573_5546 => Some("FUSE"),
        _ => None,
    }
}

#[cfg(target_os = "macos")]
fn forbidden_filesystem(path: &Path) -> Option<&'static str> {
    use std::ffi::CString;
    use std::os::unix::ffi::OsStrExt;
    let dir = path.parent().unwrap_or_else(|| Path::new("."));
    let dir = CString::new(dir.as_os_str().as_bytes()).ok()?;
    let mut buffer: libc::statfs = unsafe { std::mem::zeroed() };
    if unsafe { libc::statfs(dir.as_ptr(), &mut buffer) } != 0 {
        return None;
    }
    let name: Vec<u8> = buffer
        .f_fstypename
        .iter()
        .take_while(|&&byte| byte != 0)
        .map(|&byte| byte as u8)
        .collect();
    let name = String::from_utf8_lossy(&name).to_ascii_lowercase();
    if name.contains("nfs") {
        Some("NFS")
    } else if name.contains("smb") || name.contains("cifs") {
        Some("SMB/CIFS")
    } else if name.contains("fuse") {
        Some("FUSE")
    } else {
        None
    }
}

#[cfg(windows)]
fn forbidden_filesystem(path: &Path) -> Option<&'static str> {
    let dir = path.parent().unwrap_or_else(|| Path::new("."));
    let dir_text = dir.to_string_lossy();
    let text: &str = &dir_text;
    let text = text.strip_prefix(r"\\?\").unwrap_or(text);
    let lowered = text.to_ascii_lowercase();
    // A UNC path is a network share. Mapped network drives look like local drive letters and
    // cannot be told apart without querying the network provider, so they remain a documented
    // residual risk.
    if text.starts_with(r"\\") || lowered.starts_with("unc\\") {
        Some("network (UNC)")
    } else {
        None
    }
}

#[cfg(not(any(target_os = "linux", target_os = "macos", windows)))]
fn forbidden_filesystem(_path: &Path) -> Option<&'static str> {
    None
}

/// Turn a `TryLockError::Error` into an actionable diagnostic. `ENOSYS`/`ENOTSUP`/`ENOLCK`
/// (or a generic "unsupported") means the directory's filesystem offers no cross-process
/// publication lock, so retrying will never create a key. Naming the directory and the
/// supported workarounds beats surfacing a bare OS error that looks transient.
fn publication_lock_error(
    lock_path: &Path,
    link_error: &std::io::Error,
    error: std::io::Error,
) -> std::io::Error {
    let detail = if is_lock_unsupported(&error) {
        format!(
            "this directory does not support a cross-process publication lock ({}); credential \
             publication needs a local filesystem — move the credential directory off the \
             network/FUSE mount or set ZCODE_CREDENTIAL_SECRET: {error}",
            lock_path.display()
        )
    } else {
        format!("lock failed: {error}")
    };
    std::io::Error::new(
        error.kind(),
        format!("hard_link failed ({link_error}); {detail}"),
    )
}

fn is_lock_unsupported(error: &std::io::Error) -> bool {
    if error.kind() == std::io::ErrorKind::Unsupported {
        return true;
    }
    #[cfg(unix)]
    {
        if let Some(code) = error.raw_os_error() {
            return code == libc::ENOSYS || code == libc::ENOTSUP || code == libc::ENOLCK;
        }
    }
    false
}

fn secret_lock_path(path: &Path) -> PathBuf {
    let mut name = path
        .file_name()
        .map(|name| name.to_os_string())
        .unwrap_or_else(|| std::ffi::OsString::from(SECRET_FILE));
    name.push(".lock");
    path.with_file_name(name)
}

/// Open (creating if needed) the fallback publication lock file. It is never removed: unlinking
/// a file that another process may be locking would let two publishers lock different inodes.
#[cfg(unix)]
fn open_secret_lock(lock: &Path) -> std::io::Result<fs::File> {
    use std::os::unix::fs::OpenOptionsExt;
    fs::OpenOptions::new()
        .write(true)
        .create(true)
        .mode(0o600)
        // Do not follow a planted symlink: the lock file is not a secret, but locking an
        // unrelated file would be a pointless cross-application DoS.
        .custom_flags(libc::O_NOFOLLOW)
        .open(lock)
}

/// Open (creating if needed) the fallback publication lock file.
#[cfg(not(unix))]
fn open_secret_lock(lock: &Path) -> std::io::Result<fs::File> {
    fs::OpenOptions::new().write(true).create(true).open(lock)
}

/// Write `bytes` to a fresh private temporary file (0600 on Unix).
fn write_tmp_private(tmp: &Path, bytes: &[u8]) -> std::io::Result<()> {
    #[cfg(unix)]
    let mut file = {
        use std::os::unix::fs::OpenOptionsExt;
        fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .mode(0o600)
            .open(tmp)?
    };
    #[cfg(not(unix))]
    let mut file = fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(tmp)?;
    let result = file.write_all(bytes).and_then(|()| file.sync_all());
    if result.is_err() {
        let _ = fs::remove_file(tmp);
    }
    result
}

#[cfg(target_os = "windows")]
fn read_windows_credential(target: &str) -> Result<String, CredError> {
    use windows_sys::Win32::Security::Credentials::{
        CredFree, CredReadW, CREDENTIALW, CRED_TYPE_GENERIC,
    };
    let mut wide: Vec<u16> = target.encode_utf16().collect();
    wide.push(0);
    let mut pointer: *mut CREDENTIALW = std::ptr::null_mut();
    let ok = unsafe { CredReadW(wide.as_ptr(), CRED_TYPE_GENERIC, 0, &mut pointer) };
    if ok == 0 || pointer.is_null() {
        return Err(CredError::unavailable(
            "Windows Credential Manager entry is missing",
        ));
    }
    let result = unsafe {
        let credential = &*pointer;
        let len = credential.CredentialBlobSize as usize;
        if len == 0 {
            Err(CredError::unavailable("Windows credential blob is empty"))
        } else {
            let bytes = std::slice::from_raw_parts(credential.CredentialBlob, len).to_vec();
            if bytes.len() % 2 != 0 {
                Err(CredError::unavailable(
                    "Windows credential blob is not UTF-16",
                ))
            } else {
                let units: Vec<u16> = bytes
                    .chunks_exact(2)
                    .map(|pair| u16::from_le_bytes([pair[0], pair[1]]))
                    .collect();
                String::from_utf16(&units)
                    .map_err(|_| CredError::unavailable("Windows credential blob is not UTF-16"))
            }
        }
    };
    unsafe { CredFree(pointer as *mut _) };
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;

    // Environment variables are process-global; serialize tests that touch them.
    static ENV_LOCK: Mutex<()> = Mutex::new(());

    fn temp_store(name: &str) -> (CredentialStore, PathBuf) {
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-{name}-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        let secret = dir.join(SECRET_FILE);
        fs::write(&secret, "0123456789abcdef0123456789abcdef").unwrap();
        restrict_private(&secret);
        (store, dir)
    }

    fn temp_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-{name}-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn clear_secret_env() {
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
    }

    /// A valid-length (>= 32 byte) secret candidate for publication tests.
    fn candidate(index: usize) -> String {
        format!("secret-{index:02}-{}", "x".repeat(32))
    }

    /// Publication must not leave temporary or half-written files behind. The persistent
    /// fallback lock file is allowed: unlinking it would let publishers lock different inodes.
    fn assert_no_publication_leftovers(dir: &Path) {
        let mut names: Vec<String> = fs::read_dir(dir)
            .unwrap()
            .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
            .collect();
        names.sort();
        assert!(
            names
                .iter()
                .all(|name| name.as_str() == SECRET_FILE
                    || name.as_str() == "credential-secret.lock"),
            "unexpected files left behind: {names:?}"
        );
    }

    #[test]
    fn env_round_trip_and_envelope_shape() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        let (store, dir) = temp_store("roundtrip");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
        store
            .update_many(&[("k".to_string(), Some("hello 世界".to_string()))])
            .unwrap();
        let raw = store.load_raw().unwrap();
        let value = raw.get("k").and_then(J::as_str).unwrap();
        assert!(value.starts_with("enc:v2:env:"));
        let parts: Vec<&str> = value[SYSTEM_PREFIX.len()..].split(':').collect();
        assert_eq!(parts.len(), 3);
        assert_eq!(parts[0], "env");
        assert_eq!(parts[1].len(), FINGERPRINT_LEN);
        assert_eq!(store.get("k").unwrap().as_deref(), Some("hello 世界"));
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn unbound_store_publishes_secret() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-unbound-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        store
            .update_many(&[("a".to_string(), Some("value".to_string()))])
            .unwrap();
        let secret = fs::read(dir.join(SECRET_FILE)).unwrap();
        assert!((32..=4096).contains(&secret.len()));
        assert_eq!(store.get("a").unwrap().as_deref(), Some("value"));
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn plaintext_and_legacy_values() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        let (store, dir) = temp_store("plain");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
        assert_eq!(store.decrypt("plain-value").unwrap(), "plain-value");
        let key: [u8; 32] = Sha256::digest(b"0123456789abcdef0123456789abcdef").into();
        let legacy = format!("{LEGACY_PREFIX}{}", seal("legacy", &key));
        assert_eq!(store.decrypt(&legacy).unwrap(), "legacy");
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn remove_keys_round_trip() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        let (store, dir) = temp_store("remove");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
        store
            .update_many(&[
                ("a".to_string(), Some("1".to_string())),
                ("b".to_string(), Some("2".to_string())),
            ])
            .unwrap();
        store.update_many(&[("a".to_string(), None)]).unwrap();
        assert_eq!(store.get("a").unwrap(), None);
        assert_eq!(store.get("b").unwrap().as_deref(), Some("2"));
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn concurrent_creation_publishes_one_secret() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-concurrent-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        let barrier = std::sync::Arc::new(std::sync::Barrier::new(8));
        let mut handles = Vec::new();
        for index in 0..8 {
            let store = store.clone();
            let barrier = barrier.clone();
            handles.push(std::thread::spawn(move || {
                barrier.wait();
                let plain = format!("value-{index}");
                let sealed = store.encrypt(&plain).unwrap();
                (plain, sealed)
            }));
        }
        let sealed: Vec<(String, String)> = handles
            .into_iter()
            .map(|handle| handle.join().unwrap())
            .collect();

        let secret = fs::read(dir.join(SECRET_FILE)).unwrap();
        validate_secret(&secret).unwrap();
        let expected = fingerprint(&key_from_secret(&secret).key);
        for (plain, envelope) in &sealed {
            let rest = envelope.strip_prefix(SYSTEM_PREFIX).unwrap();
            let parts: Vec<&str> = rest.split(':').collect();
            assert_eq!(parts.len(), 3);
            assert_eq!(parts[0], "env");
            assert_eq!(parts[1], expected);
            assert_eq!(store.decrypt(envelope).unwrap(), plain.as_str());
        }
        // Exactly one secret was published and no temporary files were left behind.
        assert_no_publication_leftovers(&dir);
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn exclusive_publish_keeps_first_writer() {
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-exclusive-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join(SECRET_FILE);
        let barrier = std::sync::Arc::new(std::sync::Barrier::new(16));
        let mut handles = Vec::new();
        for index in 0..16 {
            let path = path.clone();
            let barrier = barrier.clone();
            handles.push(std::thread::spawn(move || {
                barrier.wait();
                // Valid length so the winner is adopted as `Published`, not quarantined.
                let secret = candidate(index);
                write_private_exclusive(&path, secret.as_bytes()).unwrap();
            }));
        }
        for handle in handles {
            handle.join().unwrap();
        }
        let winner = fs::read(&path).unwrap();
        assert!(
            (0..16).any(|index| winner.as_slice() == candidate(index).as_bytes()),
            "unexpected secret: {:?}",
            String::from_utf8_lossy(&winner)
        );
        // No losing candidate and no temporary file was left behind.
        assert_no_publication_leftovers(&dir);
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn publish_without_link_keeps_first_writer() {
        // Filesystems without hard links publish through a lock + rename; winner-take-all must
        // hold there too, otherwise a loser would encrypt with a key that is not on disk.
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-claim-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join(SECRET_FILE);
        let barrier = std::sync::Arc::new(std::sync::Barrier::new(16));
        let mut handles = Vec::new();
        for index in 0..16 {
            let dir = dir.clone();
            let path = path.clone();
            let barrier = barrier.clone();
            handles.push(std::thread::spawn(move || {
                let tmp = dir.join(format!("claim-tmp-{index}"));
                let secret = candidate(index);
                write_tmp_private(&tmp, secret.as_bytes()).unwrap();
                let link_error =
                    std::io::Error::new(std::io::ErrorKind::Unsupported, "no hard links");
                // Force the lock + install path: with a working `hard_link` the first thread's
                // retry would succeed and the non-replacing install would never run.
                let unsupported = |_: &Path, _: &Path| -> std::io::Result<()> {
                    Err(std::io::Error::new(
                        std::io::ErrorKind::Unsupported,
                        "hard links are unavailable in this test",
                    ))
                };
                barrier.wait();
                publish_without_link_with(&path, &tmp, &link_error, &mut || {}, &unsupported)
                    .unwrap();
                let _ = fs::remove_file(&tmp);
            }));
        }
        for handle in handles {
            handle.join().unwrap();
        }
        let winner = fs::read(&path).unwrap();
        assert!(
            (0..16).any(|index| winner.as_slice() == candidate(index).as_bytes()),
            "unexpected secret: {:?}",
            String::from_utf8_lossy(&winner)
        );
        // The complete temporary file is renamed into place; only the unlocked lock file may
        // remain, and no temporary files are left behind.
        assert_no_publication_leftovers(&dir);
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn publish_without_link_preserves_existing_target() {
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-claim-existing-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join(SECRET_FILE);
        let first = candidate(9);
        let second = candidate(10);
        fs::write(&path, first.as_bytes()).unwrap();
        let tmp = dir.join("claim-tmp");
        write_tmp_private(&tmp, second.as_bytes()).unwrap();
        let link_error = std::io::Error::new(std::io::ErrorKind::Unsupported, "no hard links");
        publish_without_link(&path, &tmp, &link_error).unwrap();
        assert_eq!(fs::read(&path).unwrap(), first.as_bytes());
        assert!(
            tmp.exists(),
            "loser's temporary file is left for its caller"
        );
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn publish_without_link_replaces_empty_claim_after_crash() {
        // A crash between the old claim and rename left a zero-length `credential-secret`.
        // Publication must replace it instead of failing forever on an unreadable secret.
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-claim-crash-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join(SECRET_FILE);
        fs::write(&path, b"").unwrap();
        let tmp = dir.join("crashed-tmp");
        let secret = candidate(0);
        write_tmp_private(&tmp, secret.as_bytes()).unwrap();
        let link_error = std::io::Error::new(std::io::ErrorKind::Unsupported, "no hard links");
        // Simulate the filesystem that got us into the fallback: with a real `hard_link` the
        // retry inside the fallback would succeed and this would no longer test the rename.
        let unsupported = |_: &Path, _: &Path| -> std::io::Result<()> {
            Err(std::io::Error::new(
                std::io::ErrorKind::Unsupported,
                "hard links are unavailable in this test",
            ))
        };
        publish_without_link_with(&path, &tmp, &link_error, &mut || {}, &unsupported).unwrap();
        assert_eq!(fs::read(&path).unwrap(), secret.as_bytes());
        assert!(!tmp.exists(), "the complete file was renamed into place");
        assert_no_publication_leftovers(&dir);
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn publish_without_link_ignores_unheld_lock_file() {
        // A creator that crashed after creating the lock file left it behind. The OS released
        // its advisory lock, so the leftover file must not block publication forever.
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-crashed-lock-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join(SECRET_FILE);
        let lock = secret_lock_path(&path);
        fs::write(&lock, b"crashed-creator").unwrap();
        let tmp = dir.join("crashed-lock-tmp");
        let secret = candidate(4);
        write_tmp_private(&tmp, secret.as_bytes()).unwrap();
        let link_error = std::io::Error::new(std::io::ErrorKind::Unsupported, "no hard links");
        let unsupported = |_: &Path, _: &Path| -> std::io::Result<()> {
            Err(std::io::Error::new(
                std::io::ErrorKind::Unsupported,
                "hard links are unavailable in this test",
            ))
        };
        publish_without_link_with(&path, &tmp, &link_error, &mut || {}, &unsupported).unwrap();
        assert_eq!(fs::read(&path).unwrap(), secret.as_bytes());
        assert!(lock.exists(), "the lock file is left in place, unlocked");
        assert_no_publication_leftovers(&dir);
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn publish_without_link_waits_for_live_lock() {
        // A live creator holds the advisory lock for a moment; publication must wait for it
        // instead of overwriting the target or failing.
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-live-lock-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join(SECRET_FILE);
        let lock_path = secret_lock_path(&path);
        let (locked_tx, locked_rx) = std::sync::mpsc::channel();
        let holder = {
            let lock_path = lock_path.clone();
            std::thread::spawn(move || {
                let file = open_secret_lock(&lock_path).unwrap();
                assert!(
                    file.try_lock().is_ok(),
                    "test holder could not take the lock"
                );
                locked_tx.send(()).unwrap();
                std::thread::sleep(Duration::from_millis(50));
                drop(file);
            })
        };
        locked_rx.recv().unwrap();
        let tmp = dir.join("live-lock-tmp");
        let secret = candidate(5);
        write_tmp_private(&tmp, secret.as_bytes()).unwrap();
        let link_error = std::io::Error::new(std::io::ErrorKind::Unsupported, "no hard links");
        publish_without_link(&path, &tmp, &link_error).unwrap();
        holder.join().unwrap();
        assert_eq!(fs::read(&path).unwrap(), secret.as_bytes());
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn exclusive_publish_replaces_empty_placeholder() {
        // Same crash residue, but published through the main (hard_link first) path: the
        // zero-length placeholder must be dropped so the link can land.
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-exclusive-placeholder-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join(SECRET_FILE);
        fs::write(&path, b"").unwrap();
        let secret = candidate(3);
        write_private_exclusive(&path, secret.as_bytes()).unwrap();
        assert_eq!(fs::read(&path).unwrap(), secret.as_bytes());
        assert_no_publication_leftovers(&dir);
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn reader_treats_empty_secret_as_absent() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-empty-read-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        fs::write(dir.join(SECRET_FILE), b"").unwrap();
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        // A reader that hits the placeholder must see "not published", not a hard invalid-key
        // error, so a later publication can recover.
        let error = match store.key_material(false) {
            Ok(_) => panic!("an empty credential-secret must not yield a key"),
            Err(error) => error,
        };
        assert!(
            error.message.contains("no accessible key"),
            "unexpected error: {}",
            error.message
        );
        // Plaintext values never need the key.
        assert_eq!(store.decrypt("plain").unwrap(), "plain");
        // Encrypting heals the placeholder and publishes a usable key.
        let sealed = store.encrypt("value").unwrap();
        assert!(sealed.starts_with(SYSTEM_PREFIX));
        let secret = fs::read(dir.join(SECRET_FILE)).unwrap();
        validate_secret(&secret).unwrap();
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn unreadable_container_is_not_treated_as_absent() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        clear_secret_env();

        // A directory at the container path fails with EISDIR, not NotFound.
        let dir = temp_dir("container-eisdir");
        fs::create_dir(dir.join("credentials.json")).unwrap();
        fs::write(dir.join(SECRET_FILE), b"").unwrap();
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        let error = store.encrypt("value").unwrap_err();
        assert!(
            error.message.contains("read ") && error.message.contains("credentials.json"),
            "unreadable container must be reported, got: {}",
            error.message
        );
        assert_eq!(
            fs::read(dir.join(SECRET_FILE)).unwrap(),
            b"",
            "a failed container read must not publish a replacement key"
        );
        let _ = fs::remove_dir_all(dir);

        // Invalid UTF-8 is a read failure too, not an empty container.
        let dir = temp_dir("container-utf8");
        fs::write(dir.join("credentials.json"), [0xff, 0xfe]).unwrap();
        fs::write(dir.join(SECRET_FILE), b"").unwrap();
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        let error = store.encrypt("value").unwrap_err();
        assert!(
            error.message.contains("read "),
            "invalid UTF-8 must be reported, got: {}",
            error.message
        );
        assert_eq!(fs::read(dir.join(SECRET_FILE)).unwrap(), b"");
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn unreadable_credential_source_is_not_ignored() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        clear_secret_env();
        let dir = temp_dir("source-eisdir");
        // A directory at the marker path cannot be read as text.
        fs::create_dir(dir.join(SOURCE_FILE)).unwrap();
        fs::write(dir.join(SECRET_FILE), b"").unwrap();
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        let error = store.encrypt("value").unwrap_err();
        assert!(
            error.message.contains("credential-source"),
            "unreadable credential-source must be reported, got: {}",
            error.message
        );
        assert_eq!(fs::read(dir.join(SECRET_FILE)).unwrap(), b"");
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn encrypted_container_without_secret_refuses_republish() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        clear_secret_env();
        let records = [
            // v1 legacy: not covered by the env/os source checks, still depends on the key.
            "enc:v1:AAAA.BBBB.CCCC".to_string(),
            format!("{SYSTEM_PREFIX}env:0123456789abcdef01234567:AAAA.BBBB.CCCC"),
        ];
        for record in records {
            let dir = temp_dir("enc-refuse");
            fs::write(
                dir.join("credentials.json"),
                format!("{{\"k\":\"{record}\"}}"),
            )
            .unwrap();
            let store = CredentialStore {
                path: dir.join("credentials.json"),
            };
            let error = store.encrypt("value").unwrap_err();
            assert!(
                error.message.contains("refusing to publish"),
                "record {record} must block republish, got: {}",
                error.message
            );
            assert!(error.message.contains(SECRET_FILE));
            assert!(
                !dir.join(SECRET_FILE).exists(),
                "no replacement secret may be written for {record}"
            );
            let _ = fs::remove_dir_all(dir);
        }
    }

    #[test]
    fn empty_secret_with_encrypted_container_refuses_republish() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        clear_secret_env();
        let dir = temp_dir("empty-enc-refuse");
        fs::write(
            dir.join("credentials.json"),
            format!("{{\"k\":\"{SYSTEM_PREFIX}env:0123456789abcdef01234567:AAAA.BBBB.CCCC\"}}"),
        )
        .unwrap();
        fs::write(dir.join(SECRET_FILE), b"").unwrap();
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        let error = store.encrypt("value").unwrap_err();
        assert!(
            error.message.contains("refusing to publish"),
            "got: {}",
            error.message
        );
        assert_eq!(
            fs::read(dir.join(SECRET_FILE)).unwrap(),
            b"",
            "the crash placeholder must not be replaced while ciphertext exists"
        );
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn self_heal_backs_up_an_unusable_secret() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        clear_secret_env();
        let dir = temp_dir("invalid-backup");
        let secret_path = dir.join(SECRET_FILE);
        fs::write(&secret_path, b"short").unwrap();
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        // The container is absent, so no ciphertext depends on the broken file: heal it.
        let sealed = store.encrypt("value").unwrap();
        assert!(sealed.starts_with(SYSTEM_PREFIX));
        validate_secret(&fs::read(&secret_path).unwrap()).unwrap();
        let backups: Vec<PathBuf> = fs::read_dir(&dir)
            .unwrap()
            .filter_map(|entry| {
                let path = entry.unwrap().path();
                let name = path.file_name()?.to_string_lossy().into_owned();
                (name.contains(".invalid-") && name.ends_with(".bak")).then_some(path)
            })
            .collect();
        assert_eq!(backups.len(), 1, "expected exactly one .invalid backup");
        assert_eq!(fs::read(&backups[0]).unwrap(), b"short");
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn reader_reports_unusable_secret_with_path() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        clear_secret_env();
        let dir = temp_dir("unusable-reader");
        let secret_path = dir.join(SECRET_FILE);
        fs::write(&secret_path, b"short").unwrap();
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        let error = match store.key_material(false) {
            Err(error) => error,
            Ok(_) => panic!("an unusable secret must not yield key material"),
        };
        assert!(
            error.message.contains("must be 32"),
            "got: {}",
            error.message
        );
        assert!(
            error.message.contains(&secret_path.display().to_string()),
            "the error must name the file, got: {}",
            error.message
        );
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn fallback_lock_adopts_concurrent_link_publisher() {
        // Deterministic coverage of the window after the fallback's re-check and before its
        // install. The hook below parks the fallback exactly there; a main-path publisher then
        // hard_links a complete key (it does not take the lock). The fallback's install must
        // fail closed and adopt that key instead of renaming over it.
        let dir = temp_dir("fallback-adopt");
        let path = dir.join(SECRET_FILE);
        let link_error = std::io::Error::new(std::io::ErrorKind::Unsupported, "no hard links");
        let loser_tmp = dir.join("loser-tmp");
        write_tmp_private(&loser_tmp, candidate(0).as_bytes()).unwrap();
        let winner = candidate(1);

        let (locked_tx, locked_rx) = std::sync::mpsc::channel::<()>();
        let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
        let fallback = {
            let path = path.clone();
            std::thread::spawn(move || {
                let mut hook = || {
                    locked_tx.send(()).unwrap();
                    release_rx.recv().unwrap();
                };
                // A link that always fails keeps this publisher on the lock + install path; a
                // real `hard_link` would adopt the winner in the retry and never install.
                let unsupported = |_: &Path, _: &Path| -> std::io::Result<()> {
                    Err(std::io::Error::new(
                        std::io::ErrorKind::Unsupported,
                        "hard links are unavailable in this test",
                    ))
                };
                publish_without_link_with(&path, &loser_tmp, &link_error, &mut hook, &unsupported)
            })
        };
        locked_rx.recv().unwrap();
        // The lock-free main path publishes a complete secret while the fallback holds the lock.
        let winner_tmp = dir.join("winner-tmp");
        write_tmp_private(&winner_tmp, winner.as_bytes()).unwrap();
        fs::hard_link(&winner_tmp, &path).unwrap();
        let _ = fs::remove_file(&winner_tmp);
        release_tx.send(()).unwrap();
        fallback.join().unwrap().unwrap();
        assert_eq!(
            fs::read(&path).unwrap(),
            winner.as_bytes(),
            "the fallback overwrote a concurrent link publisher"
        );
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn fallback_renames_when_link_is_unsupported() {
        let dir = temp_dir("fallback-rename");
        let path = dir.join(SECRET_FILE);
        // Crash placeholder: publication must move it aside and rename the complete file in.
        fs::write(&path, b"").unwrap();
        let tmp = dir.join("rename-tmp");
        let secret = candidate(2);
        write_tmp_private(&tmp, secret.as_bytes()).unwrap();
        let link_error = std::io::Error::new(std::io::ErrorKind::Unsupported, "no hard links");
        let unsupported = |_: &Path, _: &Path| -> std::io::Result<()> {
            Err(std::io::Error::new(
                std::io::ErrorKind::Unsupported,
                "hard links are unavailable in this test",
            ))
        };
        publish_without_link_with(&path, &tmp, &link_error, &mut || {}, &unsupported).unwrap();
        assert_eq!(fs::read(&path).unwrap(), secret.as_bytes());
        assert!(!tmp.exists(), "the complete file was renamed into place");
        assert_no_publication_leftovers(&dir);
        let _ = fs::remove_dir_all(dir);
    }

    const CHILD_DIR_ENV: &str = "ZCODE_CREDSEC_CHILD_DIR";
    const CHILD_INDEX_ENV: &str = "ZCODE_CREDSEC_CHILD_INDEX";
    const CHILD_TEST_NAME: &str = "credsec::tests::cross_process_winner_take_all";

    fn wait_for_file(path: &Path, deadline: Instant, what: &str) {
        while !path.exists() {
            assert!(
                Instant::now() < deadline,
                "timed out waiting for the {what} marker at {}",
                path.display()
            );
            std::thread::sleep(Duration::from_millis(2));
        }
    }

    #[test]
    fn cross_process_winner_take_all() {
        // Child mode: start together, run the same publish-then-re-read decision the production
        // path uses (`publish_private_secret`), record the key this process would encrypt with,
        // and only exit once both children have recorded theirs.
        if let (Ok(dir), Ok(index)) = (std::env::var(CHILD_DIR_ENV), std::env::var(CHILD_INDEX_ENV))
        {
            let dir = PathBuf::from(dir);
            let index: usize = index.parse().unwrap();
            let store = CredentialStore {
                path: dir.join("credentials.json"),
            };
            let deadline = Instant::now() + Duration::from_secs(30);
            wait_for_file(&dir.join("go"), deadline, "start");
            // `publish_private_secret` publishes a candidate and then re-reads the target; the
            // value it returns is the key the caller uses to encrypt, not the discarded
            // candidate. This is the decision under test.
            let secret = store.publish_private_secret().unwrap();
            fs::write(
                dir.join(format!("result-{index}")),
                URL_SAFE_NO_PAD.encode(&secret),
            )
            .unwrap();
            fs::write(dir.join(format!("published-{index}")), b"1").unwrap();
            // Barrier: do not let a child finish before its peer has also published.
            wait_for_file(
                &dir.join(format!("published-{}", 1 - index)),
                deadline,
                "peer",
            );
            return;
        }

        let exe = match std::env::current_exe() {
            Ok(exe) => exe,
            Err(error) => {
                eprintln!(
                    "[credsec] skipping cross-process test: cannot locate test binary: {error}"
                );
                return;
            }
        };
        for round in 0..3 {
            let dir = temp_dir(&format!("xproc-{round}"));
            let mut children = Vec::new();
            let mut spawn_failed = false;
            for index in 0..2 {
                match std::process::Command::new(&exe)
                    .arg(CHILD_TEST_NAME)
                    .env(CHILD_DIR_ENV, &dir)
                    .env(CHILD_INDEX_ENV, index.to_string())
                    .stdout(std::process::Stdio::null())
                    .stderr(std::process::Stdio::piped())
                    .spawn()
                {
                    Ok(child) => children.push(child),
                    Err(error) => {
                        // Sandboxes that forbid exec make this test meaningless; skip instead of
                        // panicking or leaving a half-started child behind.
                        eprintln!(
                            "[credsec] skipping cross-process test: cannot spawn child: {error}"
                        );
                        spawn_failed = true;
                        break;
                    }
                }
            }
            // Release any child that did start so it does not wait for its deadline.
            let _ = fs::write(dir.join("go"), b"go");
            if spawn_failed {
                for mut child in children {
                    let _ = child.kill();
                    let _ = child.wait();
                }
                let _ = fs::remove_dir_all(&dir);
                return;
            }
            for (index, child) in children.into_iter().enumerate() {
                let output = child.wait_with_output().unwrap();
                assert!(
                    output.status.success(),
                    "cross-process child {index} failed: {}",
                    String::from_utf8_lossy(&output.stderr)
                );
            }
            let mut results = Vec::new();
            for index in 0..2 {
                let result_path = dir.join(format!("result-{index}"));
                results.push(fs::read_to_string(&result_path).unwrap_or_else(|error| {
                    panic!(
                        "child {index} left no result at {}: {error}",
                        result_path.display()
                    )
                }));
            }
            assert_eq!(
                results[0], results[1],
                "round {round}: the two processes decided on different keys"
            );
            let on_disk = URL_SAFE_NO_PAD.encode(fs::read(dir.join(SECRET_FILE)).unwrap());
            assert_eq!(
                results[0], on_disk,
                "round {round}: a process decided on a key that is not on disk"
            );
            let _ = fs::remove_dir_all(dir);
        }
    }

    #[test]
    fn concurrent_publication_never_exposes_an_empty_secret() {
        // Deterministic crash-timing test. The previous version could never fail: publication
        // never created an empty target, so observing only complete files proved nothing.
        //
        // Hold a publisher exactly where it has decided a zero-length placeholder is permanent.
        // While it is parked, another publisher atomically installs a complete secret. On
        // release the first publisher must discover/adopt that secret, not unlink it and
        // install its own key (which would leave the live key's ciphertext undecryptable).
        for round in 0..8 {
            let dir = std::env::temp_dir().join(format!(
                "zcode-credsec-observer-{}-{}-{round}",
                std::process::id(),
                rand::random::<u32>()
            ));
            fs::create_dir_all(&dir).unwrap();
            let path = dir.join(SECRET_FILE);
            fs::write(&path, b"").unwrap();

            let (observed_tx, observed_rx) = std::sync::mpsc::channel::<()>();
            let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
            let inspector = {
                let path = path.clone();
                std::thread::spawn(move || {
                    let mut hook = || {
                        observed_tx.send(()).unwrap();
                        release_rx.recv().unwrap();
                    };
                    inspect_existing_with(&path, &mut hook).unwrap()
                })
            };

            observed_rx.recv().unwrap();
            let winner = candidate(round);
            let racer_tmp = dir.join("racer-tmp");
            write_tmp_private(&racer_tmp, winner.as_bytes()).unwrap();
            fs::rename(&racer_tmp, &path).unwrap();
            release_tx.send(()).unwrap();

            let observed = inspector.join().unwrap();
            assert!(
                matches!(observed, ExistingSecret::Published),
                "round {round}: the concurrently published secret was not discovered: {observed:?}"
            );
            assert_eq!(
                fs::read(&path).unwrap(),
                winner.as_bytes(),
                "round {round}: the concurrent complete secret was destroyed"
            );

            // Publication must adopt it rather than replace it.
            let loser_tmp = dir.join("loser-tmp");
            write_tmp_private(&loser_tmp, candidate(round + 100).as_bytes()).unwrap();
            link_or_publish(&path, &loser_tmp).unwrap();
            assert_eq!(
                fs::read(&path).unwrap(),
                winner.as_bytes(),
                "round {round}: publication replaced a live secret"
            );
            let _ = fs::remove_file(&loser_tmp);
            let _ = fs::remove_dir_all(dir);
        }
    }

    #[test]
    fn os_records_ignore_private_secret() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        let dir = std::env::temp_dir().join(format!(
            "zcode-credsec-os-priority-{}-{}",
            std::process::id(),
            rand::random::<u32>()
        ));
        fs::create_dir_all(&dir).unwrap();
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET");
        std::env::remove_var("ZCODE_CREDENTIAL_SECRET_FILE");
        // Both a private env secret and an OS ciphertext exist; the OS ciphertext wins.
        fs::write(dir.join(SECRET_FILE), "0123456789abcdef0123456789abcdef").unwrap();
        fs::write(
            dir.join("credentials.json"),
            format!("{{\"k\":\"{SYSTEM_PREFIX}os:0123456789abcdef01234567:AAAA.BBBB.CCCC\"}}"),
        )
        .unwrap();
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        match store.key_material(false) {
            Ok(key) => assert_eq!(key.source, "os"),
            Err(error) => {
                // Without an OS store the loader must still choose the OS source instead of
                // falling back to the private `credential-secret` (which would report a
                // source change and make every os record unreadable).
                #[cfg(not(target_os = "windows"))]
                assert!(
                    error
                        .message
                        .contains("OS credential store is not supported"),
                    "unexpected error: {}",
                    error.message
                );
                #[cfg(target_os = "windows")]
                assert!(
                    !error.message.contains("source changed"),
                    "unexpected error: {}",
                    error.message
                );
            }
        }
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn plaintext_values_containing_enc_do_not_block_publication() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        clear_secret_env();
        let dir = temp_dir("literal-enc");
        fs::write(
            dir.join("credentials.json"),
            r#"{"enc:hint":"use enc: inside plaintext","k":"plain"}"#,
        )
        .unwrap();
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        // A key/value that merely contains the literal text `enc:` is not ciphertext, so the
        // store may publish a fresh key instead of permanently refusing.
        let sealed = store.encrypt("value").unwrap();
        assert!(sealed.starts_with(SYSTEM_PREFIX));
        validate_secret(&fs::read(dir.join(SECRET_FILE)).unwrap()).unwrap();
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn damaged_container_refuses_to_publish() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        clear_secret_env();
        let dir = temp_dir("damaged-container");
        fs::write(dir.join("credentials.json"), b"{\"k\":").unwrap();
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        let error = store.encrypt("value").unwrap_err();
        assert!(
            error.message.contains("damaged") && error.message.contains("cannot be determined"),
            "a damaged container must be reported as undecidable, got: {}",
            error.message
        );
        assert!(
            !dir.join(SECRET_FILE).exists(),
            "no replacement key may be published for an unparsable container"
        );
        let _ = fs::remove_dir_all(dir);
    }

    #[cfg(unix)]
    #[test]
    fn loosely_permissioned_secret_is_rejected() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        clear_secret_env();
        let dir = temp_dir("loose-secret");
        let secret = dir.join(SECRET_FILE);
        // A valid-length key, so the rejection below can only come from the mode check.
        fs::write(&secret, candidate(1).as_bytes()).unwrap();
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&secret, fs::Permissions::from_mode(0o644)).unwrap();
        }
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        let error = match store.key_material(false) {
            Err(error) => error,
            Ok(_) => panic!("a world-readable secret must not yield key material"),
        };
        assert!(
            error.message.contains("must be 32") && error.message.contains("private"),
            "a group/other-readable key must not be used, got: {}",
            error.message
        );
        let _ = fs::remove_dir_all(dir);
    }

    #[cfg(unix)]
    fn make_fifo(path: &Path) {
        use std::ffi::CString;
        use std::os::unix::ffi::OsStrExt;
        let path = CString::new(path.as_os_str().as_bytes()).unwrap();
        let result = unsafe { libc::mkfifo(path.as_ptr(), 0o600) };
        assert_eq!(
            result,
            0,
            "mkfifo failed: {}",
            std::io::Error::last_os_error()
        );
    }

    #[cfg(unix)]
    fn assert_returns_quickly<T: Send + 'static>(
        operation: impl FnOnce() -> T + Send + 'static,
    ) -> T {
        let (sender, receiver) = std::sync::mpsc::channel();
        std::thread::spawn(move || {
            let _ = sender.send(operation());
        });
        receiver
            .recv_timeout(Duration::from_secs(5))
            .expect("credential file read blocked on a non-regular file")
    }

    #[cfg(unix)]
    #[test]
    fn fifo_secret_is_rejected_without_blocking() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        clear_secret_env();
        let dir = temp_dir("fifo-secret");
        make_fifo(&dir.join(SECRET_FILE));
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        let reader = store.clone();
        let result = assert_returns_quickly(move || reader.read_managed_secret());
        assert!(matches!(result.unwrap(), ManagedSecret::Invalid));
        let _ = fs::remove_dir_all(dir);
    }

    #[cfg(unix)]
    #[test]
    fn fifo_container_is_rejected_without_blocking() {
        let _guard = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        clear_secret_env();
        let dir = temp_dir("fifo-container");
        make_fifo(&dir.join("credentials.json"));
        let store = CredentialStore {
            path: dir.join("credentials.json"),
        };
        let reader = store.clone();
        let error = assert_returns_quickly(move || reader.encrypt("value")).unwrap_err();
        assert!(
            error.message.contains("not a regular file"),
            "got: {}",
            error.message
        );
        let _ = fs::remove_dir_all(dir);
    }

    #[test]
    fn quarantined_valid_key_is_preserved_for_recovery() {
        let dir = temp_dir("key-recovery");
        let path = dir.join(SECRET_FILE);
        let quarantined = candidate(30);
        let recreated = candidate(31);
        fs::write(&path, quarantined.as_bytes()).unwrap();
        restrict_private(&path);
        // Simulate another publisher recreating the target after we moved the key aside.
        let mut recreate = || {
            fs::write(&path, recreated.as_bytes()).unwrap();
        };
        let error = take_unusable_secret_with(&path, &mut recreate).unwrap_err();
        let message = error.to_string();
        assert!(
            message.contains("preserved at") && message.contains(".key-recovery-"),
            "the recovery location must be reported, got: {message}"
        );
        assert_eq!(fs::read(&path).unwrap(), recreated.as_bytes());
        let recovery: Vec<PathBuf> = fs::read_dir(&dir)
            .unwrap()
            .filter_map(|entry| {
                let path = entry.unwrap().path();
                let name = path.file_name()?.to_string_lossy().into_owned();
                (name.contains(".key-recovery-") && name.ends_with(".bak")).then_some(path)
            })
            .collect();
        assert_eq!(recovery.len(), 1, "expected exactly one recovery file");
        assert_eq!(fs::read(&recovery[0]).unwrap(), quarantined.as_bytes());
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            assert_eq!(
                fs::metadata(&recovery[0]).unwrap().permissions().mode() & 0o777,
                0o600,
                "a recovered key must stay owner-only"
            );
        }
        let _ = fs::remove_dir_all(dir);
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn network_and_fuse_mount_magics_are_rejected() {
        assert_eq!(forbidden_mount_kind(0x0000_6969), Some("NFS"));
        assert_eq!(forbidden_mount_kind(0xFF53_4D42), Some("CIFS"));
        assert_eq!(forbidden_mount_kind(0xFE53_4D42), Some("SMB2"));
        assert_eq!(forbidden_mount_kind(0x0000_517B), Some("SMB"));
        assert_eq!(forbidden_mount_kind(0x6573_5546), Some("FUSE"));
        assert_eq!(forbidden_mount_kind(0x0102_1994), None); // tmpfs
        assert_eq!(forbidden_mount_kind(0xEF53), None); // ext4
    }
}
