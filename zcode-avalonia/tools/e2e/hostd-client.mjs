// hostd-client.mjs — thin NDJSON JSON-RPC client used by the Avalonia E2E scripts.
//
// It spawns `zcode-hostd` (or attaches to an already-running one via --stdio=false) exactly the
// way the Avalonia client does: stdout carries frames, stderr is logged.

import { spawn } from 'node:child_process';
import readline from 'node:readline';

export class HostdClient {
  constructor(options = {}) {
    this.hostdPath = options.hostdPath ?? process.env.ZCODE_HOSTD_PATH;
    this.args = options.args ?? (process.env.ZCODE_HOSTD_ARGS ?? '').split(' ').filter(Boolean);
    this.env = { ...process.env, ...(options.env ?? {}) };
    this.log = options.log ?? ((line) => process.stderr.write(line + '\n'));
    this.pending = new Map();
    this.nextId = 1;
    this.events = [];
    this.listeners = new Set();
    this.stderrTail = [];
    this.exited = null;
  }

  start() {
    if (!this.hostdPath) throw new Error('ZCODE_HOSTD_PATH is required');
    this.child = spawn(this.hostdPath, this.args, {
      env: this.env,
      stdio: ['pipe', 'pipe', 'pipe'],
    });
    this.exited = new Promise((resolve) => {
      this.child.on('exit', (code, signal) => resolve({ code, signal }));
    });

    const out = readline.createInterface({ input: this.child.stdout });
    out.on('line', (line) => this.#onLine(line));
    const err = readline.createInterface({ input: this.child.stderr });
    err.on('line', (line) => {
      this.stderrTail.push(line);
      if (this.stderrTail.length > 200) this.stderrTail.shift();
      this.log(`[hostd] ${line}`);
    });
    return this;
  }

  #onLine(line) {
    let frame;
    try {
      frame = JSON.parse(line);
    } catch {
      this.log(`[hostd-client] non-JSON stdout line: ${line.slice(0, 200)}`);
      return;
    }
    if (frame.method) {
      this.events.push(frame);
      for (const listener of this.listeners) listener(frame);
      return;
    }
    const key = String(frame.id);
    const pending = this.pending.get(key);
    if (!pending) return;
    this.pending.delete(key);
    if (frame.error) pending.reject(Object.assign(new Error(frame.error.message), { rpc: frame.error }));
    else pending.resolve(frame.result ?? null);
  }

  onEvent(listener) {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  waitFor(predicate, timeoutMs = 30000, label = 'event') {
    const existing = this.events.find(predicate);
    if (existing) return Promise.resolve(existing);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        off();
        reject(new Error(`timeout waiting for ${label} (${timeoutMs}ms)`));
      }, timeoutMs);
      const off = this.onEvent((frame) => {
        if (!predicate(frame)) return;
        clearTimeout(timer);
        off();
        resolve(frame);
      });
    });
  }

  request(method, params = {}, timeoutMs = 120000) {
    const id = String(this.nextId++);
    const frame = { jsonrpc: '2.0', id, method, params };
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new Error(`timeout ${method}`));
      }, timeoutMs);
      this.pending.set(id, {
        resolve: (value) => {
          clearTimeout(timer);
          resolve(value);
        },
        reject: (error) => {
          clearTimeout(timer);
          reject(error);
        },
      });
      this.child.stdin.write(JSON.stringify(frame) + '\n');
    });
  }

  async close() {
    try {
      this.child.stdin.end();
    } catch {}
    const result = await Promise.race([this.exited, new Promise((resolve) => setTimeout(() => resolve({ code: 'timeout' }), 8000))]);
    if (result.code === 'timeout') {
      this.child.kill('SIGKILL');
      return { code: null, signal: 'SIGKILL' };
    }
    return result;
  }
}
