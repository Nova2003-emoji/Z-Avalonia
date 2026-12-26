// proc-tree.mjs — cross-platform process-tree memory & orphan sampler for ZCode Avalonia.
//
// Traverses ALL descendants starting from the ZCode.App root PID (no longer assuming a legacy
// zcode-hostd parent), covering both native SEA agents (zcode-agent / zcode-agent.exe) and
// Node-based agents (node / node.exe running zcode.cjs or stub-agent.cjs).
//
// Memory口径 (explicitly reported in every sample):
//   - Linux:   PSS from /proc/<pid>/smaps_rollup (falls back to VmRSS) + VmRSS from /proc/<pid>/status
//   - Windows: PrivatePageCount (private commit / private working set) + WorkingSetSize via Win32_Process

import fs from 'node:fs';
import { execFileSync } from 'node:child_process';

export const IS_WIN = process.platform === 'win32';

export const METRIC_BASIS = IS_WIN
  ? 'Windows Win32_Process (privateMb=PrivatePageCount, rssMb=WorkingSetSize)'
  : 'Linux /proc (pssOrPrivateMb=smaps_rollup Pss fallback VmRSS, rssMb=VmRSS)';

export function round1(value) {
  return Math.round((Number(value) || 0) * 10) / 10;
}

export function round2(value) {
  return Math.round((Number(value) || 0) * 100) / 100;
}

function readLinuxTable() {
  const table = new Map();
  let entries = [];
  try {
    entries = fs.readdirSync('/proc');
  } catch {
    return table;
  }

  for (const entry of entries) {
    if (!/^\d+$/.test(entry)) continue;
    const pid = Number(entry);
    try {
      const stat = fs.readFileSync(`/proc/${pid}/stat`, 'utf8');
      const openIdx = stat.indexOf('(');
      const closeIdx = stat.lastIndexOf(')');
      if (openIdx < 0 || closeIdx < 0) continue;
      const comm = stat.slice(openIdx + 1, closeIdx);
      const tail = stat.slice(closeIdx + 2).split(' ');
      const state = tail[0] ?? '';
      if (state === 'Z' || state === 'X') continue;
      const ppid = Number(tail[1] ?? 0);

      let cmdline = '';
      try {
        cmdline = fs.readFileSync(`/proc/${pid}/cmdline`, 'utf8').replace(/\0+/g, ' ').trim();
      } catch {}

      let rssMb = 0;
      let pssOrPrivateMb = 0;
      try {
        const status = fs.readFileSync(`/proc/${pid}/status`, 'utf8');
        const rssKb = Number(/VmRSS:\s+(\d+) kB/.exec(status)?.[1] ?? 0);
        rssMb = rssKb / 1024;
        pssOrPrivateMb = rssMb;
      } catch {}

      try {
        const rollup = fs.readFileSync(`/proc/${pid}/smaps_rollup`, 'utf8');
        const pssMatch = /^Pss:\s+(\d+) kB/m.exec(rollup);
        if (pssMatch) pssOrPrivateMb = Number(pssMatch[1]) / 1024;
      } catch {}

      table.set(pid, {
        pid,
        ppid,
        comm: comm.toLowerCase(),
        cmdline,
        rssMb,
        pssOrPrivateMb,
      });
    } catch {
      // Process exited mid-scan.
    }
  }
  return table;
}

function readWindowsTable() {
  const table = new Map();
  try {
    const script = [
      '$procs = Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name,CommandLine,WorkingSetSize,PrivatePageCount',
      '$procs | ConvertTo-Json -Compress',
    ].join('; ');
    const raw = execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script], {
      encoding: 'utf8',
      timeout: 10000,
      windowsHide: true,
      maxBuffer: 16 * 1024 * 1024,
    });
    const parsed = JSON.parse(raw || '[]');
    const rows = Array.isArray(parsed) ? parsed : [parsed];
    for (const r of rows) {
      if (!r || !r.ProcessId) continue;
      const pid = Number(r.ProcessId);
      const rssMb = Number(r.WorkingSetSize ?? 0) / (1024 * 1024);
      const privateMb = Number(r.PrivatePageCount ?? 0) / (1024 * 1024);
      table.set(pid, {
        pid,
        ppid: Number(r.ParentProcessId ?? 0),
        comm: String(r.Name ?? '').toLowerCase(),
        cmdline: String(r.CommandLine ?? ''),
        rssMb,
        pssOrPrivateMb: privateMb > 0 ? privateMb : rssMb,
      });
    }
  } catch {
    // Best-effort snapshot.
  }
  return table;
}

export function readProcessTable() {
  return IS_WIN ? readWindowsTable() : readLinuxTable();
}

export function classifyAgentKind(proc, rootPid) {
  const name = proc.comm;
  const cmd = proc.cmdline.toLowerCase();

  if (name === 'zcode-agent' || name === 'zcode-agent.exe' || name.startsWith('zcode-agent')) {
    return 'sea';
  }
  if (cmd.includes('zcode-agent') && !name.startsWith('zcode.app')) {
    return 'sea';
  }
  if (
    cmd.includes('zcode.cjs') ||
    cmd.includes('stub-agent') ||
    cmd.includes('app-server --stdio') ||
    ((name === 'node' || name === 'node.exe' || name === 'mainthread') && proc.ppid === rootPid)
  ) {
    return 'node';
  }
  return null;
}

export function sampleProcessTree(rootPid) {
  if (!rootPid) return null;
  const table = readProcessTable();
  const root = table.get(rootPid);
  if (!root || root.rssMb <= 0) return null;

  const descendants = [];
  const seen = new Set([rootPid]);
  const queue = [rootPid];

  while (queue.length > 0) {
    const cur = queue.shift();
    for (const item of table.values()) {
      if (item.ppid === cur && !seen.has(item.pid)) {
        seen.add(item.pid);
        descendants.push(item);
        queue.push(item.pid);
      }
    }
  }

  const agents = [];
  const otherChildren = [];
  let legacyHostd = null;

  for (const proc of descendants) {
    if (proc.comm.startsWith('zcode-hostd')) {
      legacyHostd = {
        pid: proc.pid,
        comm: proc.comm,
        rssMb: round2(proc.rssMb),
        pssOrPrivateMb: round2(proc.pssOrPrivateMb),
      };
      continue;
    }

    const agentKind = classifyAgentKind(proc, rootPid);
    if (agentKind) {
      agents.push({
        pid: proc.pid,
        comm: proc.comm,
        kind: agentKind,
        rssMb: round2(proc.rssMb),
        pssOrPrivateMb: round2(proc.pssOrPrivateMb),
      });
    } else {
      otherChildren.push({
        pid: proc.pid,
        comm: proc.comm,
        rssMb: round2(proc.rssMb),
        pssOrPrivateMb: round2(proc.pssOrPrivateMb),
      });
    }
  }

  const allNodes = [root, ...descendants];
  const totalRssMb = allNodes.reduce((sum, n) => sum + n.rssMb, 0);
  const totalPssOrPrivateMb = allNodes.reduce((sum, n) => sum + n.pssOrPrivateMb, 0);
  const agentRssMb = agents.reduce((sum, n) => sum + n.rssMb, 0);
  const agentPssOrPrivateMb = agents.reduce((sum, n) => sum + n.pssOrPrivateMb, 0);

  return {
    at: Date.now(),
    platform: process.platform,
    metricBasis: METRIC_BASIS,
    app: {
      pid: root.pid,
      comm: root.comm,
      rssMb: round2(root.rssMb),
      pssOrPrivateMb: round2(root.pssOrPrivateMb),
    },
    legacyHostd,
    agents,
    agentTotal: {
      count: agents.length,
      rssMb: round2(agentRssMb),
      pssOrPrivateMb: round2(agentPssOrPrivateMb),
    },
    otherChildren,
    tree: {
      processCount: allNodes.length,
      rssMb: round2(totalRssMb),
      pssOrPrivateMb: round2(totalPssOrPrivateMb),
    },
    descendantPids: descendants.map((d) => d.pid),
  };
}

/**
 * Checks which previously observed descendant PIDs (plus any still-parented descendants of rootPid)
 * remain alive after the app exits. Works on both Linux and Windows and catches reparented orphans.
 */
export function findOrphans(rootPid, observedDescendantPids = []) {
  const table = readProcessTable();
  const living = new Map();

  for (const pid of observedDescendantPids) {
    const proc = table.get(pid);
    if (proc) living.set(pid, proc);
  }

  if (rootPid && table.has(rootPid)) {
    const queue = [rootPid];
    const seen = new Set([rootPid]);
    while (queue.length > 0) {
      const cur = queue.shift();
      for (const item of table.values()) {
        if (item.ppid === cur && !seen.has(item.pid)) {
          seen.add(item.pid);
          living.set(item.pid, item);
          queue.push(item.pid);
        }
      }
    }
  }

  return Array.from(living.values()).map((p) => ({
    pid: p.pid,
    ppid: p.ppid,
    comm: p.comm,
    cmdline: p.cmdline.slice(0, 120),
  }));
}
