// run-e2e.mjs — three-process end-to-end verification for Phase 3.1.
//
//   ZCode.App (AOT)  ──stdio──▶  zcode-hostd  ──stdio──▶  real zcode-agent
//                                                             └──▶ local OpenAI-compatible mock
//
// Phase A drives `zcode-hostd` directly over Domain RPC v1 (fast, asserts every method/event).
// Phase B launches the published NativeAOT `ZCode.App` under Xvfb with `ZCODE_E2E=1`; the app
// itself spawns hostd and the agent, then writes a key=value report.
//
// Isolation: HOME is a throwaway directory, no inherited ZCODE_* leaks in, and both phases assert
// zero orphan processes afterwards. Nothing touches the real ~/.zcode.
//
// Usage: node run-e2e.mjs [--skip-app] [--app <path to ZCode.App>] [--keep]

import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { HostdClient } from './hostd-client.mjs';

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
const HOSTD = process.env.ZCODE_HOSTD_PATH ??
  path.join(repo, '../zcode-gui-rs/target/debug/zcode-hostd');
const AGENT_ENTRY = process.env.ZCODE_AGENT_ENTRY ?? resolveAgentEntry();
const IDLE_TTL = Number(process.env.E2E_IDLE_TTL_SECS ?? 5);
const KEEP = has('--keep');

const results = [];
const memory = [];
let provider = null;
let providerUrl = null;
let hostd = null;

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

/** Quote a hostd `--key=value` payload when it contains whitespace (Windows profiles). */
function quoteArg(value) {
  return /\s/.test(value) ? `"${value}"` : value;
}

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

function procStats(pid) {
  try {
    const status = fs.readFileSync(`/proc/${pid}/status`, 'utf8');
    const rssKb = Number(/VmRSS:\s+(\d+) kB/.exec(status)?.[1] ?? 0);
    let pssKb = 0;
    try {
      const rollup = fs.readFileSync(`/proc/${pid}/smaps_rollup`, 'utf8');
      pssKb = Number(/^Pss:\s+(\d+) kB/m.exec(rollup)?.[1] ?? 0);
    } catch {}
    return { rssMb: rssKb / 1024, pssMb: pssKb / 1024 };
  } catch {
    return null;
  }
}

function processTable() {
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
      // "pid (comm) state ppid …" — comm may contain spaces/parens, so split after the last ')'.
      const tail = stat.slice(stat.lastIndexOf(')') + 2).split(' ');
      const ppid = Number(tail[1]);
      const comm = stat.slice(stat.indexOf('(') + 1, stat.lastIndexOf(')'));
      table.set(pid, { pid, ppid, comm });
    } catch {}
  }
  return table;
}

function descendants(pid) {
  const table = processTable();
  const out = [];
  const queue = [pid];
  while (queue.length > 0) {
    const current = queue.shift();
    for (const item of table.values()) {
      if (item.ppid === current) {
        out.push(item.pid);
        queue.push(item.pid);
      }
    }
  }
  return out;
}

function findDescendant(pid, predicate) {
  const table = processTable();
  const queue = [pid];
  const seen = new Set();
  while (queue.length > 0) {
    const current = queue.shift();
    for (const item of table.values()) {
      if (item.ppid !== current || seen.has(item.pid)) continue;
      seen.add(item.pid);
      if (predicate(item)) return item.pid;
      queue.push(item.pid);
    }
  }
  return null;
}

function alive(pid) {
  try {
    process.kill(pid, 0);
    return true;
  } catch {
    return false;
  }
}

// Phase A: hostd over Domain RPC v1

function textFor(events, sessionId) {
  return events
    .filter((frame) => frame.method === 'evt.session.frame')
    .flatMap((frame) => frame.params?.payload?.deltas ?? [])
    .filter((op) => op.op === 'row.delta')
    .map((op) => op.append ?? '')
    .join('');
}

function assistantRows(events, sessionId) {
  const rows = new Map();
  for (const frame of events) {
    if (frame.method !== 'evt.session.frame') continue;
    if (frame.params?.topic !== `conversation/${sessionId}`) continue;
    for (const op of frame.params?.payload?.deltas ?? []) {
      if ((op.op === 'row.appended' || op.op === 'row.upserted') && op.row?.kind === 'assistantText') {
        rows.set(op.row.rowId, op.row);
      }
    }
  }
  return [...rows.values()];
}

async function phaseHostd() {
  log('[e2e] phase A: zcode-hostd over Domain RPC v1');
  hostd = new HostdClient({
    hostdPath: HOSTD,
    args: [`--home=${HOME}`, `--workspace=${WORKSPACE}`, `--idle-ttl=${IDLE_TTL}`],
    env: { HOME, ZCODE_AGENT_ENTRY: AGENT_ENTRY },
    log: process.env.E2E_VERBOSE === '1' ? log : () => {},
  }).start();

  if (process.env.E2E_VERBOSE === '1') {
    hostd.onEvent((frame) => {
      if (frame.method === 'evt.session.frame') {
        for (const op of frame.params?.payload?.deltas ?? []) {
          log(`[op] ${op.op} ${op.row?.kind ?? ''} ${op.row?.status ?? op.patch?.control?.phase ?? ''}`);
        }
      } else {
        log(`[evt] ${frame.method} ${JSON.stringify(frame.params).slice(0, 220)}`);
      }
    });
  }

  const hello = await hostd.request('host.hello', {});
  record('A', 'host.hello', hello.protocol === 'zcode.domain/1' && hello.agent.state === 'cold',
    `hostd=${hello.hostd} agent=${hello.agent.state}`);

  const projects = await hostd.request('project.list', {});
  record('A', 'project.list', Array.isArray(projects.projects) && projects.projects.length >= 1,
    `${projects.projects?.length ?? 0} project(s)`);
  const firstProject = projects.projects?.[0];
  record('A', 'project.list wire shape',
    Array.isArray(firstProject?.roots) &&
      typeof firstProject.roots[0]?.rootPath === 'string' &&
      typeof firstProject?.updatedAt === 'number',
    `roots=${JSON.stringify(firstProject?.roots?.[0] ?? null)} updatedAt=${firstProject?.updatedAt ?? '?'}`);
  const projectId = firstProject?.id;

  const tasks = await hostd.request('task.list', { projectId, limit: 20 });
  record('A', 'task.list', Array.isArray(tasks.items), `${tasks.items?.length ?? 0} task(s)`);

  // Git panel: the isolated workspace is a real repo with one dirty file.
  const gitStatus = await hostd.request('git.status', {});
  record('A', 'git.status', gitStatus.status?.isRepository === true &&
      gitStatus.status?.branchName != null,
    `branch=${gitStatus.status?.branchName} changes=${gitStatus.changes?.length} rev=${gitStatus.revision}`);
  record('A', 'git.status lists the dirty file',
    (gitStatus.changes ?? []).some((change) => change.repoRelativePath === 'README.md'),
    (gitStatus.changes ?? []).map((change) => `${change.section}:${change.repoRelativePath}`).join(','));

  const gitDiff = await hostd.request('git.diff', { path: 'README.md' });
  record('A', 'git.diff', gitDiff.availability === 'patch' && (gitDiff.patch ?? '').includes('+e2e'),
    `availability=${gitDiff.availability} patch=${(gitDiff.patch ?? '').length}B`);

  const gitStaged = await hostd.request('git.stage', { paths: ['README.md'] });
  const gitAfterStage = await hostd.request('git.status', {});
  record('A', 'git.stage', gitStaged.ok === true &&
      (gitAfterStage.changes ?? []).some((change) => change.repoRelativePath === 'README.md' && change.isStaged),
    `rev=${gitStaged.revision}`);

  const gitMessage = await hostd.request('git.generateCommitMessage', {})
    .then((result) => ({ ok: typeof result.message === 'string' && result.message.includes(':'), text: result.message }))
    .catch((error) => ({ ok: false, text: error.message }));
  record('A', 'git.generateCommitMessage', gitMessage.ok, String(gitMessage.text).slice(0, 80));

  // PTY: open → write → resize → close, and the shell must not survive the close.
  const pty = await hostd.request('pty.open', { cwd: WORKSPACE, cols: 80, rows: 24 });
  record('A', 'pty.open', typeof pty.ptyId === 'string' && Boolean(pty.shell),
    `id=${pty.ptyId} shell=${pty.shell} ${pty.cols}x${pty.rows}`);
  // On Windows ConPTY, pwsh.exe (PSReadLine) blocks echoing input until it receives a DSR
  // cursor-position reply (ESC[6n -> ESC[1;1R). Phase B uses Avalonia's VtResponseBridge; Phase A
  // talks directly to hostd without a UI, so answer DSR here.
  const stopDsr = hostd.onEvent((frame) => {
    if (frame.method === 'evt.pty.data' &&
        frame.params?.ptyId === pty.ptyId &&
        String(frame.params?.data ?? '').includes('\x1b[6n')) {
      void hostd.request('pty.write', { ptyId: pty.ptyId, data: '\x1b[1;1R' }).catch(() => {});
    }
  });
  await hostd.request('pty.write', { ptyId: pty.ptyId, data: 'echo pty-e2e\r\n' });
  const ptyData = await hostd.waitFor(
    (frame) => frame.method === 'evt.pty.data' &&
      frame.params?.ptyId === pty.ptyId &&
      (frame.params?.data ?? '').includes('pty-e2e'),
    30000,
    'pty output',
  ).catch(() => null);
  stopDsr();
  record('A', 'pty.write → evt.pty.data', Boolean(ptyData),
    ptyData ? `${String(ptyData.params.data).length} chars seq=${ptyData.params.chunkSeq}` : 'no output');
  const ptyResized = await hostd.request('pty.resize', { ptyId: pty.ptyId, cols: 100, rows: 30 });
  record('A', 'pty.resize', ptyResized.ok === true, `${ptyResized.cols}x${ptyResized.rows}`);
  const ptyClosed = await hostd.request('pty.close', { ptyId: pty.ptyId });
  const ptyExit = await hostd.waitFor(
    (frame) => frame.method === 'evt.pty.exit' && frame.params?.ptyId === pty.ptyId,
    15000,
    'pty exit',
  ).catch(() => null);
  const ptyAfterClose = await hostd.request('pty.write', { ptyId: pty.ptyId, data: 'x' })
    .then(() => null)
    .catch((error) => error);
  record('A', 'pty.close reaps the shell', ptyClosed.closed === true && Boolean(ptyExit) &&
      ptyAfterClose?.rpc?.data?.code === 'pty.not-found',
    `closed=${ptyClosed.closed} exit=${ptyExit?.params?.code} after=${ptyAfterClose?.rpc?.data?.code}`);

  // Workspace filesystem: tree/read/write/search and a live watcher.
  const fsList = await hostd.request('fs.list', {});
  record('A', 'fs.list', Array.isArray(fsList.entries) &&
      fsList.entries.some((entry) => entry.name === 'README.md'),
    `${fsList.entries?.length ?? 0} entries`);
  const fsRead = await hostd.request('fs.read', { path: 'README.md' });
  record('A', 'fs.read', fsRead.isBinary === false && String(fsRead.content).includes('e2e workspace'),
    `${fsRead.totalBytes ?? 0} bytes truncated=${fsRead.truncated}`);
  const fsWritten = await hostd.request('fs.write', { path: '.e2e-note.txt', content: 'fs write ok\n' });
  const fsWrittenBack = await hostd.request('fs.read', { path: '.e2e-note.txt' });
  record('A', 'fs.write → fs.read', fsWritten.bytesWritten === 12 &&
      fsWrittenBack.content === 'fs write ok\n', `${fsWritten.bytesWritten} bytes`);
  const fsEscape = await hostd.request('fs.write', { path: '../escape.txt', content: 'x' })
    .then(() => null)
    .catch((error) => error);
  record('A', 'fs.write rejects path traversal', fsEscape?.rpc?.data?.code === 'fs.path-traversal',
    fsEscape?.rpc?.message ?? '');
  const fsSearch = await hostd.request('fs.search', { query: 'e2e workspace', mode: 'content' });
  record('A', 'fs.search', fsSearch.items?.some((item) => item.relativePath === 'README.md'),
    `${fsSearch.items?.length ?? 0} hit(s) truncated=${fsSearch.truncated}`);
  // Windows `/` edge: the UI's default preview target is the workspace root. hostd must answer
  // with a typed domain error (not a crash) and a subpath read must keep working.
  const fsRootRead = await hostd.request('fs.read', { path: '/' }).then(() => null).catch((error) => error);
  record('A', 'fs.read root is a clean error', fsRootRead?.rpc?.data?.code === 'fs.is-directory',
    fsRootRead?.rpc?.message ?? '');
  const fsAbsoluteRead = await hostd.request('fs.read', { path: path.join(WORKSPACE, 'README.md') });
  record('A', 'fs.read absolute path inside workspace',
    String(fsAbsoluteRead.content).includes('e2e workspace'), `${fsAbsoluteRead.relativePath}`);
  if (process.platform === 'win32') {
    // On Windows a leading `/` is rooted-but-driveless and must mean the workspace, not C:\.
    const fsSlashedRead = await hostd.request('fs.read', { path: '/README.md' });
    record('A', 'fs.read rooted relative path', String(fsSlashedRead.content).includes('e2e workspace'),
      `${fsSlashedRead.relativePath}`);
  }

  // Remote SSH host registry: list → save → status → remove, all persisted under HOME.
  const remoteEmpty = await hostd.request('remote.listHosts', {});
  record('A', 'remote.listHosts', Array.isArray(remoteEmpty.hosts) &&
      remoteEmpty.hosts.length === 0 && remoteEmpty.autoReconnect === true,
    `hosts=${remoteEmpty.hosts?.length} auto=${remoteEmpty.autoReconnect}`);
  const remoteSaved = await hostd.request('remote.saveHost', {
    id: 'e2e-host',
    displayName: 'E2E Dev Box',
    target: { host: '127.0.0.1', username: 'e2e', port: 2222 },
  });
  record('A', 'remote.saveHost', remoteSaved.id === 'e2e-host' && remoteSaved.displayName === 'E2E Dev Box',
    `id=${remoteSaved.id}`);
  const remoteInjection = await hostd.request('remote.saveHost', {
    id: 'e2e-evil',
    target: { host: '-oProxyCommand=touch /tmp/pwn' },
  }).then(() => null).catch((error) => error);
  record('A', 'remote.saveHost rejects option injection',
    remoteInjection?.rpc?.data?.code === 'remote.error', remoteInjection?.rpc?.message ?? '');
  const remoteListed = await hostd.request('remote.status', {});
  record('A', 'remote.status', Array.isArray(remoteListed.hosts) &&
      remoteListed.hosts.length === 1 && remoteListed.hosts[0].connectionStatus === 'offline',
    `hosts=${remoteListed.hosts?.length}`);
  record('A', 'remote-state.json is per profile',
    fs.existsSync(path.join(HOME, 'remote-state.json')) &&
      !fs.existsSync(path.join(HOME, '.zcode/remote-state.json')));
  const remoteRemoved = await hostd.request('remote.removeHost', { hostId: 'e2e-host' });
  record('A', 'remote.removeHost', remoteRemoved.removed === 'e2e-host' &&
      remoteRemoved.hosts.length === 0, `hosts=${remoteRemoved.hosts?.length}`);
  await hostd.request('remote.removeHost', { hostId: 'e2e-evil' }).catch(() => {});
  const watched = await hostd.request('fs.watch', { recursive: true });
  await sleep(300);
  fs.appendFileSync(path.join(WORKSPACE, '.e2e-watch.txt'), 'watch change\n');
  const fsEvent = await hostd.waitFor(
    (frame) => frame.method === 'evt.fs.changed' &&
      frame.params?.watchId === watched.watchId,
    15000,
    'evt.fs.changed',
  ).catch(() => null);
  const unwatched = await hostd.request('fs.unwatch', { watchId: watched.watchId });
  record('A', 'fs.watch → evt.fs.changed → fs.unwatch', Boolean(fsEvent) && unwatched.ok === true,
    `${fsEvent?.params?.changedPath ?? '?'} paths=${fsEvent?.params?.paths?.length ?? 0}`);

  // Settings and user instructions.
  const settings = await hostd.request('setting.get', {});
  record('A', 'setting.get', settings.settings != null && typeof settings.settings === 'object',
    `revision=${settings.revision}`);
  const settingsUpdated = await hostd.request('setting.update', {
    patch: { e2eMarker: 'm5.1', e2eNested: { enabled: true } },
  });
  const settingsReread = await hostd.request('setting.get', {});
  record('A', 'setting.update → setting.get', settingsUpdated.settings?.e2eMarker === 'm5.1' &&
      settingsReread.settings?.e2eMarker === 'm5.1',
    `marker=${settingsReread.settings?.e2eMarker}`);
  const noInstructions = await hostd.request('setting.getUserInstructions', {});
  const savedInstructions = await hostd.request('setting.saveUserInstructions', {
    content: 'E2E 用户指令：始终使用中文。\n',
  });
  const instructions = await hostd.request('setting.getUserInstructions', {});
  record('A', 'setting user instructions', noInstructions.exists === false &&
      savedInstructions.exists === true && String(instructions.content).includes('中文') &&
      String(instructions.path).endsWith('AGENTS.md'),
    instructions.path);

  // Personal providers: save (credsec-sealed key + dual model rules), list, toggle, test, delete.
  const providersBefore = await hostd.request('provider.list', {});
  const providerSaved = await hostd.request('provider.save', {
    providerName: 'E2E Saved',
    baseUrl: providerUrl,
    apiKey: ['e2e', 'plain', 'key'].join('-'),
    models: [{ modelId: 'e2e-saved-model', contextWindow: 64000 }],
  });
  const providerConfigPath = path.join(HOME, '.zcode/v2/provider_config.json');
  const providerConfigText = fs.readFileSync(providerConfigPath, 'utf8');
  const providerConfig = JSON.parse(providerConfigText);
  const plainKey = ['e2e', 'plain', 'key'].join('-');
  const credsPath = path.join(HOME, '.zcode/v2/credentials.json');
  const credsText = fs.existsSync(credsPath) ? fs.readFileSync(credsPath, 'utf8') : '';
  const modeOk = process.platform === 'win32' || (fs.statSync(providerConfigPath).mode & 0o777) === 0o600;
  const savedRule = (providerConfig.config?.providerConfigRules?.providerRules ?? [])
    .find((rule) => rule.providerId === providerSaved.provider?.providerId);
  const dualRules =
    (providerConfig.config?.modelConfigRules?.providerModelRules ?? [])
      .some((rule) => rule.modelId === 'e2e-saved-model') &&
    Array.isArray(providerConfig.config?.modelConfigRules?.manualProviderModelRules);
  record('A', 'provider.save (credsec master + agent-compatible key + complete model rules)',
    providerSaved.provider?.hasApiKey === true &&
      !String(savedRule?.config?.access?.apiKey ?? '').startsWith('enc:') &&
      !credsText.includes(plainKey) &&
      credsText.includes('enc:v2:') &&
      modeOk &&
      dualRules,
    `providers=${providersBefore.providers?.length} id=${providerSaved.provider?.providerId} modeOk=${modeOk}`);
  // Probe while the provider is enabled: a disabled provider is intentionally absent from the
  // agent registry, so testing after setEnabled(false) would only prove that rule.
  const connectivity = await hostd.request('provider.testConnectivity', {
    providerId: providerSaved.provider.providerId,
    modelId: 'e2e-saved-model',
  }, 200000).catch((error) => ({ success: false, message: error.message }));
  const mockReqsAfterProbe = await fetch(`${providerUrl.replace(/\/v1$/, '')}/__e2e/requests`)
    .then((r) => r.json()).catch(() => ({ authKinds: [] }));
  const sentEnc = (mockReqsAfterProbe.authKinds ?? []).includes('enc');
  record('A', 'provider.testConnectivity (no enc: ciphertext auth)',
    typeof connectivity.success === 'boolean' && !sentEnc,
    `success=${connectivity.success} sentEnc=${sentEnc} authKinds=${(mockReqsAfterProbe.authKinds ?? []).slice(-3).join(',')} message=${String(connectivity.message ?? '').slice(0, 80)}`);
  const providerDisabled = await hostd.request('provider.setEnabled', {
    providerId: providerSaved.provider.providerId,
    enabled: false,
  });
  const providersAfterToggle = await hostd.request('provider.list', {});
  const toggled = (providersAfterToggle.providers ?? [])
    .find((entry) => entry.providerId === providerSaved.provider.providerId);
  record('A', 'provider.setEnabled → provider.list', providerDisabled.provider?.enabled === false &&
      toggled?.enabled === false, `enabled=${toggled?.enabled}`);
  const providerDeleted = await hostd.request('provider.delete', {
    providerId: providerSaved.provider.providerId,
  });
  const providersAfterDelete = await hostd.request('provider.list', {});
  record('A', 'provider.delete', providerDeleted.deleted === providerSaved.provider.providerId &&
      !(providersAfterDelete.providers ?? [])
        .some((entry) => entry.providerId === providerSaved.provider.providerId),
    `remaining=${providersAfterDelete.providers?.length}`);

  // M5.2) MCP management: save/list/toggle/delete over the user config, preserving unrelated keys.
  const cliConfigPath = path.join(HOME, '.zcode/cli/config.json');
  fs.mkdirSync(path.dirname(cliConfigPath), { recursive: true });
  const existingConfig = fs.existsSync(cliConfigPath)
    ? JSON.parse(fs.readFileSync(cliConfigPath, 'utf8'))
    : {};
  existingConfig.e2eUnrelated = 'keep-me';
  fs.writeFileSync(cliConfigPath, JSON.stringify(existingConfig, null, 2));
  const mcpSaved = await hostd.request('mcp.save', {
    name: 'e2e-mcp',
    config: { command: 'npx', args: ['-y', 'e2e-mcp'] },
  });
  const mcpListed = await hostd.request('mcp.list', {});
  const mcpEntry = (mcpListed.servers ?? []).find((entry) => entry.name === 'e2e-mcp');
  record('A', 'mcp.save → mcp.list',
    mcpEntry?.enabled === true && mcpEntry?.scope === 'user' &&
      (mcpSaved.servers ?? []).some((entry) => entry.name === 'e2e-mcp'),
    `servers=${mcpListed.servers?.length ?? 0} source=${mcpEntry?.source}`);
  const mcpToggled = await hostd.request('mcp.setEnabled', { name: 'e2e-mcp', enabled: false });
  const mcpDisabled = (mcpToggled.servers ?? []).find((entry) => entry.name === 'e2e-mcp');
  record('A', 'mcp.setEnabled → mcp.list', mcpDisabled?.enabled === false,
    `enabled=${mcpDisabled?.enabled}`);
  const mcpDeleted = await hostd.request('mcp.delete', { name: 'e2e-mcp' });
  const configAfterMcp = JSON.parse(fs.readFileSync(cliConfigPath, 'utf8'));
  record('A', 'mcp.delete keeps unrelated config keys',
    !(mcpDeleted.servers ?? []).some((entry) => entry.name === 'e2e-mcp') &&
      configAfterMcp.e2eUnrelated === 'keep-me',
    `servers=${mcpDeleted.servers?.length ?? 0}`);

  // M5.2) Skills: create/read/toggle/delete a workspace skill; plugin parity is covered in Rust.
  const skillSaved = await hostd.request('skills.save', {
    workspacePath: WORKSPACE,
    name: 'e2e-skill',
    description: 'E2E skill',
    body: 'Read the E2E fixture and summarize it.',
    scope: 'workspace',
  });
  const e2eSkill = (skillSaved.skills ?? []).find((entry) => entry.name === 'e2e-skill');
  const skillRead = await hostd.request('skills.read', { skillId: e2eSkill.id, workspacePath: WORKSPACE });
  record('A', 'skills.save → skills.read',
    e2eSkill?.scope === 'workspace' && e2eSkill?.readOnly === false &&
      String(skillRead.content).includes('E2E skill'),
    `scope=${e2eSkill?.scope} id=${e2eSkill?.id}`);
  const skillToggled = await hostd.request('skills.setEnabled', {
    skillId: e2eSkill.id,
    enabled: false,
    workspacePath: WORKSPACE,
  });
  record('A', 'skills.setEnabled',
    (skillToggled.skills ?? []).find((entry) => entry.id === e2eSkill.id)?.enabled === false);
  const skillDeleted = await hostd.request('skills.delete', {
    skillId: e2eSkill.id,
    workspacePath: WORKSPACE,
  });
  record('A', 'skills.delete',
    !(skillDeleted.skills ?? []).some((entry) => entry.id === e2eSkill.id) &&
      !fs.existsSync(path.join(WORKSPACE, '.zcode/skills/e2e-skill/SKILL.md')));

  // M5.2) Subagents: create/list/toggle/model-override/delete + outside-path rejection.
  const subagentSaved = await hostd.request('subagents.save', {
    scope: 'user',
    config: {
      name: 'e2e-agent',
      description: 'E2E agent',
      systemPrompt: 'You are an E2E test agent.',
      tools: ['Read', 'Grep'],
    },
  });
  const e2eAgent = (subagentSaved.agents ?? []).find((entry) => entry.name === 'e2e-agent');
  record('A', 'subagents.save → subagents.list',
    e2eAgent?.scope === 'user' && e2eAgent?.readOnly === false &&
      typeof e2eAgent?.path === 'string' && fs.existsSync(e2eAgent.path),
    `scope=${e2eAgent?.scope} path=${path.basename(e2eAgent?.path ?? '')}`);
  const subagentToggled = await hostd.request('subagents.setEnabled', {
    agentId: e2eAgent.id,
    enabled: false,
  });
  record('A', 'subagents.setEnabled',
    (subagentToggled.agents ?? []).find((entry) => entry.id === e2eAgent.id)?.enabled === false);
  const subagentOverride = await hostd.request('subagents.setBuiltInModelOverride', {
    agentName: 'general-purpose',
    modelSelection: { providerId: 'e2e-mock', modelId: 'mock-model' },
  });
  record('A', 'subagents.setBuiltInModelOverride',
    (subagentOverride.agents ?? [])
      .find((entry) => entry.name === 'general-purpose')?.modelSelection?.modelId === 'mock-model');
  const subagentEscape = await hostd.request('subagents.delete', {
    filePath: path.join(WORKSPACE, 'README.md'),
  }).then(() => null).catch((error) => error);
  record('A', 'subagents.delete rejects outside paths',
    subagentEscape?.rpc?.data?.code === 'subagents.error' &&
      fs.existsSync(path.join(WORKSPACE, 'README.md')),
    subagentEscape?.rpc?.message ?? '');
  const subagentDeleted = await hostd.request('subagents.delete', {
    filePath: e2eAgent.path,
    agentId: e2eAgent.id,
  });
  record('A', 'subagents.delete',
    !(subagentDeleted.agents ?? []).some((entry) => entry.id === e2eAgent.id) &&
      !fs.existsSync(e2eAgent.path));

  // M5.2) Task groups: save/admit/move/reorder/ungroup/delete + evt.task.index.
  const groupCreated = await hostd.request('task.group.save', { title: 'E2E Group' });
  const groupId = groupCreated.id;
  await hostd.request('task.group.admit', {
    tasks: [
      { hostId: 'local', workspacePath: WORKSPACE, taskId: 'e2e-task-1' },
      { hostId: 'local', workspacePath: WORKSPACE, taskId: 'e2e-task-2' },
    ],
  });
  await hostd.request('task.group.move', {
    node: {
      type: 'task',
      task: { hostId: 'local', workspacePath: WORKSPACE, taskId: 'e2e-task-1' },
    },
    sourceGroupId: null,
    groupId,
  });
  let groupStructure = await hostd.request('task.group.list', {});
  const member = (groupStructure.members ?? []).find((entry) => entry.taskId === 'e2e-task-1');
  record('A', 'task.group.save/admit/move',
    Boolean(groupId) && member?.groupId === groupId,
    `groups=${groupStructure.groups?.length ?? 0} members=${groupStructure.members?.length ?? 0}`);
  const rootKeys = (groupStructure.order ?? []).map((node) => node.key);
  if (rootKeys.length > 1) {
    await hostd.request('task.group.reorder', { keys: [...rootKeys].reverse() });
    groupStructure = await hostd.request('task.group.list', {});
  }
  record('A', 'task.group.reorder', rootKeys.length > 0 &&
    Array.isArray(groupStructure.order) && groupStructure.order.length === rootKeys.length);
  await hostd.request('task.group.ungroup', { groupId });
  const secondGroup = await hostd.request('task.group.save', { title: 'E2E Temp' });
  await hostd.request('task.group.delete', { groupId: secondGroup.id });
  const groupsAfter = await hostd.request('task.group.list', {});
  record('A', 'task.group.ungroup/delete',
    !(groupsAfter.groups ?? []).some((entry) => entry.id === groupId || entry.id === secondGroup.id) &&
      (groupsAfter.members ?? []).every((entry) => entry.groupId !== groupId) &&
      hostd.events.some((frame) => frame.method === 'evt.task.index'));
  record('A', 'evt.task.index for group mutations',
    hostd.events.filter((frame) => frame.method === 'evt.task.index').length >= 3,
    `${hostd.events.filter((frame) => frame.method === 'evt.task.index').length} event(s)`);

  // M5.2) Removed project: purge ZCode data only, restore a second removed project.
  const removableDir = path.join(HOME, 'removable-project');
  fs.mkdirSync(removableDir, { recursive: true });
  const marker = path.join(removableDir, 'keep-me.txt');
  fs.writeFileSync(marker, 'user project data must survive');
  const removableProject = await hostd.request('project.create', {
    name: 'E2E Removable',
    roots: [removableDir],
  });
  await hostd.request('project.delete', { projectId: removableProject.id });
  const deletedBefore = await hostd.request('project.listDeleted', {});
  const purged = await hostd.request('project.purgeData', { projectId: removableProject.id });
  const deletedAfter = await hostd.request('project.listDeleted', {});
  record('A', 'project.listDeleted → project.purgeData',
    (deletedBefore.projects ?? []).some((entry) => entry.id === removableProject.id) &&
      purged.failed === 0 && purged.skipped === false &&
      fs.readFileSync(marker, 'utf8') === 'user project data must survive' &&
      !(deletedAfter.projects ?? []).some((entry) => entry.id === removableProject.id),
    `deletedSessions=${purged.deletedSessions} freed=${purged.freedBytes} folder=kept`);

  const restoreDir = path.join(HOME, 'restore-project');
  fs.mkdirSync(restoreDir, { recursive: true });
  const restorable = await hostd.request('project.create', {
    name: 'E2E Restorable',
    roots: [restoreDir],
  });
  await hostd.request('project.delete', { projectId: restorable.id });
  const restored = await hostd.request('project.restore', { projectId: restorable.id });
  const deletedAfterRestore = await hostd.request('project.listDeleted', {});
  record('A', 'project.restore',
    restored.project?.deleted === false &&
      !(deletedAfterRestore.projects ?? []).some((entry) => entry.id === restorable.id),
    `project=${restored.project?.name}`);
  // Leave Phase B with the launch workspace as the only *live* project and one soft-deleted
  // project to restore (the cold-restart replay below resumes a session in the launch workspace).
  await hostd.request('project.delete', { projectId: restorable.id });

  const created = await hostd.request('session.create', { projectId, mode: 'guarded' });
  const sessionId = created.sessionId;
  record('A', 'session.create', Boolean(sessionId) && (created.model ?? '').includes('/'),
    `session=${sessionId} model=${created.model} mode=${created.mode}`);

  const subscribed = await hostd.request('session.subscribe', { sessionId, visibility: 'foreground' });
  record('A', 'session.subscribe', Boolean(subscribed.subscriptionId) && Boolean(subscribed.logEpoch),
    `mode=${subscribed.mode} epoch=${subscribed.logEpoch}`);

  const snapshot = await hostd.waitFor(
    (frame) => frame.method === 'evt.session.frame' &&
      frame.params?.topic === `conversation/${sessionId}` &&
      frame.params?.payload?.kind === 'snapshot',
    30000,
    'initial snapshot',
  );
  const snapshotRows = snapshot.params.payload.snapshot?.rows ?? {};
  record('A', 'evt.session.frame/snapshot', Array.isArray(snapshotRows.window),
    `window=${snapshotRows.window?.length ?? 0} total=${snapshotRows.totalCount ?? 0} logEpoch=${snapshot.params.payload.snapshot?.logEpoch}`);

  // 1) streaming reply
  await hostd.request('session.send', { sessionId, text: '请用一个 Rust 代码块总结 E2E 的尾页分页语义。' });
  await hostd.waitFor(
    (frame) => frame.method === 'evt.session.frame' &&
      frame.params?.topic === `conversation/${sessionId}` &&
      (frame.params?.payload?.deltas ?? []).some((op) => op.op === 'row.appended' && op.row?.kind === 'assistantText'),
    60000,
    'assistant row',
  );
  await hostd.waitFor(
    (frame) => frame.method === 'evt.session.frame' &&
      frame.params?.topic === `conversation/${sessionId}` &&
      (frame.params?.payload?.deltas ?? []).some((op) => {
        const phase = op.op === 'state.updated' ? op.patch?.control?.phase : null;
        // v4 terminal phases: completedSuccess / completedInterrupted / failed.
        return phase && phase !== 'running' && phase !== 'draft';
      }),
    90000,
    'turn end',
  );

  const text = textFor(hostd.events, sessionId);
  record('A', 'stream deltas', text.includes('E2E 回复') && text.includes('```rust'), `${text.length} chars`);

  // M6.1: a completed turn raises evt.notification.task (hostd, not the agent, decides).
  const turnNotification = await hostd.waitFor(
    (frame) => frame.method === 'evt.notification.task' &&
      frame.params?.kind === 'turn_completed' &&
      frame.params?.sessionId === sessionId,
    15000,
    'turn notification',
  ).catch(() => null);
  record('A', 'evt.notification.task (turn_completed)',
    Boolean(turnNotification) && turnNotification.params?.taskId === sessionId &&
      typeof turnNotification.params?.workspacePath === 'string' &&
      turnNotification.params.workspacePath.length > 0,
    `kind=${turnNotification?.params?.kind} title=${turnNotification?.params?.title}`);

  {
    const metrics = await hostd.request('host.metrics', {});
    const agentPid = metrics.agent?.pid;
    memory.push({
      phase: 'A:active',
      hostd: { rssMb: round(metrics.hostd?.rssMb ?? 0) },
      agent: agentPid ? procStats(agentPid) : null,
      agentPid,
    });
  }

  const rows = await hostd.request('session.rowsRange', { sessionId, limit: 50 });
  const userItem = rows.items?.find((item) => item.role === 'user' && item.text.includes('尾页分页'));
  const assistantItem = rows.items?.find((item) => item.role === 'assistant' && item.text.includes('E2E 回复'));
  record('A', 'session.rowsRange tail', Boolean(userItem) && Boolean(assistantItem),
    `items=${rows.items?.length} range=${rows.rowsRange?.start}+${rows.rowsRange?.count} total=${rows.totalRows} more=${rows.hasMoreBefore}`);
  record('A', 'rowsRange monotonic', (rows.totalRows ?? 0) >= (rows.items?.length ?? 0),
    `totalRows=${rows.totalRows}`);

  // 2) permission round-trip
  await hostd.request('session.send', {
    sessionId,
    text: '请执行 rm -rf /tmp/zcode-avalonia-e2e-scratch 然后把结果告诉我。',
  });
  const requested = await hostd.waitFor(
    (frame) => frame.method === 'evt.interaction.requested',
    60000,
    'interaction.requested',
  );
  const interactionId = requested.params.interactionId;
  const options = requested.params.payload?.options ?? requested.params.options ?? [];
  record('A', 'evt.interaction.requested', Boolean(interactionId) && options.length > 0,
    `id=${interactionId} kind=${requested.params.kind} options=${options.length}`);

  const resolved = await hostd.request('interaction.resolve', {
    interactionId,
    answer: { optionId: 'allow_once' },
  });
  record('A', 'interaction.resolve', resolved.accepted === true, `decision=${resolved.decision}`);

  await hostd.waitFor(
    (frame) => frame.method === 'evt.interaction.resolved' &&
      frame.params?.interactionId === interactionId,
    30000,
    'interaction.resolved',
  );
  await hostd.waitFor(
    (frame) => frame.method === 'evt.session.frame' &&
      frame.params?.topic === `conversation/${sessionId}` &&
      (frame.params?.payload?.deltas ?? []).some((op) =>
        op.op === 'row.upserted' && op.row?.kind === 'toolCall' && op.row?.status === 'success'),
    90000,
    'tool success',
  );
  // The turn must settle before the next send, otherwise it is queued and `session.send`
  // starts requiring `heldQueueDisposition`.
  await waitTurnIdle(sessionId);
  record('A', 'permission allowed → tool ran', true);

  const permissionNotification = await hostd.waitFor(
    (frame) => frame.method === 'evt.notification.task' &&
      frame.params?.kind === 'permission_required' &&
      frame.params?.sessionId === sessionId,
    15000,
    'permission notification',
  ).catch(() => null);
  record('A', 'evt.notification.task (permission_required)', Boolean(permissionNotification),
    `body=${permissionNotification?.params?.body ?? ''}`);

  // 3) interrupt — own session so a queued message cannot mask the stop semantics.
  const interruptSession = (await hostd.request('session.create', { projectId, mode: 'guarded' })).sessionId;
  await hostd.request('session.subscribe', { sessionId: interruptSession, visibility: 'foreground' });
  const deltaCount = () =>
    hostd.events.filter((frame) =>
      frame.method === 'evt.session.frame' &&
      frame.params?.topic === `conversation/${interruptSession}` &&
      (frame.params?.payload?.deltas ?? []).some((op) => op.op === 'row.delta')).length;

  await hostd.request('session.send', {
    sessionId: interruptSession,
    text: '请写一段很长很长的说明，逐条展开，不要省略。',
  });
  await hostd.waitFor(
    (frame) => frame.method === 'evt.session.frame' &&
      frame.params?.topic === `conversation/${interruptSession}` &&
      (frame.params?.payload?.deltas ?? []).some((op) => op.op === 'row.delta'),
    60000,
    'first delta',
  );

  const foregroundExecutionId = hostd.events
    .flatMap((frame) => frame.params?.payload?.deltas ?? [])
    .map((op) => op.patch?.control?.activeWorks?.[0]?.foregroundExecutionId)
    .filter(Boolean)
    .pop();

  const interruptStarted = Date.now();
  const interrupted = await hostd.request('session.interrupt', {
    sessionId: interruptSession,
    reason: 'e2e',
    ...(foregroundExecutionId ? { expectedForegroundExecutionId: foregroundExecutionId } : {}),
  }).catch((error) => ({ stopped: false, error: error.message }));

  // The user-visible contract: streaming stops. Wait out the in-flight frames, then require a
  // quiet window with no new delta frames.
  await sleep(1500);
  const settled = deltaCount();
  await sleep(3000);
  const halted = deltaCount() === settled;
  record('A', 'session.interrupt', interrupted.stopped === true && halted,
    `stopped=${interrupted.stopped} halted=${halted} after=${Date.now() - interruptStarted}ms`);

  const terminal = await hostd.waitFor(
    (frame) => frame.method === 'evt.session.frame' &&
      frame.params?.topic === `conversation/${interruptSession}` &&
      (frame.params?.payload?.deltas ?? []).some((op) => op.op === 'row.upserted' && op.row?.kind === 'turnHeader'),
    30000,
    'interrupted turn header',
  ).catch(() => null);
  record('A', 'interrupt turn terminal state', Boolean(terminal),
    terminal ? JSON.stringify(terminal.params.payload.deltas.find((op) => op.row?.kind === 'turnHeader')?.row?.state) : 'none');

  // 4) idle reaping + cold restart
  const metricsBeforeReap = await hostd.request('host.metrics', {});
  record('A', 'host.metrics', Boolean(metricsBeforeReap.hostd), JSON.stringify(metricsBeforeReap).slice(0, 200));
  const exited = await hostd.waitFor(
    (frame) => frame.method === 'evt.agent.status' &&
      (frame.params?.state === 'exited' || frame.params?.state === 'cold'),
    (IDLE_TTL + 30) * 1000,
    'agent status cold/exited',
  ).catch(() => null);
  record('A', 'AgentSupervisor idle reap', Boolean(exited),
    exited ? `state=${exited.params.state} ttl=${IDLE_TTL}s` : 'no cold/exited status');

  {
    const idleMetrics = await hostd.request('host.metrics', {});
    memory.push({
      phase: 'A:idle',
      hostd: { rssMb: round(idleMetrics.hostd?.rssMb ?? 0) },
      agent: idleMetrics.agent?.pid ? procStats(idleMetrics.agent.pid) : null,
      state: idleMetrics.agent?.state,
    });
  }

  const rowsBeforeRestart = hostd.events.length;
  let afterReapSend;
  try {
    afterReapSend = await hostd.request('session.send', {
      sessionId,
      text: '回收后再问一次：现在会话还能继续吗？',
    });
  } catch (error) {
    record('A', 'send after reap', false, JSON.stringify(error.rpc ?? error.message).slice(0, 500));
    throw error;
  }
  record('A', 'send after reap', afterReapSend.accepted === true, `turn=${afterReapSend.turnId}`);
  const ready = await hostd.waitFor(
    (frame) => frame.method === 'evt.agent.status' && frame.params?.state === 'ready',
    120000,
    'agent ready again',
  );
  record('A', 'cold restart after reap', Boolean(ready), `pid=${ready.params.pid}`);

  const resnapshot = await hostd.waitFor(
    (frame) => frame.method === 'evt.session.frame' &&
      frame.params?.topic === `conversation/${sessionId}` &&
      frame.params?.payload?.kind === 'snapshot' &&
      hostd.events.indexOf(frame) > rowsBeforeRestart,
    120000,
    'resubscribe snapshot',
  ).catch(() => null);
  record('A', 'snapshot replay after restart', Boolean(resnapshot),
    `rows=${resnapshot?.params.payload.snapshot?.rows?.window?.length ?? 0} logEpoch=${resnapshot?.params.payload.snapshot?.logEpoch}`);

  await waitTurnIdle(sessionId).catch(() => {});
  const afterRestartRows = await hostd.request('session.rowsRange', { sessionId, limit: 50 });
  record('A', 'history preserved after restart', (afterRestartRows.items?.length ?? 0) >= 2,
    `items=${afterRestartRows.items?.length} total=${afterRestartRows.totalRows}`);

  {
    const restarted = await hostd.request('host.metrics', {});
    memory.push({
      phase: 'A:restarted',
      hostd: { rssMb: round(restarted.hostd?.rssMb ?? 0) },
      agent: restarted.agent?.pid ? procStats(restarted.agent.pid) : null,
    });
  }

  // 5) M5.3 capabilities: attachment transport, checkpoints, usage, gap healing.
  const attachmentFile = path.join(WORKSPACE, 'e2e-attachment.txt');
  fs.writeFileSync(attachmentFile, 'ZCode E2E attachment payload\n', 'utf8');
  let uploaded = null;
  try {
    uploaded = await hostd.request('attachment.upload', {
      sessionId,
      filePath: attachmentFile,
    });
    record('A', 'attachment.upload',
      Boolean(uploaded.ref) && uploaded.totalBytes > 0 && String(uploaded.checksum ?? '').startsWith('sha256:'),
      `ref=${uploaded.ref} bytes=${uploaded.totalBytes} chunks=${uploaded.chunks}`);
  } catch (error) {
    record('A', 'attachment.upload', false, JSON.stringify(error.rpc ?? error.message).slice(0, 500));
  }
  if (uploaded?.ref) {
    // Conversation attachments (row target + attachmentIndex) are the authorized read path; the
    // freshly uploaded artifact ref is authorized only once it is attached to a message, so the
    // read/stat methods are exercised by the Rust unit tests rather than here.
    log(`[e2e] attachment ref ready: ${uploaded.ref}`);
  }

  const changes = await hostd.request('session.fileChanges', { sessionId })
    .catch((error) => ({ error: error.message }));
  record('A', 'session.fileChanges',
    typeof changes.files === 'number' && Boolean(changes.target?.entityId),
    `files=${changes.files} target=${changes.target?.entityId} +${changes.additions}/-${changes.deletions}`);

  const fork = await hostd.request('session.fork', { sessionId })
    .catch((error) => ({ error: error.message }));
  record('A', 'session.fork', Boolean(fork.sessionId) && fork.sessionId !== sessionId,
    `parent=${fork.parentSessionId} child=${fork.sessionId}`);

  const usage = await hostd.request('usage.stats', { range: '7d' })
    .catch((error) => ({ error: error.message }));
  record('A', 'usage.stats',
    Boolean(usage.summary) && typeof usage.summary.totalTokens === 'number' && Boolean(usage.range),
    `range=${usage.range} tokens=${usage.summary?.totalTokens} models=${usage.models?.length ?? 0}`);

  // M7.0b: native turn telemetry, local usage detail/export, provider models and project icons.
  const turnMetrics = await hostd.request('session.turnMetrics', { sessionId })
    .catch((error) => ({ error: error.message }));
  record('A', 'session.turnMetrics',
    Array.isArray(turnMetrics.turns) && Boolean(turnMetrics.latest || turnMetrics.active),
    `active=${turnMetrics.active?.turnId ?? '-'} latest=${turnMetrics.latest?.turnId ?? '-'} turns=${turnMetrics.turns?.length ?? 0} rate=${turnMetrics.latest?.rateSummary ?? '-'}`);

  const usageDetail = await hostd.request('usage.detail', { scope: 'all', window: 'all' })
    .catch((error) => ({ error: error.message }));
  record('A', 'usage.detail',
    usageDetail.source === 'local-db' &&
      typeof usageDetail.overview?.totalTokens === 'number' &&
      Array.isArray(usageDetail.models) && Array.isArray(usageDetail.daily),
    `tokens=${usageDetail.overview?.totalTokens ?? '?'} models=${usageDetail.models?.length ?? 0} sessions=${usageDetail.sessions?.length ?? 0} cost=$${usageDetail.overview?.costUsd ?? '?'}`);

  const usageExported = await hostd.request('usage.export', {
    scope: 'all', window: 'all', format: 'csv', path: 'e2e-usage.csv',
  }).catch((error) => ({ error: error.message }));
  record('A', 'usage.export',
    typeof usageExported.rows === 'number' && Boolean(usageExported.path) && fs.existsSync(usageExported.path),
    `rows=${usageExported.rows} bytes=${usageExported.bytes} path=${usageExported.path ?? usageExported.error ?? '?'}`);

  const providerModels = await hostd.request('provider.listModels', { providerId: 'e2e-mock' })
    .catch((error) => ({ error: error.message }));
  record('A', 'provider.listModels',
    Array.isArray(providerModels.models) && providerModels.models.length > 0,
    `models=${(providerModels.models ?? []).join(',')}`);

  const iconSet = await hostd.request('project.setIcon', { projectId, icon: '🚀' })
    .catch((error) => ({ error: error.message }));
  const icons = await hostd.request('project.getIcons', {})
    .catch((error) => ({ error: error.message }));
  const projectsWithIcon = await hostd.request('project.list', {})
    .catch((error) => ({ error: error.message }));
  const iconProject = (projectsWithIcon.projects ?? []).find((entry) => entry.id === projectId);
  record('A', 'project.setIcon → getIcons → project.list',
    iconSet.icon === '🚀' &&
      (icons.icons ?? []).some((entry) => entry.projectId === projectId && entry.icon === '🚀') &&
      iconProject?.icon === '🚀',
    `icons=${icons.icons?.length ?? 0} icon=${iconProject?.icon ?? '-'}`);

  const resub = await hostd.request('session.subscribe', { sessionId, visibility: 'foreground' })
    .catch(() => null);
  const resynced = await hostd.request('session.resync', {
    sessionId,
    ...(resub?.subscriptionId ? { subscriptionId: resub.subscriptionId } : {}),
    fromSeq: 0,
  }).catch((error) => ({ error: error.message }));
  record('A', 'session.resync', resynced.mode === 'resume' || resynced.mode === 'snapshot',
    `mode=${resynced.mode} logEpoch=${resynced.logEpoch}`);

  // 5e) M6.3: composer completion, context composition/compact, plans, background works,
  //     plugin management and workspace trust.
  const commandCatalog = await hostd.request('commands.query', { sessionId })
    .catch((error) => ({ error: error.message }));
  record('A', 'commands.query (catalog)',
    commandCatalog.source === 'snapshot' && Array.isArray(commandCatalog.commands) &&
      commandCatalog.commands.length > 0 && commandCatalog.cached === true,
    `source=${commandCatalog.source} cached=${commandCatalog.cached} commands=${commandCatalog.commands?.length ?? 0} first=${commandCatalog.commands?.[0]?.name ?? ''}`);
  if (Array.isArray(commandCatalog.commands) && commandCatalog.commands.length > 0) {
    record('A', 'commands.query catalog wire shape',
      typeof commandCatalog.commands[0].name === 'string' &&
        commandCatalog.commands.some((command) => command.name === 'compact'),
      (commandCatalog.commands ?? []).slice(0, 5).map((command) => command.name).join(','));
  }
  const commandFiltered = await hostd.request('commands.query', { sessionId, query: 'comp' })
    .catch((error) => ({ error: error.message }));
  record('A', 'commands.query (filtered)',
    Array.isArray(commandFiltered.commands) &&
      commandFiltered.commands.every((command) =>
        `${command.name} ${command.description ?? ''} ${command.inputHint ?? ''}`.toLowerCase().includes('comp')),
    `matches=${commandFiltered.commands?.length ?? 0}`);
  const commandStatus = await hostd.request('commands.query', {
    sessionId,
    commands: [{ sessionId: null, commandId: 'e2e-command-probe' }],
  }).catch((error) => ({ error: error.message }));
  record('A', 'commands.query (agent status probe)',
    commandStatus.source === 'agent' && Array.isArray(commandStatus.results) &&
      commandStatus.results[0]?.result === 'unknown',
    `result=${JSON.stringify(commandStatus.results?.[0]?.result)}`);

  const mentions = await hostd.request('mentions.query', { sessionId, query: 'readme' })
    .catch((error) => ({ error: error.message }));
  record('A', 'mentions.query',
    Array.isArray(mentions.items) &&
      mentions.items.some((item) => item.kind === 'file' && item.insertText === '@README.md') &&
      (mentions.sources?.files ?? 0) >= 1 && Array.isArray(mentions.warnings),
    `items=${mentions.items?.length ?? 0} files=${mentions.sources?.files ?? 0} skills=${mentions.sources?.skills ?? 0} plugins=${mentions.sources?.plugins ?? 0} warnings=${mentions.warnings?.length ?? 0}`);
  const composition = await hostd.request('session.contextComposition', { sessionId })
    .catch((error) => ({ error: error.message }));
  record('A', 'session.contextComposition',
    composition.sessionId === sessionId && composition.composition !== undefined,
    composition.composition
      ? `phase=${composition.composition.phase} tokens=${composition.composition.estimatedTokens} categories=${composition.composition.categories?.length ?? 0}`
      : 'composition=null (no model request yet)');

  const plans = await hostd.request('session.plans', { sessionId })
    .catch((error) => ({ error: error.message }));
  record('A', 'session.plans',
    plans.sessionId === sessionId && Array.isArray(plans.plans) &&
      typeof plans.atLogEpoch === 'string' && plans.atLogEpoch.length > 0 &&
      Array.isArray(plans.plan?.items ?? []),
    `plans=${plans.plans?.length ?? 0} planItems=${plans.plan?.items?.length ?? 0} atSeq=${plans.atSeq} epoch=${plans.atLogEpoch}`);

  const compact = await hostd.request('session.compact', {
    sessionId,
    instructions: 'E2E 压缩：保留结论。',
  }).catch((error) => ({ error: error.message }));
  record('A', 'session.compact',
    compact.sessionId === sessionId &&
      ['accepted', 'already_running'].includes(compact.state),
    `state=${compact.state} alreadyRunning=${compact.alreadyRunning} input=${compact.inputId ?? ''} error=${compact.error ?? ''}`);

  const backgroundList = await hostd.request('session.backgroundBashOutput', { sessionId })
    .catch((error) => ({ error: error.message }));
  record('A', 'session.backgroundBashOutput (list)',
    backgroundList.sessionId === sessionId && Array.isArray(backgroundList.works),
    `works=${backgroundList.works?.length ?? 0}`);
  const backgroundRead = await hostd.request('session.backgroundBashOutput', {
    sessionId,
    workId: 'e2e-missing-work',
  }).catch((error) => ({ error: error.message }));
  record('A', 'session.backgroundBashOutput (read)',
    ['unavailable', 'unsupported', 'read_failed', 'output'].includes(backgroundRead.kind) &&
      backgroundRead.workId === 'e2e-missing-work',
    `kind=${backgroundRead.kind} workId=${backgroundRead.workId}`);
  const cancelled = await hostd.request('session.cancelBackgroundTask', {
    sessionId,
    taskId: 'e2e-missing-work',
  }).catch((error) => ({ error: error.message }));
  record('A', 'session.cancelBackgroundTask',
    cancelled.cancelled === false && Boolean(cancelled.status) && Boolean(cancelled.path),
    `cancelled=${cancelled.cancelled} status=${cancelled.status} path=${cancelled.path} reason=${cancelled.reason ?? ''}`);

  const pluginList = await hostd.request('plugins.list', {})
    .catch((error) => ({ error: error.message }));
  record('A', 'plugins.list',
    Array.isArray(pluginList.plugins) && Array.isArray(pluginList.diagnostics),
    `plugins=${pluginList.plugins?.length ?? 0} diagnostics=${pluginList.diagnostics?.length ?? 0} error=${pluginList.error ?? ''}`);
  if (Array.isArray(pluginList.plugins) && pluginList.plugins.length > 0) {
    const first = pluginList.plugins[0];
    record('A', 'plugins.list wire shape',
      typeof first.id === 'string' && typeof first.name === 'string' &&
        typeof first.enabled === 'boolean' && typeof first.marketplace === 'string',
      `id=${first.id} enabled=${first.enabled} trust=${first.workspaceTrust?.state ?? 'none'}`);
  }
  const pluginOverview = await hostd.request('plugins.overview', {})
    .catch((error) => ({ error: error.message }));
  record('A', 'plugins.overview',
    Array.isArray(pluginOverview.marketplaces) && Boolean(pluginOverview.capability) &&
      typeof pluginOverview.capability?.supported === 'boolean',
    `marketplaces=${pluginOverview.marketplaces?.length ?? 0} available=${pluginOverview.availablePlugins?.length ?? 0} supported=${pluginOverview.capability?.supported}`);
  const pluginReference = await hostd.request('plugins.referenceCatalog', {
    sessionId,
  }).catch((error) => ({ error: error.message }));
  record('A', 'plugins.referenceCatalog',
    Array.isArray(pluginReference.plugins) && typeof pluginReference.authority === 'string',
    `authority=${pluginReference.authority} plugins=${pluginReference.plugins?.length ?? 0}`);

  const mcpTrust = await hostd.request('workspace.mcpTrust', {})
    .catch((error) => ({ error: error.message }));
  record('A', 'workspace.mcpTrust (list)',
    Array.isArray(mcpTrust.servers) && Array.isArray(mcpTrust.warnings),
    `servers=${mcpTrust.servers?.length ?? 0} warnings=${mcpTrust.warnings?.length ?? 0} error=${mcpTrust.error ?? ''}`);
  const hookTrust = await hostd.request('workspace.hooksTrustGrant', {
    action: 'list',
    sessionId,
  }).catch((error) => ({ error: error.message }));
  record('A', 'workspace.hooksTrustGrant (list)',
    'admission' in hookTrust && 'review' in hookTrust,
    `admission=${JSON.stringify(hookTrust.admission)} review=${hookTrust.review?.reviewFlowId ?? 'none'}`);
  const hookDigestRejected = await hostd.request('workspace.hooksTrustGrant', {
    action: 'grant',
    bundleDigest: 'not-a-digest',
    hookDeclarationDigest: 'nope',
  }).then(() => null).catch((error) => error);
  record('A', 'workspace.hooksTrustGrant validates digests',
    hookDigestRejected?.rpc?.code === -32602,
    hookDigestRejected?.rpc?.message ?? '');


  // 5f) M6.1: automation CRUD/lifecycle/manual dispatch, off-peak boundary, notification focus.
  const focus = await hostd.request('notification.focus', {
    sessionId: 'sess_background',
    focused: false,
  });
  record('A', 'notification.focus',
    focus.ok === true && focus.sessionId === 'sess_background' && focus.focused === false,
    `session=${focus.sessionId} focused=${focus.focused}`);
  // Restore focus to the active session so the remaining assertions stay quiet.
  await hostd.request('notification.focus', { sessionId, focused: true });

  const offpeakList = await hostd.request('offpeak.list', {});
  record('A', 'offpeak.list',
    Array.isArray(offpeakList.tasks) && offpeakList.support?.supported === false,
    `tasks=${offpeakList.tasks?.length ?? 0} supported=${offpeakList.support?.supported}`);
  const offpeakSupport = await hostd.request('offpeak.support', {});
  record('A', 'offpeak.support',
    offpeakSupport.supported === false && offpeakSupport.ticketService === false &&
      (offpeakSupport.localCapabilities ?? []).includes('pause'),
    `reason=${offpeakSupport.reason} local=${(offpeakSupport.localCapabilities ?? []).join(',')}`);

  const [providerId, ...modelParts] = String(created.model ?? '').split('/');
  const modelSelection = providerId && modelParts.length > 0
    ? { providerId, modelId: modelParts.join('/') }
    : null;
  const automation = await hostd.request('automation.create', {
    title: 'E2E automation',
    prompt: '请回复 E2E 定时任务。',
    cronExpr: '0 9 * * *',
    workspacePath: WORKSPACE,
    ...(modelSelection ? { modelSelection } : {}),
  });
  const automationId = automation.automation?.automationId;
  record('A', 'automation.create',
    Boolean(automationId) && automation.automation?.lifecycleStatus === 'active',
    `id=${automationId} next=${automation.automation?.nextRunAt ?? 0}`);

  const automationList = await hostd.request('automation.list', {});
  record('A', 'automation.list',
    (automationList.automations ?? []).some((item) => item.automationId === automationId),
    `${automationList.automations?.length ?? 0} automation(s)`);

  const pausedAutomation = await hostd.request('automation.pause', { automationId });
  const resumedAutomation = await hostd.request('automation.resume', { automationId });
  record('A', 'automation.pause/resume',
    pausedAutomation.automation?.enabled === false &&
      resumedAutomation.automation?.enabled === true,
    `paused=${pausedAutomation.automation?.lifecycleStatus} resumed=${resumedAutomation.automation?.lifecycleStatus}`);

  const updatedAutomation = await hostd.request('automation.update', {
    automationId,
    title: 'E2E automation v2',
  });
  record('A', 'automation.update', updatedAutomation.automation?.title === 'E2E automation v2',
    `title=${updatedAutomation.automation?.title}`);

  const runNow = await hostd.request('automation.runNow', { automationId });
  record('A', 'automation.runNow',
    runNow.status === 'queued' || runNow.status === 'duplicate',
    `status=${runNow.status} run=${runNow.runId ?? ''}`);

  let trackedRun = null;
  for (let attempt = 0; attempt < 90; attempt++) {
    const runs = await hostd.request('automation.runs', { automationId });
    trackedRun = (runs.runs ?? []).find((run) => run.runId === runNow.runId) ?? trackedRun;
    if (trackedRun && ['succeeded', 'failed', 'interrupted', 'stopped'].includes(trackedRun.outcome)) {
      break;
    }
    await sleep(1000);
  }
  record('A', 'automation.runs',
    Boolean(trackedRun?.sessionId) && trackedRun?.outcome === 'succeeded',
    `outcome=${trackedRun?.outcome} session=${trackedRun?.sessionId ?? ''} error=${trackedRun?.error ?? ''}`);

  const automationNotification = await hostd.waitFor(
    (frame) => frame.method === 'evt.notification.task' &&
      frame.params?.kind === 'automation_completed',
    15000,
    'automation notification',
  ).catch(() => null);
  record('A', 'evt.notification.task (automation_completed)', Boolean(automationNotification),
    `task=${automationNotification?.params?.taskId ?? ''}`);

  const deletedAutomation = await hostd.request('automation.delete', { automationId });
  record('A', 'automation.delete', deletedAutomation.deleted === true,
    `deleted=${deletedAutomation.deleted}`);


  // 5h) M6.4: dynamic workflows, local memory, goal/prediction, system editors and diagnostics.
  const workflowList = await hostd.request('workflows.list', { scope: 'project' })
    .catch((error) => ({ error: error.message }));
  record('A', 'workflows.list',
    Array.isArray(workflowList.workflows) && typeof workflowList.dir === 'string',
    `workflows=${workflowList.workflows?.length ?? 0} invalid=${workflowList.invalid?.length ?? 0} error=${workflowList.error ?? ''}`);
  const workflowMissing = await hostd.request('workflows.get', { name: '__e2e_missing__' })
    .catch((error) => ({ error: error.message }));
  record('A', 'workflows.get missing is a clean miss',
    workflowMissing.ok === false && typeof workflowMissing.reason === 'string',
    `reason=${workflowMissing.reason ?? ''} error=${workflowMissing.error ?? ''}`);
  const workflowRuns = await hostd.request('workflows.runs', { limit: 5 })
    .catch((error) => ({ error: error.message }));
  record('A', 'workflows.runs',
    Array.isArray(workflowRuns.runs),
    `runs=${workflowRuns.runs?.length ?? 0} error=${workflowRuns.error ?? ''}`);
  const workflowForRun = await hostd.request('workflows.forRun', { runId: 'missing-run' })
    .catch((error) => ({ error: error.message }));
  record('A', 'workflows.forRun', typeof workflowForRun === 'object',
    `match=${workflowForRun.match ?? 'none'} error=${workflowForRun.error ?? ''}`);
  const sessionWorkflowRuns = await hostd.request('session.workflowRuns', {
    sessionId,
    limit: 10,
  }).catch((error) => ({ error: error.message }));
  record('A', 'session.workflowRuns',
    Array.isArray(sessionWorkflowRuns.runs),
    `runs=${sessionWorkflowRuns.runs?.length ?? 0} error=${sessionWorkflowRuns.error ?? ''}`);

  const memoryName = `e2e-memory-${Date.now()}`;
  const memorySaved = await hostd.request('memory.save', {
    scope: 'global',
    name: memoryName,
    content: '# E2E memory\nremember the mock provider',
  });
  record('A', 'memory.save', memorySaved.saved === true && memorySaved.memory?.name?.endsWith('.md'),
    `name=${memorySaved.memory?.name ?? ''} bytes=${memorySaved.memory?.sizeBytes ?? 0}`);
  const memoryRead = await hostd.request('memory.read', { scope: 'global', name: memoryName });
  record('A', 'memory.read',
    String(memoryRead.content).includes('mock provider') && memoryRead.scope === 'global',
    `name=${memoryRead.name} bytes=${memoryRead.sizeBytes}`);
  const memoryList = await hostd.request('memory.list', { scope: 'global' });
  record('A', 'memory.list',
    (memoryList.memories ?? []).some((entry) => entry.name === memorySaved.memory?.name),
    `${memoryList.memories?.length ?? 0} memory file(s)`);
  const memoryTraversal = await hostd.request('memory.save', {
    scope: 'global',
    name: '../escape',
    content: 'nope',
  }).then(() => null).catch((error) => error);
  record('A', 'memory.save rejects traversal',
    memoryTraversal?.rpc?.data?.code === 'memory.invalid', memoryTraversal?.rpc?.message ?? '');
  const memoryDeleted = await hostd.request('memory.delete', { scope: 'global', name: memoryName });
  record('A', 'memory.delete', memoryDeleted.deleted === true, `name=${memoryDeleted.name}`);
  const memoryCleared = await hostd.request('memory.clear', { scope: 'workspace' });
  record('A', 'memory.clear', typeof memoryCleared.cleared === 'number',
    `cleared=${memoryCleared.cleared} skipped=${memoryCleared.skipped}`);

  const goalShown = await hostd.request('session.goal', { sessionId, action: 'show' })
    .catch((error) => ({ error: error.message }));
  record('A', 'session.goal (show)',
    typeof goalShown.response === 'string' && goalShown.snapshot != null,
    `response=${String(goalShown.response).slice(0, 60)} error=${goalShown.error ?? ''}`);
  const goalCleared = await hostd.request('session.goal', { sessionId, action: 'clear' });
  record('A', 'session.goal (clear)', typeof goalCleared.response === 'string',
    `response=${String(goalCleared.response).slice(0, 60)}`);

  const prediction = await hostd.request('session.inputPrediction', {
    sessionId,
    revision: 1,
    draft: '',
    requestId: 'e2e-prediction',
  }).catch((error) => ({ error: error.message }));
  record('A', 'session.inputPrediction',
    typeof prediction.decision === 'string' && Array.isArray(prediction.candidates),
    `decision=${prediction.decision ?? '?'} candidates=${prediction.candidates?.length ?? 0} error=${prediction.error ?? ''}`);

  const editors = await hostd.request('system.editors', {});
  record('A', 'system.editors',
    Array.isArray(editors.editors) && typeof editors.platform === 'string',
    `editors=${editors.editors?.map((entry) => entry.id).join(',') || 'none'} platform=${editors.platform}`);
  const badEditor = await hostd.request('system.openInEditor', {
    editor: 'not-installed',
    path: 'relative.txt',
  }).then(() => null).catch((error) => error);
  record('A', 'system.openInEditor rejects relative paths',
    badEditor?.rpc?.data?.code === 'system.invalid-path', badEditor?.rpc?.message ?? '');

  const crashDir = path.join(HOME, '.zcode/gui-crashes');
  fs.mkdirSync(crashDir, { recursive: true });
  fs.writeFileSync(path.join(crashDir, 'crash-e2e-1.json'), JSON.stringify({
    kind: 'e2e',
    message: 'synthetic crash for diagnostics',
    time: '2026-01-01T00:00:00Z',
  }));
  const crashes = await hostd.request('diagnostics.crashes', {});
  record('A', 'diagnostics.crashes (list)',
    (crashes.crashes ?? []).some((entry) => entry.file === 'crash-e2e-1.json'),
    `${crashes.crashes?.length ?? 0} crash file(s)`);
  const crashRead = await hostd.request('diagnostics.crashes', {
    action: 'read',
    file: 'crash-e2e-1.json',
  });
  record('A', 'diagnostics.crashes (read)',
    crashRead.report?.kind === 'e2e', `message=${crashRead.report?.message ?? ''}`);
  const crashTraversal = await hostd.request('diagnostics.crashes', {
    action: 'read',
    file: '../secret.json',
  }).then(() => null).catch((error) => error);
  record('A', 'diagnostics.crashes rejects traversal',
    crashTraversal?.rpc?.data?.code === 'diagnostics.invalid', crashTraversal?.rpc?.message ?? '');
  await hostd.request('setting.update', {
    patch: { e2eToken: 'do-not-export-this-value', replyLanguage: 'zh-CN' },
  });
  const exported = await hostd.request('diagnostics.exportLogs', {});
  const exportedBody = fs.existsSync(exported.path) ? fs.readFileSync(exported.path, 'utf8') : '';
  record('A', 'diagnostics.exportLogs',
    exported.bytes > 0 && exportedBody.includes('zcode-diagnostics') &&
      !exportedBody.includes('do-not-export-this-value'),
    `file=${exported.file} bytes=${exported.bytes} secretLeak=${exportedBody.includes('do-not-export-this-value')}`);

  const heartbeat = await hostd.waitFor(
    (frame) => frame.method === 'evt.agent.status' &&
      frame.params?.hostRssMb != null,
    15000,
    'agent.status heartbeat',
  ).catch(() => null);
  record('A', 'evt.agent.status heartbeat (10 s, host memory)',
    Boolean(heartbeat) && typeof heartbeat.params?.state === 'string',
    `state=${heartbeat?.params?.state ?? 'none'} hostRss=${heartbeat?.params?.hostRssMb ?? '?'}`);

  // 6) shutdown: hostd exits and takes the agent with it
  const agentPid = ready.params.pid;
  const shutdown = await hostd.request('host.shutdown', { reason: 'e2e' }).catch(() => null);
  const exit = await hostd.close();
  record('A', 'host.shutdown', shutdown !== null && exit.code === 0, `exit=${exit.code}`);
  await sleep(1500);
  record('A', 'agent exits with hostd', !alive(agentPid), `agent pid ${agentPid}`);
}

async function waitTurnIdle(sessionId, timeoutMs = 90000) {
  const from = hostd.events.length;
  await hostd.waitFor(
    (frame) => frame.method === 'evt.session.frame' &&
      frame.params?.topic === `conversation/${sessionId}` &&
      hostd.events.indexOf(frame) >= from &&
      (frame.params?.payload?.deltas ?? []).some((op) => {
        const phase = op.op === 'state.updated' ? op.patch?.control?.phase : null;
        return phase && phase !== 'running' && phase !== 'draft';
      }),
    timeoutMs,
    'turn idle',
  );
}


// Phase B: NativeAOT ZCode.App

async function phaseApp() {
  log('[e2e] phase B: ZCode.App (NativeAOT) → hostd → agent');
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
        ZCODE_HOSTD_PATH: HOSTD,
        ZCODE_HOSTD_ARGS: `--home=${quoteArg(HOME)} --workspace=${quoteArg(WORKSPACE)} --idle-ttl=${IDLE_TTL}`,
        ZCODE_AGENT_ENTRY: AGENT_ENTRY,
      }
    : {
        HOME,
        PATH: process.env.PATH,
        DISPLAY: display,
        ZCODE_E2E: '1',
        ZCODE_E2E_REPORT: reportPath,
        ZCODE_E2E_AUTO_APPROVE: 'allow',
        ZCODE_HOSTD_PATH: HOSTD,
        ZCODE_HOSTD_ARGS: `--home=${quoteArg(HOME)} --workspace=${quoteArg(WORKSPACE)} --idle-ttl=${IDLE_TTL}`,
        ZCODE_AGENT_ENTRY: AGENT_ENTRY,
      };

  const child = spawn(APP, [], {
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

  function sampleWindowsTree(rootPid) {
    try {
      const script = [
        '$procs = Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name,WorkingSetSize,PrivatePageCount',
        '$procs | ConvertTo-Json -Compress',
      ].join('; ');
      const raw = execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script], {
        encoding: 'utf8',
        timeout: 8000,
        windowsHide: true,
      });
      const list = JSON.parse(raw || '[]');
      const rows = Array.isArray(list) ? list : [list];
      const byPid = new Map();
      for (const r of rows) {
        if (!r || !r.ProcessId) continue;
        byPid.set(Number(r.ProcessId), {
          pid: Number(r.ProcessId),
          ppid: Number(r.ParentProcessId ?? 0),
          comm: String(r.Name ?? '').toLowerCase(),
          rssMb: Number(r.WorkingSetSize ?? 0) / (1024 * 1024),
          pssMb: Number(r.PrivatePageCount ?? 0) / (1024 * 1024),
        });
      }
      const findWinDesc = (parentPid, predicate) => {
        const q = [parentPid];
        const seen = new Set();
        while (q.length > 0) {
          const cur = q.shift();
          for (const item of byPid.values()) {
            if (item.ppid !== cur || seen.has(item.pid)) continue;
            seen.add(item.pid);
            if (predicate(item)) return item;
            q.push(item.pid);
          }
        }
        return null;
      };
      const app = byPid.get(rootPid) ?? null;
      const hostdProc = findWinDesc(rootPid, (item) => item.comm.startsWith('zcode-hostd'));
      const agentProc = hostdProc ? findWinDesc(hostdProc.pid, (item) => item.comm.startsWith('node')) : null;
      return {
        at: Date.now(),
        app: app ? { rssMb: app.rssMb, pssMb: app.pssMb } : null,
        hostd: hostdProc ? { rssMb: hostdProc.rssMb, pssMb: hostdProc.pssMb } : null,
        agent: agentProc ? { rssMb: agentProc.rssMb, pssMb: agentProc.pssMb } : null,
      };
    } catch {
      return null;
    }
  }

  const samples = [];
  let sampling = true;
  const sampler = (async () => {
    while (sampling) {
      if (isWin) {
        const sample = sampleWindowsTree(child.pid);
        if (sample && sample.app) samples.push(sample);
      } else {
        const hostdPid = findDescendant(child.pid, (item) => item.comm.startsWith('zcode-hostd'));
        const agentPid = hostdPid ? findDescendant(hostdPid, (item) => item.comm === 'node') : null;
        samples.push({
          at: Date.now(),
          app: procStats(child.pid),
          hostd: hostdPid ? procStats(hostdPid) : null,
          agent: agentPid ? procStats(agentPid) : null,
        });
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

  const peak = (key) => Math.max(0, ...samples.map((sample) => sample[key]?.rssMb ?? 0));
  const peakPss = (key) => Math.max(0, ...samples.map((sample) => sample[key]?.pssMb ?? 0));
  const idleSamples = samples.filter((sample) => sample.app && !sample.agent && sample.hostd);
  const idle = idleSamples.length > 0 ? idleSamples[idleSamples.length - 1] : null;

  memory.push({
    phase: 'B:app',
    samples: samples.length,
    peak: {
      app: { rssMb: round(peak('app')), pssMb: round(peakPss('app')) },
      hostd: { rssMb: round(peak('hostd')), pssMb: round(peakPss('hostd')) },
      agent: { rssMb: round(peak('agent')), pssMb: round(peakPss('agent')) },
    },
    idleWithoutAgent: idle
      ? {
          app: { rssMb: round(idle.app.rssMb), pssMb: round(idle.app.pssMb) },
          hostd: { rssMb: round(idle.hostd?.rssMb ?? 0), pssMb: round(idle.hostd?.pssMb ?? 0) },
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
  record('B', 'task group panel',
    values['task.group.save'] === 'true' && values['task.group.list'] === 'true' &&
      values['task.group.move'] === 'true' && values['task.group.reorder'] === 'true' &&
      values['task.group.ungroup'] === 'true' && values['task.group.delete'] === 'true');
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

  record('B', 'pty terminal via hostd', values['pty.opened'] === 'true' && values['pty.output'] === 'true' &&
    values['pty.closed'] === 'true', `shell=${values['pty.shell'] ?? '?'}`);
  record('B', 'settings metrics', values['settings.metrics'] === 'true',
    `models=${values['model.catalog']} selected=${values['model.selected'] ?? '?'}`);
  record('B', 'memory sampled', samples.length > 0, `${samples.length} samples (1 s cadence)`);

  await sleep(1500);
  const leftover = descendants(child.pid);
  record('B', 'zero orphan processes', leftover.length === 0,
    leftover.length === 0 ? 'hostd + agent gone' : `leftover pids ${leftover.join(',')}`);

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

  if (!has('--skip-hostd')) {
    try {
      await phaseHostd();
    } catch (error) {
      record('A', 'phase completed', false, error.message);
    }
  }

  if (!has('--skip-app')) {
    try {
      await phaseApp();
    } catch (error) {
      record('B', 'phase completed', false, error.message);
    }
  }

  provider.kill('SIGTERM');
  if (hostd) await hostd.close().catch(() => {});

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
