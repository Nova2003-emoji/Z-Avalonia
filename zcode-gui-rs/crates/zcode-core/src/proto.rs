//! VSCode-style binary value serialization + the 13-byte SocketProtocol frame header,
//! ported 1:1 from shell/browser-shim/zcode-shim.js (validated against daemon 3.19.0).
//!
//! Tag types: 0 undefined / 1 string / 2 buffer / 3 vsbuffer / 4 array / 5 object / 6 int
//! (all varints are 7-bit little-endian continuation framing; >32-bit does not occur).

pub const T_UNDEFINED: u8 = 0;
pub const T_STRING: u8 = 1;
pub const T_BUFFER: u8 = 2;
pub const T_VSBUFFER: u8 = 3;
pub const T_ARRAY: u8 = 4;
pub const T_OBJECT: u8 = 5;
pub const T_INT: u8 = 6;

// RPC message types (both directions)
pub const MSG_PROMISE: u8 = 100;
/// Cancels a pending renderer-side promise. The host never receives it today; kept so the
/// protocol table stays complete.
#[allow(dead_code)]
pub const MSG_PROMISE_CANCEL: u8 = 101;
pub const MSG_EVENT_LISTEN: u8 = 102;
pub const MSG_EVENT_DISPOSE: u8 = 103;
pub const MSG_INITIALIZE: u8 = 200;
pub const MSG_PROMISE_SUCCESS: u8 = 201;
pub const MSG_PROMISE_ERROR: u8 = 202;
pub const MSG_PROMISE_ERROR_OBJ: u8 = 203;
pub const MSG_EVENT_FIRE: u8 = 204;
pub const MSG_EVENT_ERROR: u8 = 205;

#[derive(Debug, Clone, PartialEq)]
pub enum Value {
    Undefined,
    String(String),
    Buffer(Vec<u8>),
    /// Nested VSBuffer payload — kept opaque (event args / renderer buffers).
    Nested(Vec<u8>),
    Array(Vec<Value>),
    /// Parsed JSON object. {!__zcodeUint8} resurrects to Buffer on demand via object_to_buffer_input.
    Object(serde_json::Value),
    Int(u32),
}

/// Canonical JSON projection for tests/debug logs: buffers become byte arrays and undefined
/// becomes null, so values that legitimately change representation on the wire (a buffer
/// resurrects as a plain array) still compare equal.
impl serde::Serialize for Value {
    fn serialize<S>(&self, serializer: S) -> Result<S::Ok, S::Error>
    where
        S: serde::Serializer,
    {
        use serde::ser::SerializeSeq;
        match self {
            Value::Undefined => serializer.serialize_unit(),
            Value::String(value) => serializer.serialize_str(value),
            Value::Buffer(bytes) | Value::Nested(bytes) => {
                let mut seq = serializer.serialize_seq(Some(bytes.len()))?;
                for byte in bytes {
                    seq.serialize_element(byte)?;
                }
                seq.end()
            }
            Value::Array(values) => {
                let mut seq = serializer.serialize_seq(Some(values.len()))?;
                for value in values {
                    seq.serialize_element(value)?;
                }
                seq.end()
            }
            Value::Object(value) => value.serialize(serializer),
            Value::Int(value) => serializer.serialize_u32(*value),
        }
    }
}

pub fn write_varint(buf: &mut Vec<u8>, mut v: u32) {
    while {
        let mut b = (v & 0x7f) as u8;
        v >>= 7;
        if v != 0 {
            b |= 0x80;
        }
        buf.push(b);
        v != 0
    } {}
}

pub fn read_varint(buf: &[u8], pos: &mut usize) -> Result<u32, String> {
    let mut shift = 0u32;
    let mut result: u32 = 0;
    loop {
        if *pos >= buf.len() {
            return Err("varint EOF".into());
        }
        let b = buf[*pos];
        *pos += 1;
        result |= ((b & 0x7f) as u32) << shift;
        shift += 7;
        if b & 0x80 == 0 {
            return Ok(result);
        }
        if shift > 28 {
            return Err("varint overflow".into());
        }
    }
}

pub fn serialize_value(buf: &mut Vec<u8>, value: &Value) {
    match value {
        Value::Undefined => buf.push(T_UNDEFINED),
        Value::String(s) => {
            let u8 = s.as_bytes();
            buf.push(T_STRING);
            write_varint(buf, u8.len() as u32);
            buf.extend_from_slice(u8);
        }
        Value::Buffer(b) => {
            buf.push(T_BUFFER);
            write_varint(buf, b.len() as u32);
            buf.extend_from_slice(b);
        }
        Value::Nested(b) => {
            buf.push(T_VSBUFFER);
            write_varint(buf, b.len() as u32);
            buf.extend_from_slice(b);
        }
        Value::Array(items) => {
            buf.push(T_ARRAY);
            write_varint(buf, items.len() as u32);
            for v in items {
                serialize_value(buf, v);
            }
        }
        Value::Int(v) => {
            buf.push(T_INT);
            write_varint(buf, *v);
        }
        Value::Object(json) => {
            // JSON.stringify with the uint8Replacer: Uint8Array slots become {__zcodeUint8:[...]}
            let s = json.to_string();
            let u8 = s.as_bytes();
            buf.push(T_OBJECT);
            write_varint(buf, u8.len() as u32);
            buf.extend_from_slice(u8);
        }
    }
}

/// Re-zip a JSON value: any {!__zcodeUint8:[u8…]} subtree becomes Value::Buffer.
/// Use before feeding Object values into paths that expect real bytes.
pub fn revive_uint8_arrays(v: &serde_json::Value) -> serde_json::Value {
    match v {
        serde_json::Value::Object(map) => {
            if let Some(arr) = map.get("__zcodeUint8").and_then(|x| x.as_array()) {
                return serde_json::Value::Array(arr.clone());
            }
            serde_json::Value::Object(
                map.iter()
                    .map(|(k, v)| (k.clone(), revive_uint8_arrays(v)))
                    .collect(),
            )
        }
        serde_json::Value::Array(items) => {
            serde_json::Value::Array(items.iter().map(revive_uint8_arrays).collect())
        }
        other => other.clone(),
    }
}

/// Maximum nested-array depth accepted by the decoder. Real frames nest only a handful of
/// levels; 64 stays far above that while keeping recursion bounded (renderer-controlled input
/// must not be able to overflow the stack).
const MAX_VALUE_DEPTH: usize = 64;

pub fn deserialize_value(buf: &[u8], pos: &mut usize) -> Result<Value, String> {
    deserialize_value_at(buf, pos, 0)
}

fn deserialize_value_at(buf: &[u8], pos: &mut usize, depth: usize) -> Result<Value, String> {
    if depth > MAX_VALUE_DEPTH {
        return Err("value nesting too deep".into());
    }
    if *pos >= buf.len() {
        return Err("value EOF".into());
    }
    let t = buf[*pos];
    *pos += 1;
    match t {
        T_UNDEFINED => Ok(Value::Undefined),
        T_STRING => {
            let n = read_varint(buf, pos)? as usize;
            let s = buf.get(*pos..*pos + n).ok_or("string EOF")?;
            *pos += n;
            Ok(Value::String(String::from_utf8_lossy(s).into_owned()))
        }
        T_BUFFER => {
            let n = read_varint(buf, pos)? as usize;
            let b = buf.get(*pos..*pos + n).ok_or("buffer EOF")?;
            *pos += n;
            Ok(Value::Buffer(b.to_vec()))
        }
        T_VSBUFFER => {
            let n = read_varint(buf, pos)? as usize;
            let b = buf.get(*pos..*pos + n).ok_or("vsbuffer EOF")?;
            *pos += n;
            Ok(Value::Nested(b.to_vec()))
        }
        T_ARRAY => {
            let n = read_varint(buf, pos)?;
            // Every element needs at least one type byte, so a count larger than the remaining
            // input cannot be valid. Check before parsing: never trust the wire count for
            // with_capacity (an overcommitted allocator may otherwise "succeed" and abort later).
            let remaining = buf.len() - *pos;
            if n as usize > remaining {
                return Err("array count exceeds remaining bytes".into());
            }
            // Grow as elements are actually parsed instead of preallocating from the count.
            let mut items = Vec::new();
            for _ in 0..n {
                items.push(deserialize_value_at(buf, pos, depth + 1)?);
            }
            Ok(Value::Array(items))
        }
        T_OBJECT => {
            let n = read_varint(buf, pos)? as usize;
            let b = buf.get(*pos..*pos + n).ok_or("object EOF")?;
            *pos += n;
            let json: serde_json::Value =
                serde_json::from_slice(b).map_err(|e| format!("json: {e}"))?;
            // top-level {!__zcodeUint8:[…]} resurrects to real bytes (renderer reviver semantics);
            // nested occurrences are revived in place for later passes.
            if json
                .get("__zcodeUint8")
                .and_then(|x| x.as_array())
                .is_some()
            {
                if let serde_json::Value::Array(items) = revive_uint8_arrays(&json) {
                    let bytes: Vec<u8> = items
                        .iter()
                        .filter_map(|x| x.as_u64().map(|n| n as u8))
                        .collect();
                    return Ok(Value::Buffer(bytes));
                }
            }
            Ok(Value::Object(revive_uint8_arrays(&json)))
        }
        T_INT => Ok(Value::Int(read_varint(buf, pos)?)),
        other => Err(format!("bad type byte {other}")),
    }
}

/// The 13-byte SocketProtocol frame header: type:1BE | id:4BE | ack:4BE | dataLen:4BE.
/// One WS message = one complete frame (verified against daemon 3.19.0 — finding #13).
pub fn encode_frame(msg_type: u8, id: u32, ack: u32, payload: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(13 + payload.len());
    out.push(msg_type);
    out.extend_from_slice(&id.to_be_bytes());
    out.extend_from_slice(&ack.to_be_bytes());
    out.extend_from_slice(&(payload.len() as u32).to_be_bytes());
    out.extend_from_slice(payload);
    out
}

/// Decoded frame envelope. Production routing only needs the value list; the header fields
/// are inspected by tests and protocol probes.
#[allow(dead_code)]
pub struct Frame {
    pub msg_type: u8,
    pub id: u32,
    pub ack: u32,
    pub payload: Vec<u8>,
}

/// Split one WS message (== one frame) into header + the two serialized values
/// ([type,id,...] header array and its payload — the renderer uses two independent
/// VSBuffer values per frame, findings #4/#15).
pub fn decode_frame(data: &[u8]) -> Result<(Frame, Vec<Value>), String> {
    if data.len() < 13 {
        return Err("frame shorter than header".into());
    }
    let msg_type = data[0];
    let id = u32::from_be_bytes(data[1..5].try_into().unwrap());
    let ack = u32::from_be_bytes(data[5..9].try_into().unwrap());
    let len = u32::from_be_bytes(data[9..13].try_into().unwrap()) as usize;
    let payload = data[13..]
        .get(..len)
        .ok_or("payload shorter than header claim")?
        .to_vec();
    let mut values = Vec::new();
    let mut rest = data[13..].to_vec();
    while !rest.is_empty() {
        let mut pos = 0usize;
        values.push(deserialize_value(&rest, &mut pos)?);
        rest = rest[pos..].to_vec();
    }
    Ok((
        Frame {
            msg_type,
            id,
            ack,
            payload,
        },
        values,
    ))
}

// ---------- daemon request/listen encoders (SocketProtocol, 13B header) ----------

/// MSG_PROMISE frame: `[100,id,channel,method]` + args. Args are ARRAY-WRAPPED for the daemon's
/// ProxyChannel apply; Undefined/None maps to `[]` so daemon-side default params kick in (#14).
pub fn encode_request(id: u32, channel: &str, method: &str, arg: &Value) -> Vec<u8> {
    let mut payload = Vec::new();
    serialize_value(
        &mut payload,
        &Value::Array(vec![
            Value::Int(MSG_PROMISE as u32),
            Value::Int(id),
            Value::String(channel.into()),
            Value::String(method.into()),
        ]),
    );
    let wire_arg = match arg {
        Value::Undefined => Value::Array(vec![]),
        other => Value::Array(vec![other.clone()]),
    };
    serialize_value(&mut payload, &wire_arg);
    encode_frame(1 /* transport: Regular */, 0, 0, &payload)
}

/// MSG_EVENT_LISTEN frame: `[102,id,channel,event]` + RAW arg (not wrapped — finding #24).
pub fn encode_listen(id: u32, channel: &str, event: &str, arg: &Value) -> Vec<u8> {
    let mut payload = Vec::new();
    serialize_value(
        &mut payload,
        &Value::Array(vec![
            Value::Int(MSG_EVENT_LISTEN as u32),
            Value::Int(id),
            Value::String(channel.into()),
            Value::String(event.into()),
        ]),
    );
    serialize_value(&mut payload, arg);
    encode_frame(1 /* transport: Regular */, 0, 0, &payload)
}

pub fn encode_dispose(id: u32) -> Vec<u8> {
    let mut payload = Vec::new();
    serialize_value(
        &mut payload,
        &Value::Array(vec![Value::Int(MSG_EVENT_DISPOSE as u32), Value::Int(id)]),
    );
    encode_frame(1 /* transport: Regular */, 0, 0, &payload)
}

// ---------- renderer MessagePort frames (NO 13-byte header — back-to-back values) ----------

pub fn decode_values(data: &[u8]) -> Result<Vec<Value>, String> {
    let mut values = Vec::new();
    let mut pos = 0usize;
    while pos < data.len() {
        values.push(deserialize_value(data, &mut pos)?);
    }
    Ok(values)
}

// ---------- serde_json <-> tagged Value ----------

pub fn json_to_value(v: &serde_json::Value) -> Value {
    match v {
        serde_json::Value::Null => Value::Undefined,
        serde_json::Value::Bool(_) => Value::Object(v.clone()), // daemon JSON.parse("true")
        serde_json::Value::Number(n) => {
            if let Some(u) = n.as_u64() {
                if u <= u32::MAX as u64 {
                    return Value::Int(u as u32);
                }
            }
            Value::Object(v.clone())
        }
        serde_json::Value::String(s) => Value::String(s.clone()),
        serde_json::Value::Array(a) => Value::Array(a.iter().map(json_to_value).collect()),
        serde_json::Value::Object(_) => Value::Object(v.clone()),
    }
}

pub fn value_to_json(v: &Value) -> serde_json::Value {
    match v {
        Value::Undefined => serde_json::Value::Null,
        Value::String(s) => serde_json::Value::String(s.clone()),
        Value::Int(i) => serde_json::Value::Number((*i as u64).into()),
        Value::Buffer(b) => serde_json::json!({ "__zcodeUint8": b }),
        Value::Nested(b) => serde_json::json!({ "__zcodeUint8": b }),
        Value::Array(items) => serde_json::Value::Array(items.iter().map(value_to_json).collect()),
        Value::Object(o) => o.clone(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn varint_roundtrip() {
        for v in [0u32, 1, 127, 128, 300, 65535, 100000] {
            let mut b = Vec::new();
            write_varint(&mut b, v);
            assert_eq!(read_varint(&b, &mut 0).unwrap(), v);
        }
    }

    #[test]
    fn values_roundtrip() {
        let vals = vec![
            Value::Undefined,
            Value::String("hello".into()),
            Value::Int(42),
            Value::Buffer(vec![1, 2, 250]),
            Value::Nested(vec![9, 9]),
            Value::Array(vec![
                Value::Int(1),
                Value::String("x".into()),
                Value::Undefined,
            ]),
            // {!__zcodeUint8} resurrects on deserialize (renderer reviver semantics)
            Value::Buffer(vec![3, 4, 5]),
        ];
        let mut buf = Vec::new();
        for v in &vals {
            serialize_value(&mut buf, v);
        }
        let mut pos = 0;
        for want in &vals {
            let got = deserialize_value(&buf, &mut pos).unwrap();
            // {!__zcodeUint8} resurrects to a plain array — compare canonical forms
            let got_json = serde_json::to_string(&got).unwrap();
            let want_json = serde_json::to_string(&want).unwrap();
            assert_eq!(got_json, want_json);
        }
        assert_eq!(pos, buf.len());
    }

    #[test]
    fn frame_roundtrip() {
        let mut payload = Vec::new();
        serialize_value(&mut payload, &Value::Int(1));
        serialize_value(&mut payload, &Value::String("ok".into()));
        let wire = encode_frame(MSG_PROMISE, 7, 3, &payload);
        let (f, values) = decode_frame(&wire).unwrap();
        assert_eq!(f.msg_type, MSG_PROMISE);
        assert_eq!(f.id, 7);
        assert_eq!(f.ack, 3);
        assert_eq!(f.payload, payload);
        assert_eq!(values, vec![Value::Int(1), Value::String("ok".into())]);
    }

    #[test]
    fn rejects_deeply_nested_arrays() {
        // 65 single-element arrays wrapping an int: one level past MAX_VALUE_DEPTH.
        let mut buf = Vec::new();
        for _ in 0..65 {
            buf.push(T_ARRAY);
            write_varint(&mut buf, 1);
        }
        buf.push(T_INT);
        write_varint(&mut buf, 0);
        let mut pos = 0;
        assert!(deserialize_value(&buf, &mut pos).is_err());
    }

    #[test]
    fn rejects_array_count_larger_than_remaining_bytes() {
        // A forged u32::MAX element count with no element bytes behind it must be rejected
        // before any allocation rather than trusted for with_capacity.
        let mut buf = vec![T_ARRAY];
        write_varint(&mut buf, u32::MAX);
        let mut pos = 0;
        assert!(deserialize_value(&buf, &mut pos).is_err());
    }
}
