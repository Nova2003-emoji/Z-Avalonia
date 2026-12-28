// run-e2e.mjs — end-to-end verification for ZCode Avalonia.
//
// Default architecture (pure in-process .NET 10 ZCode.Host):
//   ZCode.App (AOT) [in-process ZCode.Host] ──stdio──▶ real zcode-agent ──▶ local OpenAI-compatible mock
//
// Process-tree memory & orphan checks traverse ALL descendants from ZCode.App's PID via proc-tree.mjs,
// covering both native SEA agents (zcode-agent) and Node agents (node zcode.cjs).
//
// Usage: node run-e2e.mjs [--skip-app] [--app <path to ZCode.App>] [--keep]
// Build note: publishing an AOT binary specifically for harness runs needs -p:ZCodeIncludeDevHarnesses=true
// (production AOT defaults to false and strips the E2E/perf/snapshot harnesses).

import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { spawn, spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { METRIC_BASIS, findOrphans, sampleProcessTree } from './proc-tree.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '../..');
const args = process.argv.slice(2);
const flag = (name, fallback = null) => {
  const index = args.indexOf(name);
  return index >= 0 && args[index + 1] !== undefined ? args[index + 1] : fallback;
};
const has = (name) => args.includes(name);

const HOME = process.env.E2E_HOME ?? '/tmp/zcode-avalonia-e2e-home';
const WORKSPACE = path.join(HOME, 'workspace');
const REPORT_DIR = process.env.E2E_REPORT_DIR ?? path.join(HOME, 'reports');
const APP = flag('--app', process.env.ZCODE_E2E_APP ?? path.join(repo, 'artifacts/linux-aot/ZCode.App'));
const AGENT_ENTRY = process.env.ZCODE_AGENT_ENTRY ?? resolveAgentEntry();
const IDLE_TTL = Number(process.env.E2E_IDLE_TTL_SECS ?? 5);
const KEEP = has('--keep');

const results = [];
const memory = [];
let provider = null;
let providerUrl = null;

const log = (line) => process.stderr.write(line + '\n');

/** Newest installed official `zcode.cjs` (env override wins); keeps the script machine-neutral. */
function resolveAgentEntry() {
  const releases = path.join(process.env.HOME ?? '', '.zcode/server/releases');
  try {
    const candidates = fs
      .readdirSync(releases)
      .map((name) => path.join(releases, name, 'runtime/zcode.cjs'))
      .filter((entry) => fs.existsSync(entry));
    return candidates.sort().pop() ?? '';
  } catch {
    return '';
  }
}
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function record(group, name, ok, detail = '') {
  results.push({ group, name, ok, detail });
  log(`[e2e] ${ok ? 'PASS' : 'FAIL'} ${group}/${name}${detail ? ' — ' + detail : ''}`);
  return ok;
}

function writeProviderConfig(baseUrl) {
  const dir = path.join(HOME, '.zcode/v2');
  fs.mkdirSync(dir, { recursive: true });
  const config = {
    schemaVersion: 1,
    config: {
      providerOrder: ['e2e-mock'],
      providerConfigRules: {
        providerRules: [
          {
            providerId: 'e2e-mock',
            providerName: 'E2E Mock',
            enabled: true,
            config: {
              group: 'standard-personal',
              access: { type: 'api-key', apiKey: 'test-e2e-key-placeholder' },
              api: { type: 'openai-chat-completions', baseUrl },
              personalModelIds: ['mock-model'],
              modelOrder: ['mock-model'],
            },
          },
        ],
      },
      modelConfigRules: {
        providerModelRules: [
          {
            providerId: 'e2e-mock',
            modelId: 'mock-model',
            config: {
              enabled: true,
              properties: {
                contextWindow: 200000,
                inputFormat: {
                  supportsImage: false,
                  supportsVideo: false,
                  supportsAudio: false,
                  supportsPdf: false,
                },
                supportsToolCall: true,
                supportsJsonSchemaOutput: true,
                supportsMidConversationSystem: true,
              },
              optionSpecs: {
                reasoningLevel: { values: ['low', 'high', 'max'] },
                maxOutputTokens: { max: 32000 },
              },
            },
          },
        ],
        // Required by the personal-config schema: omitting it makes the agent reject the whole
        // file and fall back to an empty provider registry.
        manualProviderModelRules: [],
      },
      defaultModelSelection: { providerId: 'e2e-mock', modelId: 'mock-model' },
    },
  };
  fs.writeFileSync(path.join(dir, 'provider_config.json'), JSON.stringify(config, null, 2));
}

async function startProvider() {
  return await new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [path.join(here, 'mock-provider.mjs'), '--tag', 'e2e'], {
      stdio: ['ignore', 'pipe', 'inherit'],
    });
    let buffered = '';
    child.stdout.on('data', (chunk) => {
      buffered += chunk.toString('utf8');
      const line = buffered.split('\n').find((entry) => entry.trim().startsWith('{'));
      if (!line) return;
      resolve({ child, info: JSON.parse(line) });
    });
    child.on('error', reject);
  });
}

// Phase B: NativeAOT ZCode.App

async function phaseApp() {
  log('[e2e] phase B: ZCode.App (in-process ZCode.Host) → agent');
  if (!fs.existsSync(APP)) {
    record('B', 'app binary', false, `missing ${APP} (run dotnet publish first)`);
    return;
  }

  fs.mkdirSync(REPORT_DIR, { recursive: true });
  const reportPath = path.join(REPORT_DIR, 'app-report.txt');
  fs.rmSync(reportPath, { force: true });

  // On Linux, own Xvfb so the child we wait on is the app itself (xvfb-run wraps the app in a
  // shell and hides its exit status). On Windows, launch ZCode.App.exe directly.
  const isWin = process.platform === 'win32';
  const display = isWin ? null : ':' + (90 + Math.floor(Math.random() * 8));
  const xvfb = isWin ? null : spawn('Xvfb', [display, '-screen', '0', '1400x950x24'], { stdio: 'ignore' });
  if (!isWin) await waitForFile(`/tmp/.X11-unix/X${display.slice(1)}`, 15000);

  const appEnv = isWin
    ? {
        ...process.env,
        HOME,
        USERPROFILE: HOME,
        ZCODE_E2E: '1',
        ZCODE_E2E_REPORT: reportPath,
        ZCODE_E2E_AUTO_APPROVE: 'allow',
        ZCODE_AGENT_ENTRY: AGENT_ENTRY,
      }
    : {
        HOME,
        PATH: process.env.PATH,
        DISPLAY: display,
        ZCODE_E2E: '1',
        ZCODE_E2E_REPORT: reportPath,
        ZCODE_E2E_AUTO_APPROVE: 'allow',
        ZCODE_AGENT_ENTRY: AGENT_ENTRY,
      };

  const child = spawn(APP, [], {
    cwd: WORKSPACE,
    env: appEnv,
    stdio: ['ignore', 'pipe', 'pipe'],
  });

  const appLog = [];
  child.stdout.on('data', (chunk) => appLog.push(chunk.toString('utf8')));
  child.stderr.on('data', (chunk) => {
    const text = chunk.toString('utf8');
    appLog.push(text);
    if (process.env.E2E_VERBOSE === '1') process.stderr.write(text);
  });

  const samples = [];
  const observedDescendants = new Set();
  let sampling = true;
  const sampler = (async () => {
    while (sampling) {
      const sample = sampleProcessTree(child.pid);
      if (sample && sample.app) {
        samples.push(sample);
        for (const pid of sample.descendantPids) observedDescendants.add(pid);
      }
      await sleep(1000);
    }
  })();

  const exited = await new Promise((resolve) => {
    const timer = setTimeout(() => resolve({ timeout: true }), 600000);
    child.on('exit', (code, signal) => {
      clearTimeout(timer);
      resolve({ code, signal });
    });
  });

  sampling = false;
  await sampler;
  if (xvfb) xvfb.kill('SIGTERM');

  const report = fs.existsSync(reportPath) ? fs.readFileSync(reportPath, 'utf8') : '';
  const values = Object.fromEntries(
    report
      .split('\n')
      .map((line) => line.trim())
      .filter((line) => line.includes('='))
      .map((line) => [line.slice(0, line.indexOf('=')), line.slice(line.indexOf('=') + 1)]),
  );

  const maxOf = (fn) => Math.max(0, ...samples.map((s) => fn(s) ?? 0));
  const idleSamples = samples.filter((sample) => sample.app && sample.agentTotal.count === 0);
  const idle = idleSamples.length > 0 ? idleSamples[idleSamples.length - 1] : null;

  memory.push({
    phase: 'B:app',
    metricBasis: METRIC_BASIS,
    samples: samples.length,
    peak: {
      app: { rssMb: round(maxOf((s) => s.app.rssMb)), pssOrPrivateMb: round(maxOf((s) => s.app.pssOrPrivateMb)) },
      agents: {
        maxCount: maxOf((s) => s.agentTotal.count),
        rssMb: round(maxOf((s) => s.agentTotal.rssMb)),
        pssOrPrivateMb: round(maxOf((s) => s.agentTotal.pssOrPrivateMb)),
      },
      tree: {
        maxProcessCount: maxOf((s) => s.tree.processCount),
        rssMb: round(maxOf((s) => s.tree.rssMb)),
        pssOrPrivateMb: round(maxOf((s) => s.tree.pssOrPrivateMb)),
      },
    },
    idleWithoutAgent: idle
      ? {
          app: { rssMb: round(idle.app.rssMb), pssOrPrivateMb: round(idle.app.pssOrPrivateMb) },
          tree: {
            processCount: idle.tree.processCount,
            rssMb: round(idle.tree.rssMb),
            pssOrPrivateMb: round(idle.tree.pssOrPrivateMb),
          },
        }
      : null,
  });

  record('B', 'app exit', exited.code === 0, `code=${exited.code} signal=${exited.signal}`);
  record('B', 'app report', Object.keys(values).length > 0, `${Object.keys(values).length} keys`);
  record('B', 'host.hello via AOT app', values['init.connected'] === 'true', values['init.host'] ?? '');
  record('B', 'no mock fallback', values['init.mock'] === 'false', `mock=${values['init.mock']}`);
  record('B', 'session created', Boolean(values['session.id']), values['session.id'] ?? '');
  record('B', 'project list loaded by AOT UI',
    values['projects.error'] === '' && Number(values['projects.loaded'] ?? 0) >= 1,
    `projects=${values['projects.loaded']} first=${values['projects.first'] ?? '?'} error=${values['projects.error'] || 'none'}`);
  record('B', 'streaming rendered', values['stream.completed'] === 'true' && values['stream.code_block'] === 'true',
    `rows=${values['stream.rows']} total=${values['stream.total_rows']}`);
  record('B', 'first turn has one user row',
    values['stream.user_rows'] === '1' && values['stream.rows'] === '2',
    `rows=${values['stream.rows']} user=${values['stream.user_rows']} assistant=${values['stream.assistant_rows']}`);
  record('B', 'code highlight surface', Number(values['renderer.matches'] ?? 0) > 0,
    `matches=${values['renderer.matches']}`);
  record('B', 'rust syntax highlighting',
    values['renderer.highlighter_wired'] === 'true' &&
      values['renderer.rust_supported'] === 'true' &&
      Number(values['renderer.highlight_colors'] ?? 0) >= 3,
    `wired=${values['renderer.highlighter_wired']} rust=${values['renderer.rust_supported']} colors=${values['renderer.highlight_colors']}`);
  record('B', 'desktop notification event',
    values['notification.focus'] === 'true' && values['notification.event'] === 'true' &&
      values['notification.probe'] !== '0' && values['notification.activate'] === 'true',
    `kind=${values['notification.kind']} probe=${values['notification.probe']}`);
  record('B', 'notification setting round-trip',
    values['notification.setting'] === 'true' && values['notification.setting.reload'] === 'true');
  record('B', 'permission round-trip', values['interaction.resolved'] === 'true',
    `count=${values['interaction.count']}`);
  record('B', 'interrupt', values['interrupt.stopped'] === 'true', `streaming=${values['interrupt.streaming']}`);
  record('B', 'idle reap observed', values['reap.observed'] === 'true', values['reap.status'] ?? '');
  record('B', 'auto recovery', values['reap.recovered'] === 'true',
    `rows=${values['reap.rows_after']} status=${values['reap.status_after'] ?? ''}`);
  record('B', 'git panel', values['git.repository'] === 'true' && Number(values['git.changes'] ?? 0) > 0,
    `files=${values['git.changes']} branch=${values['git.branch'] ?? '?'}`);
  record('B', 'git diff preview', values['git.diff'] === 'true', `bytes=${values['git.diff.bytes'] ?? 0}`);
  record('B', 'files panel (list/read/write/search)',
    Number(values['fs.entries'] ?? 0) >= 1 &&
      values['fs.read'] === 'true' && values['fs.write'] === 'true' && values['fs.search'] === 'true',
    `entries=${values['fs.entries']} path=${values['fs.path'] ?? '?'}`);
  record('B', 'settings + user instructions',
    values['setting.get'] === 'true' && values['setting.user_instructions'] === 'true',
    `providers=${values['provider.list']}`);
  record('B', 'provider save/toggle/delete',
    values['provider.list'] === 'true' && values['provider.save'] === 'true' &&
      values['provider.setEnabled'] === 'true' && values['provider.delete'] === 'true');
  record('B', 'mcp manage panel',
    values['mcp.list'] === 'true' && values['mcp.save'] === 'true' &&
      values['mcp.setEnabled'] === 'true' && values['mcp.delete'] === 'true');
  record('B', 'skills manage panel',
    values['skills.list'] === 'true' && values['skills.save'] === 'true' &&
      values['skills.read'] === 'true' && values['skills.setEnabled'] === 'true' &&
      values['skills.delete'] === 'true');
  record('B', 'subagents manage panel',
    values['subagents.list'] === 'true' && values['subagents.save'] === 'true' &&
      values['subagents.setEnabled'] === 'true' && values['subagents.delete'] === 'true');
  record('B', 'automation manage panel',
    values['automation.list'] === 'true' && values['automation.create'] === 'true' &&
      values['automation.pause'] === 'true' && values['automation.resume'] === 'true' &&
      values['automation.update'] === 'true' && values['automation.delete'] === 'true');
  record('B', 'off-peak local boundary',
    values['offpeak.list'] === 'true' && values['offpeak.support'] === 'true');
  record('B', 'removed project remove/restore',
    values['project.remove'] === 'true' && values['project.remove.again'] === 'true' &&
      values['project.restore'] === 'true');
  record('B', 'M6.3 composer completion',
    values['m63.mentions'] === 'true' && values['m63.commands'] === 'true' &&
      values['m63.mentions.accept'] === 'true',
    `mentions=${values['m63.mentions.count'] ?? '?'} usage=${values['m63.context.usage'] ?? '?'}`);
  record('B', 'M6.3 context + compact',
    values['m63.compact'] === 'true', `phase=${values['m63.context.phase'] ?? '?'}`);
  record('B', 'M6.3 plans + background panels',
    values['m63.plans'] === 'true' && values['m63.background'] === 'true');
  record('B', 'M6.3 plugins page',
    values['m63.plugins'] === 'true' && values['m63.plugins.capability'] === 'true');
  record('B', 'M6.3 trust window',
    values['m63.trust'] === 'true' && values['m63.trust.hooks'] === 'true');
  record('B', 'M6.4 workflows',
    values['m64.workflows'] === 'true' && values['m64.workflowRuns'] === 'true' &&
      values['m64.workflowPolicy'] === 'true',
    `runs=${values['m64.workflowRuns.status'] ?? '?'} policy=${values['m64.workflowPolicy']}`);
  record('B', 'M6.4 memory',
    values['m64.memory.list'] === 'true' && values['m64.memory.save'] === 'true' &&
      values['m64.memory.read'] === 'true' && values['m64.memory.delete'] === 'true' &&
      values['m64.memory.clear'] === 'true');
  record('B', 'M6.4 session goal',
    values['m64.goal'] === 'true' && values['m64.goal.set'] === 'true' &&
      values['m64.goal.clear'] === 'true',
    values['m64.goal.status'] ?? '');
  record('B', 'M6.4 input prediction',
    values['m64.inputPrediction'] === 'true', values['m64.inputPrediction.status'] ?? '');
  record('B', 'M6.4 diagnostics + editors',
    values['m64.diagnostics.list'] === 'true' && values['m64.diagnostics.export'] === 'true' &&
      values['m64.system.editors'] === 'true' && values['m64.preferences'] === 'true',
    `editors=${values['m64.system.editors.status'] ?? '?'} prefs=${values['m64.preferences.status'] ?? '?'}`);

  record('B', 'pty terminal via host', values['pty.opened'] === 'true' && values['pty.output'] === 'true' &&
    values['pty.closed'] === 'true', `shell=${values['pty.shell'] ?? '?'}`);
  record('B', 'settings metrics', values['settings.metrics'] === 'true',
    `models=${values['model.catalog']} selected=${values['model.selected'] ?? '?'}`);
  record('B', 'memory sampled', samples.length > 0, `${samples.length} samples (1 s cadence)`);

  await sleep(1500);
  const leftover = findOrphans(child.pid, Array.from(observedDescendants));
  record('B', 'zero orphan processes', leftover.length === 0,
    leftover.length === 0
      ? 'app + all descendants gone'
      : `leftover pids ${leftover.map((p) => `${p.pid}(${p.comm})`).join(',')}`);

  return { values, appLog, samples };
}

function round(value) {
  return Math.round(value * 10) / 10;
}

async function waitForFile(pathname, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (fs.existsSync(pathname)) return true;
    await sleep(100);
  }
  return false;
}

async function waitForPid(probe, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const pid = probe();
    if (pid) return pid;
    await sleep(200);
  }
  return null;
}

async function main() {
  fs.rmSync(HOME, { recursive: true, force: true });
  fs.mkdirSync(WORKSPACE, { recursive: true });
  fs.mkdirSync(REPORT_DIR, { recursive: true });
  fs.writeFileSync(path.join(WORKSPACE, 'README.md'), '# e2e workspace\n');

  // Real repo so the git.* assertions exercise the audited git module, then leave the file dirty.
  const git = (...gitArgs) =>
    spawnSync('git', gitArgs, { cwd: WORKSPACE, encoding: 'utf8' });
  git('init', '-q');
  git('config', 'user.email', 'e2e@example.com');
  git('config', 'user.name', 'E2E');
  git('config', 'commit.gpgsign', 'false');
  git('add', 'README.md');
  git('commit', '-q', '-m', 'chore: e2e seed');
  fs.appendFileSync(path.join(WORKSPACE, 'README.md'), '\ne2e git change\n');

  const started = await startProvider();
  provider = started.child;
  providerUrl = started.info.url;
  log(`[e2e] provider ${started.info.url}`);
  writeProviderConfig(started.info.url);

  if (!has('--skip-app')) {
    try {
      await phaseApp();
    } catch (error) {
      record('B', 'phase completed', false, error.message);
    }
  }

  provider.kill('SIGTERM');

  // Table output
  console.log('\n=== E2E results ===');
  for (const item of results) {
    console.log(`${item.ok ? 'PASS' : 'FAIL'}\t${item.group}\t${item.name}\t${item.detail}`);
  }
  const failed = results.filter((item) => !item.ok);
  console.log(`\n${results.length - failed.length}/${results.length} checks passed`);

  const memoryPath = path.join(REPORT_DIR, 'memory-phases.json');
  fs.writeFileSync(memoryPath, JSON.stringify(memory, null, 2));
  console.log(`memory: ${memoryPath}`);
  console.log(`reports: ${REPORT_DIR}`);

  if (!KEEP) {
    // Write the report before cleanup so it survives the isolated HOME removal.
    const keepPath = path.join(repo, 'artifacts/e2e');
    fs.mkdirSync(keepPath, { recursive: true });
    fs.copyFileSync(memoryPath, path.join(keepPath, 'memory-phases.json'));
    for (const name of fs.readdirSync(REPORT_DIR)) {
      fs.copyFileSync(path.join(REPORT_DIR, name), path.join(keepPath, name));
    }
    fs.rmSync(HOME, { recursive: true, force: true });
  }

  process.exit(failed.length === 0 ? 0 : 1);
}

main().catch((error) => {
  log(`[e2e] FAILED: ${error.stack ?? error.message}`);
  provider?.kill('SIGTERM');
  process.exit(1);
});
