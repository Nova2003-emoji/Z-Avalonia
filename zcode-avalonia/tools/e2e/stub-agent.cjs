// stub-agent.cjs — lightweight deterministic v4 JSON-RPC stdio agent for multi-workspace
// process-tree & idle-reap performance baselines when no official ZCode agent is installed.
'use strict';

const readline = require('node:readline');

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
let nextSeq = 1;
let nextSess = 1;

function send(obj) {
  process.stdout.write(JSON.stringify(obj) + '\n');
}

// Signal readiness immediately (matches real ZCode agent startup/storageState handshake).
send({ jsonrpc: '2.0', method: 'startup/storageState', params: { phase: 'ready' } });

rl.on('line', (line) => {
  const trimmed = line.trim();
  if (!trimmed) return;

  let msg;
  try {
    msg = JSON.parse(trimmed);
  } catch {
    return;
  }

  if (msg.id === undefined || !msg.method) return;

  switch (msg.method) {
    case 'runtime/capabilities':
      send({ id: msg.id, result: { protocol: 'v4', version: 'stub-1.0' } });
      break;
    case 'session/create': {
      const sessionId = `boot_${process.pid}_${nextSess++}`;
      send({ id: msg.id, result: { sessionId } });
      break;
    }
    case 'session/close':
      send({ id: msg.id, result: { ok: true } });
      break;
    case 'session/list':
      send({ id: msg.id, result: { sessions: [] } });
      break;
    case 'v4/command': {
      const cmdType = msg.params?.type ?? msg.params?.command?.type;
      if (cmdType === 'createSession') {
        const sessionId = `sess_${process.pid}_${nextSess++}`;
        send({
          id: msg.id,
          result: {
            status: 'accepted',
            revision: 1,
            result: { sessionId },
          },
        });
      } else {
        send({ id: msg.id, result: { status: 'accepted', revision: ++nextSeq } });
      }
      break;
    }
    case 'v4/conversation/subscribe': {
      const subId = `sub_${process.pid}_${nextSeq++}`;
      send({
        id: msg.id,
        result: {
          subscriptionId: subId,
          mode: 'snapshot',
          logEpoch: `ep_${process.pid}`,
          seq: nextSeq,
          snapshot: {
            logEpoch: `ep_${process.pid}`,
            revision: 1,
            rows: [],
            totalRows: 0,
            meta: { title: 'Perf Stub Session' },
            config: { model: 'stub/model', mode: 'guarded' },
          },
        },
      });
      break;
    }
    case 'v4/conversation/unsubscribe':
      send({ id: msg.id, result: { ok: true } });
      break;
    case 'v4/conversation/rowsRange':
      send({ id: msg.id, result: { rows: [], totalRows: 0, hasMoreBefore: false } });
      break;
    default:
      send({ id: msg.id, result: { ok: true } });
      break;
  }
});

process.on('SIGTERM', () => process.exit(0));
process.on('SIGINT', () => process.exit(0));
