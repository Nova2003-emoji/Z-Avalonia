// probe-real-agent.mjs — protocol discovery probe for the Avalonia ↔ hostd ↔ real agent loop.
//
// Runs the same three processes as the E2E (mock provider + zcode-hostd + real zcode-agent),
// prints every event and the raw `session.rowsRange` result, and resolves the permission prompt.
// It is a diagnostic tool, not a gate; `run-e2e.mjs` holds the assertions.

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawn } from 'node:child_process';
import { HostdClient } from './hostd-client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '../../..');

const home = process.env.E2E_HOME ?? '/tmp/zcode-avalonia-e2e-home';
const workspace = process.env.E2E_WORKSPACE ?? path.join(home, 'workspace');
function newestAgentEntry() {
  const releases = path.join(process.env.HOME ?? '', '.zcode/server/releases');
  try {
    return fs
      .readdirSync(releases)
      .map((name) => path.join(releases, name, 'runtime/zcode.cjs'))
      .filter((entry) => fs.existsSync(entry))
      .sort()
      .pop();
  } catch {
    return undefined;
  }
}

const agentEntry = process.env.ZCODE_AGENT_ENTRY ?? newestAgentEntry();

const log = (line) => process.stderr.write(line + '\n');

function startMockProvider() {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [path.join(here, 'mock-provider.mjs'), '--tag', 'probe'], {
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

function writeProviderConfig(baseUrl) {
  const dir = path.join(home, '.zcode/v2');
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
              visibility: 'visible',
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
        // Both arrays are required by the personal-config schema; an omitted
        // `manualProviderModelRules` makes the agent reject the whole file and fall back to an
        // empty provider registry ("Provider Registry 中不存在 Model").
        manualProviderModelRules: [],
      },
      defaultModelSelection: { providerId: 'e2e-mock', modelId: 'mock-model' },
    },
  };
  fs.writeFileSync(path.join(dir, 'provider_config.json'), JSON.stringify(config, null, 2));
}

let seenDeltaShape = false;

async function main() {
  fs.rmSync(home, { recursive: true, force: true });
  fs.mkdirSync(workspace, { recursive: true });
  fs.writeFileSync(path.join(workspace, 'README.md'), '# e2e workspace\n');

  const provider = await startMockProvider();
  log(`[probe] mock provider at ${provider.info.url}`);
  writeProviderConfig(provider.info.url);

  const hostdPath = process.env.ZCODE_HOSTD_PATH;
  if (!hostdPath) {
    throw new Error('ZCODE_HOSTD_PATH must be set to run this legacy external-hostd probe.');
  }
  const client = new HostdClient({
    hostdPath,
    args: [`--home=${home}`, `--workspace=${workspace}`, '--idle-ttl=600'],
    env: { ZCODE_AGENT_ENTRY: agentEntry, HOME: home },
    log,
  }).start();

  const seen = [];
  client.onEvent((frame) => {
    seen.push(frame);
    const params = frame.params ?? {};
    if (frame.method === 'evt.session.frame') {
      log(`[evt-raw] ${JSON.stringify(params).slice(0, 900)}`);
      const payload = params.payload ?? {};
      const deltas = payload.deltas ?? [];
      if (payload.kind === 'deltas') {
        for (const op of deltas) {
          if (op.op === 'row.delta' && !seenDeltaShape) {
            seenDeltaShape = true;
            log(`[row.delta-shape] ${JSON.stringify(op).slice(0, 1200)}`);
          }
          const row = op.row ?? {};
          const phase = op.patch?.control?.phase;
          if (phase) log(`[phase] ${phase} stop=${op.patch.control.stopState}`);
          const lastError = op.patch?.control?.lastError;
          if (lastError) log(`[op-lasterror] ${JSON.stringify(lastError).slice(0, 500)}`);
          log(
            `[op] ${op.op} ${row.kind ?? ''} ${row.rowId ?? ''} ${row.status ?? ''} ` +
              JSON.stringify(op.delta ?? op.stream ?? (op.patch ? Object.keys(op.patch) : null)).slice(0, 300),
          );
        }
      } else {
        const snapshot = payload.snapshot ?? {};
        log(
          `[evt] session.frame ${payload.kind} seq=${params.seq} rowsType=${Array.isArray(snapshot.rows) ? 'array' : typeof snapshot.rows} rows=${Array.isArray(snapshot.rows) ? snapshot.rows.length : JSON.stringify(snapshot.rows).slice(0, 300)} logEpoch=${snapshot.logEpoch} title=${snapshot.meta?.title} model=${snapshot.config?.model} mode=${snapshot.config?.mode}`,
        );
      }
    } else if (frame.method === 'evt.interaction.requested') {
      log(`[evt] interaction.requested ${JSON.stringify(params).slice(0, 600)}`);
    } else {
      log(`[evt] ${frame.method} ${JSON.stringify(params).slice(0, 300)}`);
    }
  });

  const hello = await client.request('host.hello', {});
  log(`[probe] hello: ${JSON.stringify(hello).slice(0, 400)}`);

  const projects = await client.request('project.list', {});
  log(`[probe] projects: ${JSON.stringify(projects).slice(0, 300)}`);

  const created = await client.request('session.create', {
    workspacePath: workspace,
    mode: process.env.E2E_MODE ?? 'guarded',
  });
  log(`[probe] created: ${JSON.stringify(created).slice(0, 300)}`);
  const sessionId = created.sessionId;

  const subscribed = await client.request('session.subscribe', {
    sessionId,
    visibility: 'foreground',
  });
  log(`[probe] subscribed: ${JSON.stringify(subscribed).slice(0, 300)}`);

  const models = await client.request('model.list', {});
  log(`[probe] model.list: ${JSON.stringify(models).slice(0, 800)}`);
  const view = await client.request('model.view', {});
  log(`[probe] model.view: ${JSON.stringify(view).slice(0, 800)}`);

  const rowsBefore = await client.request('session.rowsRange', { sessionId, limit: 20 });
  log(`[probe] rowsRange(before): ${JSON.stringify(rowsBefore).slice(0, 1200)}`);

  const sent = await client.request('session.send', { sessionId, text: '请执行一次 E2E 探测并总结结果。' });
  log(`[probe] sent: ${JSON.stringify(sent).slice(0, 400)}`);

  // Wait for the permission prompt or the end of the turn.
  const deadline = Date.now() + 90000;
  let resolvedInteraction = null;
  while (Date.now() < deadline) {
    const interaction = seen.find(
      (frame) => frame.method === 'evt.interaction.requested' && !resolvedInteraction,
    );
    if (interaction) {
      resolvedInteraction = interaction.params.interactionId;
      log(`[probe] resolving interaction ${resolvedInteraction}`);
      try {
        const resolved = await client.request('interaction.resolve', {
          interactionId: resolvedInteraction,
          answer: { optionId: 'allow_once' },
        });
        log(`[probe] resolved: ${JSON.stringify(resolved).slice(0, 300)}`);
      } catch (error) {
        log(`[probe] resolve failed: ${error.message}`);
        resolvedInteraction = null;
      }
    }
    const ended = seen.some(
      (frame) =>
        frame.method === 'evt.session.frame' &&
        (frame.params?.payload?.deltas ?? []).some((delta) => delta.kind === 'turn.end'),
    );
    if (ended) break;
    await new Promise((resolve) => setTimeout(resolve, 250));
  }

  await new Promise((resolve) => setTimeout(resolve, 1500));

  const rowsAfter = await client.request('session.rowsRange', { sessionId, limit: 20 });
  log(`[probe] rowsRange(after): ${JSON.stringify(rowsAfter, null, 1).slice(0, 4000)}`);

  try {
    const base = provider.info.url.replace(/\/v1$/, '');
    const res = await fetch(`${base}/__e2e/requests`);
    log(`[probe] provider requests: ${JSON.stringify(await res.json()).slice(0, 1500)}`);
  } catch (error) {
    log(`[probe] provider requests failed: ${error.message}`);
  }
  log(`[probe] events=${seen.length}`);
  const exit = await client.close();
  log(`[probe] hostd exit: ${JSON.stringify(exit)}`);
  provider.child.kill('SIGTERM');
}

main().catch((error) => {
  log(`[probe] FAILED: ${error.stack ?? error.message}`);
  process.exit(1);
});
