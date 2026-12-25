// handshake-test.mjs — minimal probe focused on the clientHello arg-shape question.
import fs from 'node:fs';
import { createRequire } from 'node:module';
const req = createRequire(import.meta.url);
const WebSocket = req('~/.zcode/server/releases/<version>/runtime/node_modules/ws');
const token = fs.readFileSync('~/.zcode/server/run/ingress-token', 'utf8').trim();
const status = JSON.parse(fs.readFileSync('~/.zcode/server/run/status.json', 'utf8'));

function tag(t) { return Buffer.from([t]); }
function vql(v) { if (v === 0) return Buffer.from([0]); const o = []; for (let x = v; x !== 0; x >>>= 7) o.push(x & 127); for (let i = 0; i < o.length - 1; i++) o[i] |= 128; return Buffer.from(o); }
function ser(d) {
  if (d === undefined) return tag(0);
  if (typeof d === 'string') return Buffer.concat([tag(1), vql(Buffer.byteLength(d)), Buffer.from(d)]);
  if (Array.isArray(d)) return Buffer.concat([tag(4), vql(d.length), ...d.map(ser)]);
  if (typeof d === 'number' && (d | 0) === d) return Buffer.concat([tag(6), vql(d)]);
  const b = Buffer.from(JSON.stringify(d)); return Buffer.concat([tag(5), vql(b.length), b]);
}
function frame(body) { const f = Buffer.alloc(13 + body.length); f.writeUInt8(1, 0); f.writeUInt32BE(0, 1); f.writeUInt32BE(0, 5); f.writeUInt32BE(body.length, 9); body.copy(f, 13); return f; }
function rvql(b, p) { let v = 0, n = 0; for (;;) { const c = b[p]; v |= (c & 127) << n; n += 7; p++; if (!(c & 128)) return [v, p]; } }
function val(b, p) {
  const t = b[p]; p++;
  if (t === 0x00) return [undefined, p];
  if (t === 0x01) { const [v, p2] = rvql(b, p); return [b.toString('utf8', p2, p2 + v), p2 + v]; }
  if (t === 0x02) { const [v, p2] = rvql(b, p); return [b.subarray(p2, p2 + v), p2 + v]; }
  if (t === 0x04) { let [v, p2] = rvql(b, p); const items = []; for (let i = 0; i < v; i++) { const [x, p3] = val(b, p2); items.push(x); p2 = p3; } return [items, p2]; }
  if (t === 0x05) { const [v, p2] = rvql(b, p); return [JSON.parse(b.toString('utf8', p2, p2 + v)), p2 + v]; }
  if (t === 0x06) { const [v, p2] = rvql(b, p); return [v, p2]; }
  throw new Error('bad tag ' + t + ' at ' + (p - 1));
}

let buf = Buffer.alloc(0);
let nextId = 1;
const pending = new Map();
const ws = new WebSocket(`ws://127.0.0.1:${status.port}/ws?token=${encodeURIComponent(token)}`);

ws.on('message', (m) => {
  buf = Buffer.concat([buf, Buffer.isBuffer(m) ? m : Buffer.from(m)]);
  for (;;) {
    if (buf.length < 13) return;
    const len = buf.readUInt32BE(9);
    if (buf.length < 13 + len) return;
    const body = buf.subarray(13, 13 + len);
    buf = buf.subarray(13 + len);
    try {
      const [hdr, p] = val(body, 0);
      if (hdr[0] === 200) { console.log('<< Initialize'); continue; }
      const [payload] = val(body, p);
      console.log('<<', JSON.stringify(hdr), JSON.stringify(payload)?.slice(0, 200));
      const resolve = pending.get(hdr[1]);
      if (resolve) { pending.delete(hdr[1]); resolve(payload); }
    } catch (e) { console.log('<< decode err', e.message, body.toString('hex').slice(0, 100)); }
  }
});

function request(channel, method, arg) {
  const id = nextId++;
  return new Promise((res, rej) => {
    pending.set(id, res);
    setTimeout(() => { if (pending.has(id)) { pending.delete(id); rej(new Error('timeout ' + method)); } }, 8000);
    ws.send(frame(Buffer.concat([ser([100, id, channel, method]), ser(arg)])));
    console.log('>>', method, Array.isArray(arg) ? '(array arg)' : '(plain arg)');
  });
}

ws.on('open', async () => {
  try {
    const hello = await request('zcode-agent', 'helloConversationV4', undefined);
    console.log('hello ok, protocolVersion', hello.protocolVersion, 'clientMode', hello.clientMode);
    // ARRAY-WRAPPED arg — ProxyChannel.fromService does target.apply(handler, args||[]),
    // so a service method written as fn(clientHello) receives the FIRST ELEMENT when arg is an array.
    const ack = await request('zcode-agent', 'initializeConversationV4', [{ kind: 'clientHello', protocolVersion: 3, clientId: 'probe-arr-' + Date.now(), clientKind: 'web', appVersion: '3.19.0-probe' }]);
    console.log('initializeConversationV4 (array arg) =>', JSON.stringify(ack));
    console.log('HANDSHAKE COMPLETE');
    ws.close(); process.exit(0);
  } catch (e) { console.log('FAILED:', e.message); process.exit(1); }
});
ws.on('error', (e) => { console.log('ws err', e.message); process.exit(1); });
setTimeout(() => { console.log('global timeout'); process.exit(2); }, 15000);
