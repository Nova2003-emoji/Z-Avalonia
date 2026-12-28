#!/usr/bin/env node
// ui-snapshot.mjs — Avalonia-native headless screenshots for M7.0.
//
// Runs the real published ZCode.App in rich Mock mode with ZCODE_SNAPSHOT_DIR set. The app renders
// its live visual tree with RenderTargetBitmap (no scrot/import/Snipping), writes four PNGs and
// exits 0. On Linux this script owns an Xvfb display; on Windows it launches the exe directly.
//
// Usage: node tools/ui-snapshot.mjs [--app <path>] [--out <dir>] [--keep] [--timeout <seconds>]
// AOT build note: publish the snapshot binary with -p:ZCodeIncludeDevHarnesses=true (production AOT strips it).

import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '..');
const isWin = process.platform === 'win32';
const args = process.argv.slice(2);
const flag = (name, fallback = null) => {
  const index = args.indexOf(name);
  return index >= 0 && args[index + 1] !== undefined ? args[index + 1] : fallback;
};
const has = (name) => args.includes(name);

const app = flag('--app', process.env.ZCODE_SNAPSHOT_APP ??
  path.join(repo, 'artifacts', isWin ? 'win-x64/ZCode.App.exe' : 'linux-aot/ZCode.App'));
const timeoutSeconds = Number(flag('--timeout', '180'));
const keep = has('--keep');
const explicitOut = flag('--out', null);
const outDir = explicitOut ?? fs.mkdtempSync(path.join(os.tmpdir(), 'zcode-ui-snapshot-'));
const homeDir = fs.mkdtempSync(path.join(os.tmpdir(), 'zcode-ui-snapshot-home-'));

const expected = [
  { name: 'main-light-1280x800.png', width: 1280, height: 800 },
  { name: 'main-dark-1280x800.png', width: 1280, height: 800 },
  { name: 'main-dark-drawer-1600x960.png', width: 1600, height: 960 },
  { name: 'empty-welcome-dark-1280x800.png', width: 1280, height: 800 },
  { name: 'command-palette-dark-1280x800.png', width: 1280, height: 800 },
  { name: 'settings-dark-1280x800.png', width: 1280, height: 800 },
  { name: 'settings-stats-dark-1280x800.png', width: 1280, height: 800 },
];

const log = (line) => process.stderr.write(line + '\n');
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function pngSize(file) {
  const buffer = fs.readFileSync(file);
  if (buffer.length < 24 || buffer.toString('ascii', 1, 4) !== 'PNG') return null;
  return { width: buffer.readUInt32BE(16), height: buffer.readUInt32BE(20), bytes: buffer.length };
}

async function waitForFile(file, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (fs.existsSync(file)) return true;
    await sleep(100);
  }
  return false;
}

async function main() {
  if (!fs.existsSync(app)) {
    log(`[snapshot] app binary missing: ${app}`);
    log('[snapshot] publish first: dotnet publish src/ZCode.App -c Release -r linux-x64 -p:PublishAot=true');
    process.exit(2);
  }

  fs.mkdirSync(outDir, { recursive: true });
  const display = isWin ? null : ':' + (70 + Math.floor(Math.random() * 20));
  let xvfb = null;
  if (!isWin) {
    xvfb = spawn('Xvfb', [display, '-screen', '0', '1920x1200x24'], { stdio: 'ignore' });
    const socket = `/tmp/.X11-unix/X${display.slice(1)}`;
    if (!(await waitForFile(socket, 15000))) {
      log(`[snapshot] Xvfb did not start on ${display}`);
      xvfb.kill('SIGTERM');
      process.exit(3);
    }
  }

  const env = {
    ...process.env,
    HOME: homeDir,
    USERPROFILE: homeDir,
    ZCODE_HOME: path.join(homeDir, '.zcode'),
    ZCODE_MOCK: '1',
    ZCODE_MOCK_RICH: '1',
    ZCODE_SNAPSHOT_DIR: outDir,
  };
  if (!isWin) env.DISPLAY = display;
  delete env.ZCODE_E2E;
  delete env.ZCODE_E2E_REPORT;

  log(`[snapshot] launching ${app} (${isWin ? 'windows' : display})`);
  const child = spawn(app, [], { env, stdio: ['ignore', 'pipe', 'pipe'] });
  const logs = [];
  child.stdout.on('data', (chunk) => logs.push(chunk.toString('utf8')));
  child.stderr.on('data', (chunk) => {
    logs.push(chunk.toString('utf8'));
    if (process.env.SNAPSHOT_VERBOSE === '1') process.stderr.write(chunk);
  });

  const result = await new Promise((resolve) => {
    const timer = setTimeout(() => resolve({ timeout: true }), timeoutSeconds * 1000);
    child.on('error', (error) => {
      clearTimeout(timer);
      resolve({ error });
    });
    child.on('exit', (code, signal) => {
      clearTimeout(timer);
      resolve({ code, signal });
    });
  });

  if (xvfb) xvfb.kill('SIGTERM');

  if (result.timeout) {
    log(`[snapshot] timed out after ${timeoutSeconds}s`);
    child.kill('SIGKILL');
  }
  if (result.error) log(`[snapshot] spawn failed: ${result.error.message}`);
  if (result.code !== 0) {
    log(`[snapshot] app exited with code=${result.code} signal=${result.signal}`);
    process.stderr.write(logs.join(''));
  }

  let ok = result.code === 0;
  const failures = [];
  for (const item of expected) {
    const file = path.join(outDir, item.name);
    let itemOk = true;
    if (!fs.existsSync(file)) {
      failures.push(`${item.name}: missing`);
      itemOk = false;
    } else {
      const size = pngSize(file);
      if (!size) {
        failures.push(`${item.name}: not a PNG`);
        itemOk = false;
      } else {
        if (size.bytes <= 10 * 1024) {
          failures.push(`${item.name}: ${size.bytes} bytes (<= 10 KB)`);
          itemOk = false;
        }
        if (size.width !== item.width || size.height !== item.height) {
          failures.push(`${item.name}: ${size.width}x${size.height} (expected ${item.width}x${item.height})`);
          itemOk = false;
        }
        if (itemOk) {
          log(`[snapshot] PASS ${item.name} ${size.width}x${size.height} ${(size.bytes / 1024).toFixed(0)} KB`);
        }
      }
    }
    if (!itemOk) ok = false;
  }

  if (failures.length > 0) {
    for (const failure of failures) log(`[snapshot] FAIL ${failure}`);
  }

  const cleanupHome = () => fs.rmSync(homeDir, { recursive: true, force: true });

  if (!ok) {
    cleanupHome();
    log('[snapshot] leaving output for inspection: ' + outDir);
    log('[snapshot] app log tail:');
    process.stderr.write(logs.slice(-20).join(''));
    process.exit(1);
  }

  log(`[snapshot] ok: ${expected.length}/${expected.length} PNGs > 10 KB` +
    (keep || explicitOut ? ` in ${outDir}` : ' (temporary output cleaned)'));
  if (!keep && !explicitOut) {
    fs.rmSync(outDir, { recursive: true, force: true });
  }
  cleanupHome();
  process.exit(0);
}

main().catch((error) => {
  log('[snapshot] fatal: ' + (error?.stack ?? error));
  process.exit(1);
});
