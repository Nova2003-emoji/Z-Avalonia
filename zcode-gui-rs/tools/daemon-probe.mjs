#!/usr/bin/env node
/**
 * daemon-probe.mjs — probe the real ZCode daemon over /ws using the binary
 * ChannelClient protocol (13-byte header + VSBuffer tagged serialization).
 *
 * Usage: node daemon-probe.mjs [probe...]   probes: hello, setting, oauth, model,
 *        task-groups, project, agent-hello, sessions, client-config
 */
import fs from 'node:fs';
import crypto from 'node:crypto';
import os from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
// ws comes from the daemon runtime (read-only reuse); fall back to local node_modules
const WS_CANDIDATES = [
  '~/.zcode/server/releases/<version>/runtime/node_modules/ws',
  'ws',
];
let WebSocket = null;
for (const c of WS_CANDIDATES) {
  try { WebSocket = (c.startsWith('/') ? createRequire(import.meta.url)(c) : (await import(c)).default); break; } catch {}
}
if (!WebSocket) throw new Error('ws module not found');

const runDir = path.join(os.homedir(), '.zcode', 'server', 'run');
const status = JSON.parse(fs.readFileSync(path.join(runDir, 'status.json'), 'utf8'));
const token = fs.readFileSync(path.join(runDir, 'ingress-token'), 'utf8').trim();
const PORT = status.port;

// ---------- VSBuffer + tagged serialization (mirrors daemon ../rpc/src/serialization.ts) ----------
class VSBuffer {
  constructor(buf) { this.buffer = buf; this.byteLength = buf.byteLength; }
  static fromString(s) { return new VSBuffer(Buffer.from(s, 'utf8')); }
  static alloc(n) { return new VSBuffer(Buffer.alloc(n)); }
  static concat(list) { return new VSBuffer(Buffer.concat(list.map(b => Buffer.from(b.buffer)))); }
  static wrap(u8) { return new VSBuffer(Buffer.from(u8.buffer, u8.byteOffset, u8.byteLength)); }
  readUInt8(o) { return this.buffer[o]; }
  readUInt32BE(o) { return this.buffer.readUInt32BE(o); }
  writeUInt8(v, o) { this.buffer[o] = v; }
  writeUInt32BE(v, o) { this.buffer.writeUInt32BE(v, o); }
  toString() { return this.buffer.toString('utf8'); }
  set(src, off) { src.buffer.copy(this.buffer, off); }
  slice(a, b) { return new VSBuffer(this.buffer.subarray(a, b)); }
}
const T = { Undefined: 0, String: 1, Buffer: 2, VSBuffer: 3, Array: 4, Object: 5, Int: 6 };
function tag(t) { const b = Buffer.alloc(1); b[0] = t; return b; }
function vqlBytes(value) {
  if (value === 0) return Buffer.from([0]);
  const out = [];
  for (let v = value; v !== 0; v = v >>> 7) out.push(v & 127);
  for (let i = 0; i < out.length - 1; i++) out[i] |= 128;
  return Buffer.from(out);
}
class BufferWriter { constructor() { this.parts = []; } write(b) { this.parts.push(Buffer.isBuffer(b) ? b : Buffer.from(b.buffer)); } get buffer() { return Buffer.concat(this.parts); } }
class BufferReader { constructor(b) { this.b = b.buffer; this.pos = 0; } read(n) { const r = new VSBuffer(this.b.subarray(this.pos, this.pos + n)); this.pos += n; return r; } }
function readIntVQL(r) { let v = 0; for (let n = 0; ; n += 7) { const b = r.read(1).readUInt8(0); v |= (b & 127) << n; if (!(b & 128)) return v; } }
function serialize(w, data) {
  if (data === undefined) { w.write(tag(T.Undefined)); return; }
  if (typeof data === 'string') { const b = Buffer.from(data, 'utf8'); w.write(tag(T.String)); w.write(vqlBytes(b.byteLength)); w.write(b); return; }
  if (data instanceof VSBuffer) { w.write(tag(T.VSBuffer)); w.write(vqlBytes(data.byteLength)); w.write(data.buffer); return; }
  if (data instanceof Uint8Array) { w.write(tag(T.Buffer)); w.write(vqlBytes(data.byteLength)); w.write(Buffer.from(data)); return; }
  if (Array.isArray(data)) { w.write(tag(T.Array)); w.write(vqlBytes(data.length)); for (const el of data) serialize(w, el); return; }
  if (typeof data === 'number' && (data | 0) === data) { w.write(tag(T.Int)); w.write(vqlBytes(data)); return; }
  const b = Buffer.from(JSON.stringify(data), 'utf8'); w.write(tag(T.Object)); w.write(vqlBytes(b.byteLength)); w.write(b);
}
function deserialize(r) {
  const type = r.read(1).readUInt8(0);
  switch (type) {
    case 0: return undefined;
    case 1: return r.read(readIntVQL(r)).toString();
    case 2: return r.read(readIntVQL(r)).buffer;
    case 3: return r.read(readIntVQL(r));
    case 4: { const n = readIntVQL(r); const a = []; for (let i = 0; i < n; i++) a.push(deserialize(r)); return a; }
    case 5: return JSON.parse(r.read(readIntVQL(r)).toString());
    case 6: return readIntVQL(r);
    default: throw new Error('bad tag ' + type);
  }
}
// ---------- 13-byte SocketProtocol framing ----------
function writeProtocolMessage(data) {
  const body = Buffer.isBuffer(data) ? data : Buffer.from(data.buffer ?? data);
  const f = Buffer.alloc(13 + body.byteLength);
  f.writeUInt8(1, 0);           // type Regular
  f.writeUInt32BE(0, 1);        // id (unused on this transport)
  f.writeUInt32BE(0, 5);        // ack
  f.writeUInt32BE(body.byteLength, 9);
  body.copy(f, 13);
  return f;
}
// ---------- ChannelClient over the framed socket ----------
class ChannelClient {
  constructor(ws) {
    this.ws = ws; this.buf = Buffer.alloc(0);
    this.handlers = new Map(); this.nextId = 0; this.initialized = false; this._initWait = [];
    this.events = new Map(); // id -> callback
    ws.on('message', (raw) => this.onData(Buffer.isBuffer(raw) ? raw : Buffer.from(raw)));
  }
  onData(chunk) {
    this.buf = Buffer.concat([this.buf, chunk]);
    for (;;) {
      if (this.buf.length < 13) return;
      const len = this.buf.readUInt32BE(9);
      if (this.buf.length < 13 + len) return;
      const body = this.buf.subarray(13, 13 + len);
      this.buf = this.buf.subarray(13 + len);
      const r = new BufferReader(new VSBuffer(body));
      let header, payload;
      try { header = deserialize(r); payload = r.pos < r.b.byteLength ? deserialize(r) : undefined; } catch (e) { console.error('[probe] frame decode failed', e.message, body.toString('hex').slice(0, 120)); continue; }
      const type = header[0];
      if (type === 200) { this.initialized = true; for (const fn of this._initWait) fn(); this._initWait = []; continue; }
      const id = header[1];
      const h = this.handlers.get(id);
      if (h) { this.handlers.delete(id); h(type, payload); }
      const ev = this.events.get(id);
      if (ev && type === 204) ev(payload);
    }
  }
  whenInit() { if (this.initialized) return Promise.resolve(); return new Promise(res => this._initWait.push(res)); }
  request(channel, method, arg) {
    const id = this.nextId++;
    return new Promise((resolve, reject) => {
      const timeout = setTimeout(() => { this.handlers.delete(id); reject(new Error('timeout ' + channel + '.' + method)); }, 15000);
      this.handlers.set(id, (type, data) => {
        clearTimeout(timeout);
        if (type === 201) resolve(data);
        else if (type === 202) { const e = new Error(data?.message || 'rpc error'); Object.assign(e, data || {}); reject(e); }
        else if (type === 203) reject(Object.assign(new Error('error-obj'), { data }));
        else reject(new Error('unexpected type ' + type + ' data=' + JSON.stringify(data)?.slice(0, 300)));
      });
      const w = new BufferWriter();
      serialize(w, [100, id, channel, method]);
      // daemon's ProxyChannel.fromService.call does target.apply(handler, args||[]) —
      // args must be an ARRAY whose elements become the service method's positional params.
      serialize(w, arg === undefined ? undefined : [arg]);
      const f = writeProtocolMessage(w.buffer);
      if (process.env.PROBE_DEBUG) console.log('[probe] send id=' + id, f.toString('hex'));
      this.ws.send(f);
    });
  }
  listen(channel, event, arg, cb) {
    const id = this.nextId++;
    return new Promise((resolve, reject) => {
      const timeout = setTimeout(() => { this.handlers.delete(id); reject(new Error('timeout listen ' + channel + '.' + event)); }, 15000);
      this.handlers.set(id, (type, data) => {
        clearTimeout(timeout);
        if (type === 201) { this.events.set(id, cb); resolve({ id, dispose: () => { this.events.delete(id); const w = new BufferWriter(); serialize(w, [103, id]); serialize(w, undefined); this.ws.send(writeProtocolMessage(w.buffer)); } }); }
        else { const e = new Error(data?.message || 'listen error'); Object.assign(e, data || {}); reject(e); }
      });
      const w = new BufferWriter();
      serialize(w, [102, id, channel, event]);
      serialize(w, arg);
      this.ws.send(writeProtocolMessage(w.buffer));
    });
  }
}

// ---------- main ----------
const probes = process.argv.slice(2).length ? process.argv.slice(2) : ['hello', 'oauth', 'setting', 'model'];
const ws = new WebSocket(`ws://127.0.0.1:${PORT}/ws?token=${encodeURIComponent(token)}`);
const client = new ChannelClient(ws);

const p = (label, v) => console.log('---', label, '---\n' + (JSON.stringify(v, null, 1) ?? String(v)).slice(0, 3000));

ws.on('open', async () => {
  try {
    await client.whenInit();
    console.log('[probe] ChannelServer Initialize(200) received');

    if (probes.includes('hello')) {
      const hello = await client.request('zcode-agent', 'helloConversationV4');
      p('hello', hello);
      const init = await client.request('zcode-agent', 'initializeConversationV4', {
        kind: 'clientHello', protocolVersion: 3, clientId: process.env.PROBE_CID || 'scap',
        clientKind: 'web', appVersion: '3.19.0-probe', capabilities: {},
      });
      p('clientHello ack', init);
    }
    if (probes.includes('oauth')) {
      p('oauth.restoreCachedSessionState', await client.request('oauth', 'restoreCachedSessionState').catch(e => ({ err: e.message })));
      p('oauth.getAccountAvailability', await client.request('oauth', 'getAccountAvailability').catch(e => ({ err: e.message })));
      p('oauth.getActiveProvider', await client.request('oauth', 'getActiveProvider').catch(e => ({ err: e.message })));
      p('oauth.getWebsiteSession', await client.request('oauth', 'getWebsiteSession').catch(e => ({ err: e.message })));
    }
    if (probes.includes('setting')) {
      p('setting.get', await client.request('setting', 'get').catch(e => ({ err: e.message })));
    }
    if (probes.includes('model')) {
      p('model-selection.getView', await client.request('model-selection', 'getView').catch(e => ({ err: e.message })));
    }
    if (probes.includes('task-groups')) {
      p('task-groups.read', await client.request('task-groups', 'read').catch(e => ({ err: e.message })));
    }
    if (probes.includes('project')) {
      p('project (probe method listProjects)', await client.request('project', 'readTree').catch(e => ({ err: e.message })));
    }
    if (probes.includes('client-config')) {
      p('client-config (probe get)', await client.request('client-config', 'getView').catch(e => ({ err: e.message })));
    }
    if (probes.includes('sessions')) {
      // sessions-index subscribe over zcode-agent
      const ack = await client.request('zcode-agent', 'subscribeSessionsIndexV4', { workspacePath: '/tmp' }).catch(e => ({ err: e.message }));
      p('subscribeSessionsIndexV4 ack', ack);
    }
    if (probes.includes('stream')) {
      // end-to-end: createSession -> listen frames -> subscribe -> sendText -> capture streamed reply
      const WS_PATH = process.env.PROBE_WS || process.env.ZCODE_REPO || '.';
      const CID = process.env.PROBE_CID || 'scap';
      let SID = process.env.PROBE_SID;
      if (!SID) {
        const createAck = await client.request('zcode-agent', 'sendConversationCommandV4', {
          workspacePath: WS_PATH,
          envelope: { commandId: 'cs-' + Date.now(), clientId: CID, sessionId: 'sess_' + crypto.randomUUID(), type: 'createSession', payload: { workspaceId: 'w-' + Date.now(), firstInput: { text: '用三个字回答:直连成功了吗?' } }, issuedAt: Date.now() },
        }).catch(e => ({ err: String(e.message).slice(0, 200), stack: String(e.stack||'').split('\n').slice(0,6) }));
        p('createSession ack', createAck);
        SID = createAck?.result?.sessionId ?? createAck?.sessionId;
        console.log('[probe] created SID =', SID);
      }
      client.listen('zcode-agent', 'onDynamicConversationFrame', { workspacePath: WS_PATH, sessionId: SID }, (f) => {
        console.log('[frame]', JSON.stringify(f).slice(0, 600));
      }).catch(e => console.error('listen err', e.message));
      await new Promise(r => setTimeout(r, 500));
      const sub = await client.request('zcode-agent', 'subscribeConversationV4', { workspacePath: WS_PATH, sessionId: SID, visibility: 'foreground' }).catch(e => ({ err: String(e.message).slice(0, 150) }));
      p('subscribeConversationV4', sub);
      const ack = await client.request('zcode-agent', 'sendConversationCommandV4', {
        workspacePath: WS_PATH,
        envelope: { commandId: 'st-' + Date.now(), clientId: process.env.PROBE_CID || 'scap', sessionId: SID, type: 'sendText', payload: { text: '用三个字回答:直连成功了吗?' }, issuedAt: Date.now() },
      }).catch(e => ({ err: String(e.message).slice(0, 150) }));
      p('sendText ack', ack);
      console.log('[probe] capturing frames for 30s...');
      await new Promise(r => setTimeout(r, 30000));
    }
    console.log('[probe] done');
  } catch (e) {
    console.error('[probe] FAILED', e);
  } finally {
    ws.close(); setTimeout(() => process.exit(0), 300);
  }
});
ws.on('error', (e) => { console.error('[probe] ws error', e.message); process.exit(1); });
