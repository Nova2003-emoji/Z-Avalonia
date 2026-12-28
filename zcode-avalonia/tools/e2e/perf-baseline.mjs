// perf-baseline.mjs — reproducible 4-scenario performance baseline runner for ZCode Avalonia.
//
// Measures all 4 scenarios on the exact same binary & dataset across repeated samples and
// publishes commit SHA, environment, sample count, median (p50), and tail (p95):
//   1. cold_idle        — first-frame, interactive time, idle UI/Agent/tree memory & process count
//   2. history_stream   — 1,000-row history window + sustained streaming update latency, alloc rate, GC
//   3. session_switch   — 50 consecutive session switches: latency, heap delta, resident rows & caches
//   4. multi_workspace  — 2-workspace PerWorkspace pool: peak agent count, idle reap time, 0 orphans
//
// Usage:
//   node perf-baseline.mjs --app <path to ZCode.App[.exe]> [--runs 5] [--build-mode nativeaot]
//                          [--agent <path to zcode-agent|zcode.cjs>] [--out <dir>]
// AOT build note: publish harness binaries with -p:ZCodeIncludeDevHarnesses=true (production AOT strips them).

import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { execFileSync, spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { IS_WIN, METRIC_BASIS, findOrphans, round1, round2, sampleProcessTree } from './proc-tree.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '../..');
const rootRepo = path.resolve(repo, '..');
const argv = process.argv.slice(2);

const flag = (name, fallback = null) => {
  const i = argv.indexOf(name);
  return i >= 0 && argv[i + 1] !== undefined ? argv[i + 1] : fallback;
};

const APP = path.resolve(
  flag(
    '--app',
    process.env.ZCODE_PERF_APP ??
      path.join(repo, IS_WIN ? '../dist/win-x64/app/ZCode.App.exe' : 'artifacts/linux-aot/ZCode.App'),
  ),
);
const RUNS = Math.max(1, Number(flag('--runs', '5')));
const MULTI_RUNS = Math.max(1, Number(flag('--multi-runs', String(Math.min(RUNS, 3)))));
const BUILD_MODE = flag('--build-mode', IS_WIN ? 'self-contained' : 'nativeaot');
const OUT_DIR = path.resolve(flag('--out', path.join(repo, 'artifacts/perf')));
const AGENT_OVERRIDE = flag('--agent', process.env.ZCODE_AGENT_ENTRY ?? '');
const STUB_AGENT = path.join(here, 'stub-agent.cjs');
const SELECTED_SCENARIOS = (flag('--scenarios', 'cold_idle,history_stream,session_switch,multi_workspace') || '')
  .split(',')
  .map((s) => s.trim())
  .filter(Boolean);

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const log = (msg) => process.stderr.write(`[perf] ${msg}\n`);

function gitSha() {
  try {
    return execFileSync('git', ['rev-parse', '--short', 'HEAD'], { cwd: rootRepo, encoding: 'utf8' }).trim();
  } catch {
    return 'unknown';
  }
}

function stats(values) {
  const clean = values.filter((v) => typeof v === 'number' && Number.isFinite(v)).sort((a, b) => a - b);
  if (clean.length === 0) return { n: 0, min: null, p50: null, p95: null, max: null };
  const pct = (q) => {
    const idx = Math.min(clean.length - 1, Math.max(0, Math.ceil(q * clean.length) - 1));
    return round2(clean[idx]);
  };
  return {
    n: clean.length,
    min: round2(clean[0]),
    p50: pct(0.5),
    p95: pct(0.95),
    max: round2(clean[clean.length - 1]),
  };
}

function parseKv(text) {
  const out = {};
  for (const raw of text.split('\n')) {
    const line = raw.trim();
    const eq = line.indexOf('=');
    if (eq <= 0) continue;
    const key = line.slice(0, eq);
    const val = line.slice(eq + 1);
    if (val === 'true') out[key] = true;
    else if (val === 'false') out[key] = false;
    else if (/^-?\d+(\.\d+)?$/.test(val)) out[key] = Number(val);
    else out[key] = val;
  }
  return out;
}

function parseStartupProbe(stderrText) {
  const stages = {};
  for (const line of stderrText.split('\n')) {
    const m = /\[perf\]\s+([a-z0-9_-]+)\s+ms=(\d+)/i.exec(line);
    if (m) stages[m[1]] = Number(m[2]);
  }
  return stages;
}

async function waitForFile(pathname, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (fs.existsSync(pathname)) return true;
    await sleep(50);
  }
  return false;
}

async function runSingleApp({ scenario, runIndex, extraEnv, sampleIntervalMs = 250, timeoutMs = 120000 }) {
  const runRoot = fs.mkdtempSync(path.join(os.tmpdir(), `zcode-perf-${scenario}-${runIndex}-`));
  const home = path.join(runRoot, 'home');
  const workspace = path.join(runRoot, 'ws');
  const reportPath = path.join(runRoot, 'report.txt');
  fs.mkdirSync(home, { recursive: true });
  fs.mkdirSync(workspace, { recursive: true });

  let xvfb = null;
  let display = null;
  if (!IS_WIN) {
    display = ':' + (91 + Math.floor(Math.random() * 8));
    xvfb = spawn('Xvfb', [display, '-screen', '0', '1400x950x24'], { stdio: 'ignore' });
    await waitForFile(`/tmp/.X11-unix/X${display.slice(1)}`, 15000);
  }

  const baseEnv = IS_WIN
    ? {
        ...process.env,
        HOME: home,
        USERPROFILE: home,
        LOCALAPPDATA: path.join(home, 'AppData', 'Local'),
        APPDATA: path.join(home, 'AppData', 'Roaming'),
        ZCODE_HOME: path.join(home, '.zcode'),
      }
    : {
        HOME: home,
        PATH: process.env.PATH,
        DISPLAY: display,
        ZCODE_HOME: path.join(home, '.zcode'),
      };

  const env = {
    ...baseEnv,
    ZCODE_PERF_BENCH: '1',
    ZCODE_PERF_SCENARIO: scenario,
    ZCODE_PERF_REPORT: reportPath,
    ...extraEnv,
  };

  // Ensure isolated AppData dirs exist on Windows
  if (IS_WIN) {
    fs.mkdirSync(env.LOCALAPPDATA, { recursive: true });
    fs.mkdirSync(env.APPDATA, { recursive: true });
  }

  const stderrChunks = [];
  const child = spawn(APP, [], { cwd: workspace, env, stdio: ['ignore', 'pipe', 'pipe'] });
  child.stderr.on('data', (chunk) => stderrChunks.push(chunk.toString('utf8')));
  child.stdout.on('data', () => {});

  const samples = [];
  const observedDescendants = new Set();
  let sampling = true;

  const sampler = (async () => {
    while (sampling) {
      const snap = sampleProcessTree(child.pid);
      if (snap) {
        samples.push(snap);
        for (const pid of snap.descendantPids) observedDescendants.add(pid);
      }
      await sleep(sampleIntervalMs);
    }
  })();

  const exited = await new Promise((resolve) => {
    const timer = setTimeout(() => {
      try {
        child.kill('SIGKILL');
      } catch {}
      resolve({ timeout: true, code: -1 });
    }, timeoutMs);
    child.on('exit', (code, signal) => {
      clearTimeout(timer);
      resolve({ timeout: false, code, signal });
    });
  });

  sampling = false;
  await sampler;
  if (xvfb) {
    try {
      xvfb.kill('SIGTERM');
    } catch {}
  }

  await sleep(600);
  const orphans = findOrphans(child.pid, Array.from(observedDescendants));

  const stderrText = stderrChunks.join('');
  const startup = parseStartupProbe(stderrText);
  const kv = fs.existsSync(reportPath) ? parseKv(fs.readFileSync(reportPath, 'utf8')) : {};

  fs.rmSync(runRoot, { recursive: true, force: true });

  const peakAppPss = Math.max(0, ...samples.map((s) => s.app.pssOrPrivateMb));
  const peakAppRss = Math.max(0, ...samples.map((s) => s.app.rssMb));
  const peakAgentPss = Math.max(0, ...samples.map((s) => s.agentTotal.pssOrPrivateMb));
  const peakAgentCount = Math.max(0, ...samples.map((s) => s.agentTotal.count));
  const peakTreePss = Math.max(0, ...samples.map((s) => s.tree.pssOrPrivateMb));
  const peakTreeRss = Math.max(0, ...samples.map((s) => s.tree.rssMb));
  const peakProcCount = Math.max(0, ...samples.map((s) => s.tree.processCount));
  const lastSample = samples.length > 0 ? samples[samples.length - 1] : null;

  return {
    runIndex,
    exitCode: exited.code,
    timedOut: exited.timeout,
    ok: exited.code === 0 && kv.ok === true,
    startup,
    kv,
    samplesCount: samples.length,
    osMemory: {
      peakAppPssOrPrivateMb: round2(peakAppPss),
      peakAppRssMb: round2(peakAppRss),
      peakAgentPssOrPrivateMb: round2(peakAgentPss),
      peakAgentCount,
      peakTreePssOrPrivateMb: round2(peakTreePss),
      peakTreeRssMb: round2(peakTreeRss),
      peakProcessCount: peakProcCount,
      endAppPssOrPrivateMb: lastSample ? lastSample.app.pssOrPrivateMb : null,
      endTreePssOrPrivateMb: lastSample ? lastSample.tree.pssOrPrivateMb : null,
      endProcessCount: lastSample ? lastSample.tree.processCount : null,
    },
    orphanCount: orphans.length,
    orphans,
  };
}

function renderMarkdown(summary) {
  const lines = [];
  lines.push('# ZCode Avalonia Performance Baseline');
  lines.push('');
  lines.push(`- **Commit**: \`${summary.meta.commit}\``);
  lines.push(`- **Binary**: \`${summary.meta.app}\` (\`${summary.meta.buildMode}\`)`);
  lines.push(`- **Environment**: ${summary.meta.platform} ${summary.meta.arch} · ${summary.meta.cpuModel} (${summary.meta.cpuCount} cores) · ${summary.meta.totalRamGb} GB RAM`);
  lines.push(`- **Memory Metric Basis**: ${summary.meta.metricBasis}`);
  lines.push(`- **Timestamp**: ${summary.meta.timestamp}`);
  lines.push('');

  if (summary.scenarios.cold_idle) {
    const s = summary.scenarios.cold_idle;
    lines.push(`## 1. Cold Start & Idle (N = ${s.runs})`);
    lines.push('');
    lines.push('| Metric | Median (p50) | Tail (p95) |');
    lines.push('| --- | ---: | ---: |');
    lines.push(`| First Frame (ms) | ${s.firstFrameMs.p50} | ${s.firstFrameMs.p95} |`);
    lines.push(`| Interactive (ms) | ${s.interactiveMs.p50} | ${s.interactiveMs.p95} |`);
    lines.push(`| Idle UI Memory (MB) | ${s.idleAppMemMb.p50} | ${s.idleAppMemMb.p95} |`);
    lines.push(`| Idle Full-Tree Memory (MB) | ${s.idleTreeMemMb.p50} | ${s.idleTreeMemMb.p95} |`);
    lines.push(`| Idle Process Count | ${s.idleProcessCount.p50} | ${s.idleProcessCount.p95} |`);
    lines.push(`| Managed Heap (MB) | ${s.idleManagedHeapMb.p50} | ${s.idleManagedHeapMb.p95} |`);
    lines.push(`| Exit Orphans | ${s.orphansMax} | ${s.orphansMax} |`);
    lines.push('');
  }

  if (summary.scenarios.history_stream) {
    const s = summary.scenarios.history_stream;
    lines.push(`## 2. 1,000-Row History & Sustained Streaming (N = ${s.runs})`);
    lines.push('');
    lines.push('| Metric | Median (p50) | Tail (p95) |');
    lines.push('| --- | ---: | ---: |');
    lines.push(`| UI Flush Update Latency p50 (ms) | ${s.flushP50Ms.p50} | ${s.flushP50Ms.p95} |`);
    lines.push(`| UI Flush Update Latency p95 (ms) | ${s.flushP95Ms.p50} | ${s.flushP95Ms.p95} |`);
    lines.push(`| Total 3×120-Chunk Stream Time (ms) | ${s.streamTotalMs.p50} | ${s.streamTotalMs.p95} |`);
    lines.push(`| Allocation Rate (MB/s) | ${s.allocMbPerSec.p50} | ${s.allocMbPerSec.p95} |`);
    lines.push(`| GC Collections (Gen0 / Gen1 / Gen2) | ${s.gcGen0.p50} / ${s.gcGen1.p50} / ${s.gcGen2.p50} | ${s.gcGen0.p95} / ${s.gcGen1.p95} / ${s.gcGen2.p95} |`);
    lines.push(`| Peak Flush Batch (chars) | ${s.peakFlushChars.p50} | ${s.peakFlushChars.p95} |`);
    lines.push(`| Resident Rows After Stream (cap 300) | ${s.residentRowsAfter.p50} | ${s.residentRowsAfter.p95} |`);
    lines.push(`| Peak UI Memory (MB) | ${s.peakAppMemMb.p50} | ${s.peakAppMemMb.p95} |`);
    lines.push('');
  }

  if (summary.scenarios.session_switch) {
    const s = summary.scenarios.session_switch;
    lines.push(`## 3. 50× Consecutive Session Switches (N = ${s.runs})`);
    lines.push('');
    lines.push('| Metric | Median (p50) | Tail (p95) |');
    lines.push('| --- | ---: | ---: |');
    lines.push(`| Per-Switch Latency p50 (ms) | ${s.switchP50Ms.p50} | ${s.switchP50Ms.p95} |`);
    lines.push(`| Per-Switch Latency p95 (ms) | ${s.switchP95Ms.p50} | ${s.switchP95Ms.p95} |`);
    lines.push(`| Managed Heap Delta Post-GC (MB) | ${s.heapDeltaAfterGcMb.p50} | ${s.heapDeltaAfterGcMb.p95} |`);
    lines.push(`| Resident Rows After 50 Switches | ${s.residentRowsAfter.p50} | ${s.residentRowsAfter.p95} |`);
    lines.push(`| Active Subscriptions (before → after) | ${s.subscribedBefore.p50} → ${s.subscribedAfter.p50} | ${s.subscribedAfter.p95} |`);
    lines.push(`| Row-Part Cache Entries (before → after) | ${s.rowPartsBefore.p50} → ${s.rowPartsAfter.p50} | ${s.rowPartsAfter.p95} |`);
    lines.push(`| Peak / End UI Memory (MB) | ${s.peakAppMemMb.p50} / ${s.endAppMemMb.p50} | ${s.peakAppMemMb.p95} / ${s.endAppMemMb.p95} |`);
    lines.push('');
  }

  if (summary.scenarios.multi_workspace) {
    const s = summary.scenarios.multi_workspace;
    lines.push(`## 4. Multi-Workspace Pool, Idle Reap & Exit Cleanup (N = ${s.runs})`);
    lines.push('');
    lines.push(`- **Agent Mode**: \`per-workspace\`, \`idleTtl = 3s\`, agent = \`${s.agentSource}\``);
    lines.push('');
    lines.push('| Metric | Median (p50) | Tail (p95) |');
    lines.push('| --- | ---: | ---: |');
    lines.push(`| Peak Concurrent Agents Observed | ${s.peakAgentCount.p50} | ${s.peakAgentCount.p95} |`);
    lines.push(`| Idle Reap Elapsed (ms) | ${s.reapMs.p50} | ${s.reapMs.p95} |`);
    lines.push(`| Peak UI / Agent / Full-Tree Memory (MB) | ${s.peakAppMemMb.p50} / ${s.peakAgentMemMb.p50} / ${s.peakTreeMemMb.p50} | ${s.peakAppMemMb.p95} / ${s.peakAgentMemMb.p95} / ${s.peakTreeMemMb.p95} |`);
    lines.push(`| Peak In-Process Queue / In-Flight | ${s.peakQueue.p50} / ${s.peakInFlight.p50} | ${s.peakQueue.p95} / ${s.peakInFlight.p95} |`);
    lines.push(`| Exit Orphans | ${s.orphansMax} | ${s.orphansMax} |`);
    lines.push('');
  }

  return lines.join('\n');
}

async function main() {
  if (!fs.existsSync(APP)) {
    throw new Error(`Published ZCode.App binary not found: ${APP}`);
  }

  const cpus = os.cpus();
  const summary = {
    meta: {
      commit: gitSha(),
      app: path.basename(APP),
      buildMode: BUILD_MODE,
      platform: process.platform,
      arch: process.arch,
      cpuModel: cpus[0]?.model ?? 'unknown',
      cpuCount: cpus.length,
      totalRamGb: round1(os.totalmem() / (1024 * 1024 * 1024)),
      metricBasis: METRIC_BASIS,
      timestamp: new Date().toISOString(),
    },
    scenarios: {},
    raw: {},
  };

  if (SELECTED_SCENARIOS.includes('cold_idle')) {
    log(`Running scenario 1/4: cold_idle (N=${RUNS})...`);
    const rows = [];
    for (let i = 1; i <= RUNS; i++) {
      const r = await runSingleApp({
        scenario: 'cold_idle',
        runIndex: i,
        extraEnv: { ZCODE_PERF_IDLE_HOLD_MS: '2000' },
        sampleIntervalMs: 250,
      });
      log(`  run ${i}/${RUNS}: ok=${r.ok} first-frame=${r.startup['first-frame']}ms interactive=${r.kv.interactive_ms}ms uiMem=${r.osMemory.endAppPssOrPrivateMb}MB orphans=${r.orphanCount}`);
      rows.push(r);
    }
    summary.raw.cold_idle = rows;
    summary.scenarios.cold_idle = {
      runs: rows.length,
      passed: rows.filter((r) => r.ok && r.orphanCount === 0).length,
      firstFrameMs: stats(rows.map((r) => r.startup['first-frame'])),
      interactiveMs: stats(rows.map((r) => r.kv.interactive_ms)),
      idleAppMemMb: stats(rows.map((r) => r.osMemory.endAppPssOrPrivateMb)),
      idleTreeMemMb: stats(rows.map((r) => r.osMemory.endTreePssOrPrivateMb)),
      idleProcessCount: stats(rows.map((r) => r.osMemory.endProcessCount)),
      idleManagedHeapMb: stats(rows.map((r) => r.kv['idle.managed_heap_mb'])),
      orphansMax: Math.max(0, ...rows.map((r) => r.orphanCount)),
    };
  }

  if (SELECTED_SCENARIOS.includes('history_stream')) {
    log(`Running scenario 2/4: history_stream (N=${RUNS})...`);
    const rows = [];
    for (let i = 1; i <= RUNS; i++) {
      const r = await runSingleApp({
        scenario: 'history_stream',
        runIndex: i,
        extraEnv: {
          ZCODE_MOCK: '1',
          ZCODE_MOCK_SEED: '1000',
          ZCODE_MOCK_CHUNKS: '120',
          ZCODE_MOCK_REALTIME: '0',
          ZCODE_MOCK_PERMISSION: '0',
          ZCODE_PERF_TURNS: '3',
        },
        sampleIntervalMs: 250,
      });
      log(`  run ${i}/${RUNS}: ok=${r.ok} flushP50=${r.kv['stream.flush_p50_ms']}ms flushP95=${r.kv['stream.flush_p95_ms']}ms alloc=${r.kv['stream.alloc_mb_per_sec']}MB/s resident=${r.kv['stream.resident_rows_after']}`);
      rows.push(r);
    }
    summary.raw.history_stream = rows;
    summary.scenarios.history_stream = {
      runs: rows.length,
      passed: rows.filter((r) => r.ok && r.kv['stream.resident_rows_after'] <= 300).length,
      flushP50Ms: stats(rows.map((r) => r.kv['stream.flush_p50_ms'])),
      flushP95Ms: stats(rows.map((r) => r.kv['stream.flush_p95_ms'])),
      streamTotalMs: stats(rows.map((r) => r.kv['stream.total_ms'])),
      allocMbPerSec: stats(rows.map((r) => r.kv['stream.alloc_mb_per_sec'])),
      gcGen0: stats(rows.map((r) => r.kv['stream.gc_gen0'])),
      gcGen1: stats(rows.map((r) => r.kv['stream.gc_gen1'])),
      gcGen2: stats(rows.map((r) => r.kv['stream.gc_gen2'])),
      peakFlushChars: stats(rows.map((r) => r.kv['stream.peak_flush_batch_chars'])),
      residentRowsAfter: stats(rows.map((r) => r.kv['stream.resident_rows_after'])),
      peakAppMemMb: stats(rows.map((r) => r.osMemory.peakAppPssOrPrivateMb)),
    };
  }

  if (SELECTED_SCENARIOS.includes('session_switch')) {
    log(`Running scenario 3/4: session_switch (N=${RUNS})...`);
    const rows = [];
    for (let i = 1; i <= RUNS; i++) {
      const r = await runSingleApp({
        scenario: 'session_switch',
        runIndex: i,
        extraEnv: {
          ZCODE_MOCK: '1',
          ZCODE_MOCK_SEED: '400',
          ZCODE_MOCK_REALTIME: '0',
          ZCODE_MOCK_PERMISSION: '0',
          ZCODE_PERF_SWITCHES: '50',
        },
        sampleIntervalMs: 250,
      });
      log(`  run ${i}/${RUNS}: ok=${r.ok} switchP50=${r.kv['switch.p50_ms']}ms switchP95=${r.kv['switch.p95_ms']}ms heapDelta=${r.kv['switch.heap_delta_after_gc_mb']}MB subs=${r.kv['switch.subscribed_before']}->${r.kv['switch.subscribed_after']}`);
      rows.push(r);
    }
    summary.raw.session_switch = rows;
    summary.scenarios.session_switch = {
      runs: rows.length,
      passed: rows.filter((r) => r.ok && r.kv['switch.resident_rows_after'] <= 300).length,
      switchP50Ms: stats(rows.map((r) => r.kv['switch.p50_ms'])),
      switchP95Ms: stats(rows.map((r) => r.kv['switch.p95_ms'])),
      heapDeltaAfterGcMb: stats(rows.map((r) => r.kv['switch.heap_delta_after_gc_mb'])),
      residentRowsAfter: stats(rows.map((r) => r.kv['switch.resident_rows_after'])),
      subscribedBefore: stats(rows.map((r) => r.kv['switch.subscribed_before'])),
      subscribedAfter: stats(rows.map((r) => r.kv['switch.subscribed_after'])),
      rowPartsBefore: stats(rows.map((r) => r.kv['switch.row_parts_before'])),
      rowPartsAfter: stats(rows.map((r) => r.kv['switch.row_parts_after'])),
      peakAppMemMb: stats(rows.map((r) => r.osMemory.peakAppPssOrPrivateMb)),
      endAppMemMb: stats(rows.map((r) => r.osMemory.endAppPssOrPrivateMb)),
    };
  }

  if (SELECTED_SCENARIOS.includes('multi_workspace')) {
    const agentEntry = AGENT_OVERRIDE || STUB_AGENT;
    const agentSource = AGENT_OVERRIDE ? path.basename(AGENT_OVERRIDE) : 'stub-agent.cjs (node)';
    log(`Running scenario 4/4: multi_workspace (N=${MULTI_RUNS}, agent=${agentSource})...`);
    const rows = [];
    for (let i = 1; i <= MULTI_RUNS; i++) {
      const wsRoot = fs.mkdtempSync(path.join(os.tmpdir(), `zcode-perf-mws-${i}-`));
      const wsA = path.join(wsRoot, 'ws-a');
      const wsB = path.join(wsRoot, 'ws-b');
      fs.mkdirSync(wsA, { recursive: true });
      fs.mkdirSync(wsB, { recursive: true });
      try {
        const r = await runSingleApp({
          scenario: 'multi_workspace',
          runIndex: i,
          extraEnv: {
            ZCODE_AGENT_ENTRY: agentEntry,
            ZCODE_AGENT_MODE: 'per-workspace',
            ZCODE_IDLE_TTL_SECS: '3',
            ZCODE_PERF_WS_A: wsA,
            ZCODE_PERF_WS_B: wsB,
            ZCODE_PERF_HOLD_BOTH_MS: '1500',
            ZCODE_PERF_REAP_TIMEOUT_SECS: '25',
          },
          sampleIntervalMs: 300,
        });
        log(`  run ${i}/${MULTI_RUNS}: ok=${r.ok} peakAgents=${r.osMemory.peakAgentCount} reap=${r.kv['multi.reap_observed']} (${r.kv['multi.reap_ms']}ms) treeMem=${r.osMemory.peakTreePssOrPrivateMb}MB orphans=${r.orphanCount}`);
        rows.push(r);
      } finally {
        fs.rmSync(wsRoot, { recursive: true, force: true });
      }
    }
    summary.raw.multi_workspace = rows;
    summary.scenarios.multi_workspace = {
      runs: rows.length,
      agentSource,
      passed: rows.filter((r) => r.ok && r.kv['multi.reap_observed'] === true && r.orphanCount === 0).length,
      peakAgentCount: stats(rows.map((r) => r.osMemory.peakAgentCount)),
      reapMs: stats(rows.map((r) => r.kv['multi.reap_ms'])),
      peakAppMemMb: stats(rows.map((r) => r.osMemory.peakAppPssOrPrivateMb)),
      peakAgentMemMb: stats(rows.map((r) => r.osMemory.peakAgentPssOrPrivateMb)),
      peakTreeMemMb: stats(rows.map((r) => r.osMemory.peakTreePssOrPrivateMb)),
      peakQueue: stats(rows.map((r) => r.kv['inproc.peak_incoming_queue'])),
      peakInFlight: stats(rows.map((r) => r.kv['inproc.peak_inflight'])),
      orphansMax: Math.max(0, ...rows.map((r) => r.orphanCount)),
    };
  }

  fs.mkdirSync(OUT_DIR, { recursive: true });
  const jsonPath = path.join(OUT_DIR, 'baseline.json');
  const mdPath = path.join(OUT_DIR, 'baseline.md');
  const md = renderMarkdown(summary);
  fs.writeFileSync(jsonPath, JSON.stringify(summary, null, 2), 'utf8');
  fs.writeFileSync(mdPath, md, 'utf8');

  console.log('\n' + md);
  log(`Saved: ${jsonPath} and ${mdPath}`);
}

main().catch((err) => {
  console.error('[perf] FAILED:', err.stack ?? err.message);
  process.exit(1);
});
