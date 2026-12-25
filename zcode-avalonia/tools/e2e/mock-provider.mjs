// mock-provider.mjs — local OpenAI-compatible provider for the Avalonia ↔ hostd ↔ agent E2E.
//
// No network, no credentials, no real model: it speaks `/v1/chat/completions` (SSE streaming)
// and `/v1/models` so `zcode-agent` can run a complete turn offline. Every run is deterministic.
//
// Turn 1 of a session answers with a `Bash` tool call (so the agent asks for permission — the
// permission round-trip is part of the E2E contract). Once a `role: "tool"` message is present,
// the follow-up turn streams the final Markdown answer, including a fenced code block so the
// client's syntax-highlighting path is exercised.
//
// Usage: node mock-provider.mjs [--port 0] [--tag my-run]
// Prints one JSON line on stdout: {"port":N,"url":"http://127.0.0.1:N/v1"}

import http from 'node:http';

const args = process.argv.slice(2);
const flag = (name, fallback) => {
  const index = args.indexOf(name);
  return index >= 0 && args[index + 1] !== undefined ? args[index + 1] : fallback;
};

const tag = flag('--tag', 'e2e');
const requestedPort = Number(flag('--port', '0')) || 0;
const chunkDelayMs = Number(flag('--chunk-delay-ms', '8')) || 0;
// E2E_TOOL_NAME/E2E_TOOL_INPUT let the E2E pick the tool the mock model calls.
const toolName = process.env.E2E_TOOL_NAME || 'Bash';
const expectedApiKey = process.env.E2E_EXPECTED_API_KEY || '';
const authKinds = [];

function classifyAuth(header) {
  const value = String(header ?? '').trim();
  if (!value) return 'none';
  if (/^bearer\s+enc:/i.test(value)) return 'enc';
  if (/^bearer\s+/i.test(value)) return 'bearer-plain';
  return 'other';
}

function checkAuth(req, json) {
  const header = String(req.headers.authorization ?? '').trim();
  const kind = classifyAuth(header);
  authKinds.push(kind);
  if (authKinds.length > 24) authKinds.shift();
  if (kind === 'enc') {
    json(401, {
      error: {
        message: 'encrypted credential ciphertext sent verbatim in Authorization header',
        type: 'authentication_error',
      },
    });
    return false;
  }
  if (expectedApiKey && header !== `Bearer ${expectedApiKey}`) {
    json(401, {
      error: {
        message: 'Authorization header did not match expected API key',
        type: 'authentication_error',
      },
    });
    return false;
  }
  return true;
}

const REASONING = '先确认工作区状态，再给出最小可复现的结论。';

const FINAL_MARKDOWN = [
  '## E2E 回复（本地 mock provider）',
  '',
  `已收到消息并通过 \`Bash\` 工具完成一次探测（run tag \`${tag}\`）。`,
  '',
  '关键结论：',
  '',
  '- 流式增量按 `part.delta` 到达，客户端合并后渲染成 Markdown；',
  '- 代码块带语言标记，用来验证语法高亮路径；',
  '- 表格与引用块用来验证 Markdown 结构复用。',
  '',
  '```rust',
  'fn tail_window(total: usize, limit: usize) -> (usize, usize) {',
  '    let start = total.saturating_sub(limit);',
  '    (start, total - start)',
  '}',
  '```',
  '',
  '| 阶段 | 预期 |',
  '|---|---|',
  '| snapshot | 首屏不空白 |',
  '| deltas | 增量不重复 |',
  '',
  '> 这段文本由 mock-provider.mjs 生成，内容固定，便于断言。',
  '',
].join('\n');

const FINAL_TEXT = `E2E_DONE_${tag}`;

// Used when the host asks for a Conventional Commit message (git.generateCommitMessage):
// `commitmsg::validate` requires `type(scope): subject` plus a non-empty body.
const COMMIT_MESSAGE = `feat(e2e): cover git and pty flows\n\nAdds git.status/diff/stage and pty.open/write/close E2E coverage.`;

function sse(res, payload) {
  res.write(`data: ${JSON.stringify(payload)}\n\n`);
}

function chunkBase(id, model) {
  return {
    id,
    object: 'chat.completion.chunk',
    created: Math.floor(Date.now() / 1000),
    model: model || 'mock-model',
  };
}

function splitIntoChunks(text, target = 12) {
  const size = Math.max(1, Math.ceil(text.length / target));
  const chunks = [];
  for (let i = 0; i < text.length; i += size) chunks.push(text.slice(i, i + size));
  return chunks;
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

async function streamText(res, id, model, text, includeReasoning, chunks = 16) {
  res.writeHead(200, {
    'content-type': 'text/event-stream; charset=utf-8',
    'cache-control': 'no-cache',
    connection: 'keep-alive',
  });

  sse(res, {
    ...chunkBase(id, model),
    choices: [{ index: 0, delta: { role: 'assistant', content: '' }, finish_reason: null }],
  });

  if (includeReasoning) {
    for (const part of splitIntoChunks(REASONING, 4)) {
      sse(res, {
        ...chunkBase(id, model),
        choices: [{ index: 0, delta: { reasoning_content: part }, finish_reason: null }],
      });
      if (chunkDelayMs) await sleep(chunkDelayMs);
    }
  }

  for (const part of splitIntoChunks(text, chunks)) {
    sse(res, {
      ...chunkBase(id, model),
      choices: [{ index: 0, delta: { content: part }, finish_reason: null }],
    });
    if (chunkDelayMs) await sleep(chunkDelayMs);
  }

  sse(res, {
    ...chunkBase(id, model),
    choices: [{ index: 0, delta: {}, finish_reason: 'stop' }],
    usage: { prompt_tokens: 32, completion_tokens: 128, total_tokens: 160 },
  });
  res.write('data: [DONE]\n\n');
  res.end();
}

let DEFAULT_TOOL_COMMAND = 'echo E2E_PERMISSION';

async function streamToolCall(res, id, model) {
  res.writeHead(200, {
    'content-type': 'text/event-stream; charset=utf-8',
    'cache-control': 'no-cache',
    connection: 'keep-alive',
  });

  sse(res, {
    ...chunkBase(id, model),
    choices: [
      {
        index: 0,
        delta: {
          role: 'assistant',
          content: '',
          tool_calls: [
            {
              index: 0,
              id: 'call_e2e_1',
              type: 'function',
              function: { name: toolName, arguments: '' },
            },
          ],
        },
        finish_reason: null,
      },
    ],
  });

  const command = process.env.E2E_TOOL_COMMAND || DEFAULT_TOOL_COMMAND;
  const payload = JSON.stringify({ command });
  for (const part of splitIntoChunks(payload, 4)) {
    sse(res, {
      ...chunkBase(id, model),
      choices: [
        {
          index: 0,
          delta: { tool_calls: [{ index: 0, function: { arguments: part } }] },
          finish_reason: null,
        },
      ],
    });
    if (chunkDelayMs) await sleep(chunkDelayMs);
  }

  sse(res, {
    ...chunkBase(id, model),
    choices: [{ index: 0, delta: {}, finish_reason: 'tool_calls' }],
    usage: { prompt_tokens: 32, completion_tokens: 24, total_tokens: 56 },
  });
  res.write('data: [DONE]\n\n');
  res.end();
}

function readBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    req.on('data', (chunk) => chunks.push(chunk));
    req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
    req.on('error', reject);
  });
}

const server = http.createServer((req, res) => {
  const url = req.url ?? '/';
  const json = (status, body) => {
    res.writeHead(status, { 'content-type': 'application/json' });
    res.end(JSON.stringify(body));
  };

  if (req.method === 'GET' && (url === '/v1/models' || url === '/models')) {
    if (!checkAuth(req, json)) return;
    return json(200, {
      object: 'list',
      data: [
        { id: 'mock-model', object: 'model', owned_by: 'mock' },
        { id: 'mock-model-fast', object: 'model', owned_by: 'mock' },
      ],
    });
  }

  if (req.method === 'GET' && url === '/__e2e/health') {
    return json(200, { ok: true, tag });
  }

  // Diagnostic tap: what the agent actually asked for (used by the E2E assertions).
  if (req.method === 'GET' && url === '/__e2e/requests') {
    return json(200, { count: requestCount, lastToolNames: lastToolNames, authKinds, bodies: recentBodies });
  }

  if (req.method !== 'POST' || !(url === '/v1/chat/completions' || url === '/chat/completions')) {
    return json(404, { error: { message: `no mock route for ${url}`, type: 'invalid_request_error' } });
  }

  if (!checkAuth(req, json)) return;

  void readBody(req).then(async (raw) => {
    let body = {};
    try {
      body = raw ? JSON.parse(raw) : {};
    } catch {
      return json(400, { error: { message: 'invalid JSON body', type: 'invalid_request_error' } });
    }

    requestCount += 1;
    const id = `chatcmpl-${requestCount}`;
    const model = body.model || 'mock-model';
    const messages = Array.isArray(body.messages) ? body.messages : [];
    lastToolNames = Array.isArray(body.tools)
      ? body.tools.map((tool) => tool?.function?.name ?? tool?.name ?? '?')
      : [];
    recentBodies.push({
      at: Date.now(),
      stream: body.stream === true,
      messageCount: messages.length,
      roles: messages.map((message) => message.role),
      toolNames: lastToolNames,
    });
    if (recentBodies.length > 12) recentBodies.shift();

    // Commit-message generation prompt (commitmsg::build_prompt) must answer with a valid
    // Conventional Commit, otherwise the host's validator rejects it.
    const commitPrompt = raw.includes('Conventional Commit') || messages.some(
      (message) => typeof message.content === 'string' && message.content.includes('Conventional Commit'),
    );

    if (body.stream !== true) {
      return json(200, {
        id,
        object: 'chat.completion',
        created: Math.floor(Date.now() / 1000),
        model,
        choices: [
          {
            index: 0,
            message: { role: 'assistant', content: commitPrompt ? COMMIT_MESSAGE : FINAL_MARKDOWN },
            finish_reason: 'stop',
          },
        ],
        usage: { prompt_tokens: 32, completion_tokens: 128, total_tokens: 160 },
      });
    }

    if (commitPrompt) {
      return streamText(res, id, model, COMMIT_MESSAGE, false, 2);
    }

    const lastUser = [...messages].reverse().find((message) => message.role === 'user');
    const lastRole = messages.length > 0 ? messages[messages.length - 1].role : '';
    const wantsTools = Array.isArray(body.tools) && body.tools.length > 0;
    // Deterministic: only a user turn that asks for a command becomes a tool call, and only once
    // (the follow-up request ends with the tool result).
    const asksForTool =
      typeof lastUser?.content === 'string' && /rm -rf|执行/.test(lastUser.content) && lastRole !== 'tool';
    if (wantsTools && asksForTool) {
      // Echo the command the user asked for (the "model" is a script), so a destructive command
      // really reaches the agent's permission policy.
      const requested = /rm -rf [^\s。]+/.exec(lastUser?.content ?? '');
      DEFAULT_TOOL_COMMAND = requested ? requested[0] : `echo E2E_PERMISSION_${tag}`;
      return streamToolCall(res, id, model);
    }
    const sawToolResult = messages.some((message) => message.role === 'tool');

    // A long reply is required by the interrupt test: it must still be streaming when the UI
    // asks for session.interrupt.
    const isLong = messages.some(
      (message) => message.role === 'user' && typeof message.content === 'string' && message.content.includes('很长'),
    );
    const text = isLong ? Array.from({ length: 12 }, () => FINAL_MARKDOWN).join('\n') : FINAL_MARKDOWN;
    return streamText(res, id, model, text, sawToolResult, isLong ? 160 : 16);
  }).catch((error) => {
    if (!res.headersSent) {
      json(500, { error: { message: String(error), type: 'mock_error' } });
    } else {
      res.end();
    }
  });
});

let requestCount = 0;
let lastToolNames = [];
const recentBodies = [];

server.listen(requestedPort, '127.0.0.1', () => {
  const address = server.address();
  const port = typeof address === 'object' && address ? address.port : requestedPort;
  process.stdout.write(`${JSON.stringify({ port, url: `http://127.0.0.1:${port}/v1`, tag, final: FINAL_TEXT })}\n`);
});

for (const signal of ['SIGINT', 'SIGTERM']) {
  process.on(signal, () => server.close(() => process.exit(0)));
}
