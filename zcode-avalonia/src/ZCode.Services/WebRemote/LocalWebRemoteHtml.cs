namespace ZCode.Services.WebRemote;

/// <summary>
/// Embedded single-file, mobile-first Web Remote UI (zero CDN dependencies, strict CSP nonce,
/// automatic light/dark theme via <c>prefers-color-scheme</c>, safe DOM rendering via
/// <c>textContent</c> without <c>innerHTML</c>).
/// </summary>
internal static class LocalWebRemoteHtml
{
    public const string NoncePlaceholder = "__ZCODE_CSP_NONCE__";

    public static string Render(string cspNonce) =>
        Template.Replace(NoncePlaceholder, cspNonce, StringComparison.Ordinal);

    private const string Template = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<meta name="referrer" content="no-referrer">
<title>ZCode Local Web Remote</title>
<style nonce="__ZCODE_CSP_NONCE__">
:root {
  color-scheme: light dark;
  --bg: #fafafa;
  --surface: #ffffff;
  --elevated: #f3f4f6;
  --border: rgba(15, 23, 42, 0.12);
  --text: #111318;
  --muted: #64748b;
  --accent: #0ea5e9;
  --accent-fg: #ffffff;
  --ok: #16a34a;
  --warn: #ca8a04;
  --danger: #dc2626;
  --user-bg: rgba(14, 165, 233, 0.12);
  --tool-bg: rgba(100, 116, 139, 0.10);
  --radius: 12px;
}
@media (prefers-color-scheme: dark) {
  :root {
    --bg: #121316;
    --surface: #1a1c20;
    --elevated: #22252b;
    --border: rgba(255, 255, 255, 0.12);
    --text: #eceef2;
    --muted: #9ba1ae;
    --accent: #38bdf8;
    --accent-fg: #0b1117;
    --ok: #22c55e;
    --warn: #eab308;
    --danger: #ef4444;
    --user-bg: rgba(56, 189, 248, 0.14);
    --tool-bg: rgba(255, 255, 255, 0.06);
  }
}
* { box-sizing: border-box; }
html, body {
  margin: 0; padding: 0; height: 100%;
  background: var(--bg); color: var(--text);
  font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, "PingFang SC", "Microsoft YaHei", sans-serif;
  font-size: 15px; line-height: 1.5;
}
.hidden { display: none !important; }
.app { display: flex; flex-direction: column; height: 100dvh; max-width: 900px; margin: 0 auto; }
header {
  display: flex; align-items: center; gap: 8px; flex-wrap: wrap;
  padding: 10px 14px; background: var(--surface);
  border-bottom: 1px solid var(--border);
}
.brand { font-weight: 700; font-size: 15px; letter-spacing: -0.01em; }
.pill {
  font-size: 12px; padding: 2px 9px; border-radius: 999px;
  background: var(--elevated); color: var(--muted); border: 1px solid var(--border);
}
.pill.ok { color: var(--ok); border-color: var(--ok); }
.pill.warn { color: var(--warn); border-color: var(--warn); }
.spacer { flex: 1; }
select, input, textarea, button {
  font: inherit; color: var(--text);
  border: 1px solid var(--border); border-radius: 9px;
  background: var(--surface);
}
select, input { padding: 7px 10px; }
button {
  padding: 7px 13px; cursor: pointer; font-weight: 500;
  background: var(--elevated); transition: opacity 0.12s ease;
}
button:active { opacity: 0.78; }
button.primary { background: var(--accent); color: var(--accent-fg); border-color: transparent; }
button.danger { background: var(--danger); color: #ffffff; border-color: transparent; }
button.sm { padding: 5px 10px; font-size: 13px; }
button:disabled { opacity: 0.45; cursor: not-allowed; }
.toolbar {
  display: flex; gap: 8px; align-items: center;
  padding: 8px 14px; background: var(--surface);
  border-bottom: 1px solid var(--border);
}
.toolbar select { flex: 1; min-width: 0; }
.perm-banner {
  margin: 10px 14px 0; padding: 12px 14px;
  background: var(--surface); border: 1.5px solid var(--warn);
  border-radius: var(--radius); display: flex; flex-direction: column; gap: 8px;
}
.perm-head { display: flex; align-items: center; gap: 8px; font-weight: 600; font-size: 14px; }
.perm-q { font-size: 13.5px; color: var(--text); white-space: pre-wrap; word-break: break-word; }
.perm-detail {
  margin: 0; padding: 8px 10px; border-radius: 6px;
  background: var(--elevated); border: 1px solid var(--border);
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  font-size: 12.5px; color: var(--text); white-space: pre-wrap; word-break: break-all;
  max-height: 160px; overflow-y: auto;
}
.perm-actions { display: flex; flex-wrap: wrap; gap: 8px; }
.messages {
  flex: 1; overflow-y: auto; padding: 14px;
  display: flex; flex-direction: column; gap: 10px;
}
.msg {
  padding: 10px 13px; border-radius: var(--radius);
  border: 1px solid var(--border); background: var(--surface);
  max-width: 100%;
}
.msg.user { background: var(--user-bg); border-color: transparent; align-self: flex-end; max-width: 88%; }
.msg.tool { background: var(--tool-bg); font-size: 13.5px; }
.msg.system { background: var(--elevated); font-size: 13px; color: var(--muted); }
.msg-meta {
  display: flex; align-items: center; gap: 6px;
  font-size: 11.5px; color: var(--muted); margin-bottom: 4px;
}
.msg-body {
  white-space: pre-wrap; word-break: break-word;
  font-family: inherit; margin: 0;
}
.msg.tool .msg-body {
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  font-size: 12.5px;
}
.composer {
  display: flex; gap: 8px; align-items: flex-end;
  padding: 10px 14px calc(10px + env(safe-area-inset-bottom));
  background: var(--surface); border-top: 1px solid var(--border);
}
.composer textarea {
  flex: 1; resize: none; min-height: 42px; max-height: 140px;
  padding: 9px 11px; line-height: 1.4;
}
.login-wrap {
  min-height: 100dvh; display: flex; align-items: center; justify-content: center;
  padding: 20px;
}
.login-card {
  width: 100%; max-width: 400px; padding: 24px;
  background: var(--surface); border: 1px solid var(--border);
  border-radius: 14px; display: flex; flex-direction: column; gap: 14px;
}
.login-card h1 { margin: 0; font-size: 19px; }
.login-card p { margin: 0; font-size: 13px; color: var(--muted); }
.error-text { color: var(--danger); font-size: 13px; min-height: 18px; }
.empty { text-align: center; color: var(--muted); padding: 36px 16px; font-size: 14px; }
</style>
</head>
<body>
<div id="loginView" class="login-wrap hidden">
  <form id="loginForm" class="login-card">
    <h1>ZCode 本地远程控制</h1>
    <p>纯本地局域网 / Tailscale 直连，零云端中转。请输入桌面端设置中的访问令牌，或使用配对链接进入。</p>
    <input id="tokenInput" type="password" autocomplete="off" placeholder="输入访问令牌 (Access Token)" required>
    <div id="loginError" class="error-text"></div>
    <button id="loginBtn" type="submit" class="primary">验证并连接</button>
  </form>
</div>

<div id="appView" class="app hidden">
  <header>
    <span class="brand">ZCode Remote</span>
    <span id="connPill" class="pill">连接中…</span>
    <span id="streamPill" class="pill warn hidden">生成中…</span>
    <span class="spacer"></span>
    <button id="refreshBtn" type="button" class="sm">刷新</button>
    <button id="logoutBtn" type="button" class="sm">退出</button>
  </header>

  <div class="toolbar">
    <select id="sessionSelect" aria-label="选择会话"></select>
  </div>

  <div id="permContainer"></div>

  <main id="messages" class="messages">
    <div class="empty">正在加载会话消息…</div>
  </main>

  <form id="composerForm" class="composer">
    <textarea id="promptInput" rows="1" placeholder="输入消息发送到当前会话…"></textarea>
    <button id="stopBtn" type="button" class="danger hidden">停止</button>
    <button id="sendBtn" type="submit" class="primary">发送</button>
  </form>
</div>

<script nonce="__ZCODE_CSP_NONCE__">
(() => {
  const loginView = document.getElementById('loginView');
  const appView = document.getElementById('appView');
  const loginForm = document.getElementById('loginForm');
  const tokenInput = document.getElementById('tokenInput');
  const loginError = document.getElementById('loginError');
  const connPill = document.getElementById('connPill');
  const streamPill = document.getElementById('streamPill');
  const sessionSelect = document.getElementById('sessionSelect');
  const permContainer = document.getElementById('permContainer');
  const messagesEl = document.getElementById('messages');
  const composerForm = document.getElementById('composerForm');
  const promptInput = document.getElementById('promptInput');
  const sendBtn = document.getElementById('sendBtn');
  const stopBtn = document.getElementById('stopBtn');
  const refreshBtn = document.getElementById('refreshBtn');
  const logoutBtn = document.getElementById('logoutBtn');

  let state = null;
  let activeSessionId = null;
  let messages = [];
  let pendingPermissions = [];
  let sse = null;
  let sseAuthProbing = false;

  function showLogin(errMsg) {
    closeSse();
    appView.classList.add('hidden');
    loginView.classList.remove('hidden');
    loginError.textContent = errMsg || '';
  }

  function showApp() {
    loginView.classList.add('hidden');
    appView.classList.remove('hidden');
  }

  function closeSse() {
    if (sse) {
      sse.close();
      sse = null;
    }
  }

  function setStreaming(flag) {
    if (flag) {
      streamPill.classList.remove('hidden');
      stopBtn.classList.remove('hidden');
    } else {
      streamPill.classList.add('hidden');
      stopBtn.classList.add('hidden');
    }
  }

  async function api(path, opts) {
    const res = await fetch(path, Object.assign({ credentials: 'same-origin' }, opts || {}));
    if (res.status === 401) {
      showLogin('会话未认证或令牌已失效，请重新验证。');
      throw new Error('unauthorized');
    }
    const text = await res.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch (_) {}
    if (!res.ok) {
      throw new Error((data && data.error) || ('HTTP ' + res.status));
    }
    return data;
  }

  function renderSessions() {
    sessionSelect.textContent = '';
    const list = (state && state.sessions) || [];
    if (list.length === 0) {
      const opt = document.createElement('option');
      opt.value = '';
      opt.textContent = '暂无活动会话';
      sessionSelect.appendChild(opt);
      activeSessionId = null;
      return;
    }
    if (!activeSessionId || !list.some(s => s.sessionId === activeSessionId)) {
      activeSessionId = state.activeSessionId || list[0].sessionId;
    }
    for (const s of list) {
      const opt = document.createElement('option');
      opt.value = s.sessionId;
      opt.textContent = (s.title || s.sessionId) + (s.isStreaming ? ' · 生成中' : '');
      if (s.sessionId === activeSessionId) opt.selected = true;
      sessionSelect.appendChild(opt);
    }
  }

  function localizeRisk(level) {
    if (!level) return '';
    const v = String(level).toLowerCase();
    if (v === 'high' || v === 'critical') return '高风险';
    if (v === 'medium' || v === 'moderate') return '中等风险';
    if (v === 'low') return '低风险';
    return String(level);
  }

  function localizePermLabel(opt) {
    const raw = (opt.label || '').trim();
    const low = raw.toLowerCase();
    if (low === 'allow once') return '允许一次';
    if (low === 'always allow in this project') return '此项目始终允许';
    if (low === 'always allow') return '始终允许';
    if (low === 'allow for session' || low === 'allow in this session') return '本会话允许';
    if (low === 'deny' || low === 'reject') return '拒绝';
    if (raw) return raw;
    if (opt.kind === 'allow_once') return '允许一次';
    if (opt.kind === 'allow_always') return '始终允许';
    if (opt.kind === 'allow_session') return '本会话允许';
    if (opt.kind === 'deny') return '拒绝';
    return opt.optionId || '';
  }

  function renderPermissions() {
    permContainer.textContent = '';
    for (const p of pendingPermissions) {
      const card = document.createElement('div');
      card.className = 'perm-banner';

      const head = document.createElement('div');
      head.className = 'perm-head';
      const riskText = localizeRisk(p.riskLevel);
      head.textContent = '待确认：' + (p.toolName || p.kind || '工具') + (riskText ? ' · ' + riskText : '');
      card.appendChild(head);

      const q = document.createElement('div');
      q.className = 'perm-q';
      q.textContent = p.question || (p.detail ? '即将执行以下操作，是否允许？' : '工具请求执行，是否允许？');
      card.appendChild(q);

      if (p.detail) {
        const pre = document.createElement('pre');
        pre.className = 'perm-detail';
        pre.textContent = p.detail;
        card.appendChild(pre);
      }

      const actions = document.createElement('div');
      actions.className = 'perm-actions';
      const opts = (p.options && p.options.length > 0) ? p.options : [
        { optionId: 'allow_once', label: '允许一次', kind: 'allow_once' },
        { optionId: 'allow_session', label: '本会话允许', kind: 'allow_session' },
        { optionId: 'deny', label: '拒绝', kind: 'deny' }
      ];
      for (const opt of opts) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = opt.kind === 'deny' ? 'danger sm' : (opt.kind === 'allow_once' ? 'primary sm' : 'sm');
        btn.textContent = localizePermLabel(opt);
        btn.addEventListener('click', () => respondPermission(p.requestId, opt.optionId || opt.kind));
        actions.appendChild(btn);
      }
      card.appendChild(actions);
      permContainer.appendChild(card);
    }
  }

  function renderMessages() {
    const atBottom = (messagesEl.scrollHeight - messagesEl.scrollTop - messagesEl.clientHeight) < 80;
    messagesEl.textContent = '';
    if (!messages || messages.length === 0) {
      const empty = document.createElement('div');
      empty.className = 'empty';
      empty.textContent = activeSessionId ? '当前会话暂无消息' : '桌面端尚未打开会话';
      messagesEl.appendChild(empty);
      return;
    }
    for (const m of messages) {
      const box = document.createElement('div');
      box.className = 'msg ' + (m.role || 'assistant');

      const meta = document.createElement('div');
      meta.className = 'msg-meta';
      const roleLabel = m.role === 'user' ? '用户'
        : m.role === 'tool' ? ('工具' + (m.toolName ? ' · ' + m.toolName : ''))
        : m.role === 'system' ? '系统'
        : (m.kind === 'thinking' ? '思考' : '助手');
      meta.textContent = roleLabel + (m.isStreaming ? ' · 流式输出中' : '');
      box.appendChild(meta);

      const body = document.createElement('pre');
      body.className = 'msg-body';
      body.textContent = m.text || '';
      box.appendChild(body);

      messagesEl.appendChild(box);
    }
    if (atBottom) {
      messagesEl.scrollTop = messagesEl.scrollHeight;
    }
  }

  async function loadMessages(sessionId) {
    if (!sessionId) {
      messages = [];
      renderMessages();
      return;
    }
    const data = await api('/api/sessions/' + encodeURIComponent(sessionId) + '/messages?limit=120');
    messages = (data && data.messages) || [];
    setStreaming(Boolean(data && data.isStreaming));
    renderMessages();
  }

  async function refreshAll() {
    const s = await api('/api/state');
    state = s;
    pendingPermissions = (s && s.pendingPermissions) || [];
    showApp();
    renderSessions();
    renderPermissions();
    setStreaming(Boolean(s && s.isStreaming));
    if (activeSessionId) {
      await loadMessages(activeSessionId);
    } else {
      messages = [];
      renderMessages();
    }
    connectSse();
  }

  function applySseEvent(ev) {
    if (!ev || !ev.type) return;
    if (ev.type === 'permission_requested' && ev.pendingPermission) {
      pendingPermissions = pendingPermissions.filter(p => p.requestId !== ev.pendingPermission.requestId);
      pendingPermissions.push(ev.pendingPermission);
      renderPermissions();
      return;
    }
    if (ev.type === 'permission_resolved' && ev.resolvedRequestId) {
      pendingPermissions = pendingPermissions.filter(p => p.requestId !== ev.resolvedRequestId);
      renderPermissions();
      return;
    }
    if (ev.type === 'session_status') {
      if (!ev.sessionId || ev.sessionId === activeSessionId) {
        if (typeof ev.isStreaming === 'boolean') setStreaming(ev.isStreaming);
      }
      return;
    }
    if (ev.type === 'session_delta' && ev.sessionId === activeSessionId) {
      const idx = messages.findIndex(m => m.partId === ev.partId);
      if (idx >= 0) {
        messages[idx].text = (messages[idx].text || '') + (ev.delta || '');
        messages[idx].isStreaming = !ev.isFinal;
      } else if (ev.partId) {
        messages.push({
          partId: ev.partId,
          role: ev.role || 'assistant',
          kind: ev.kind || 'text',
          text: ev.delta || ev.text || '',
          toolName: ev.toolName || null,
          isStreaming: !ev.isFinal
        });
      }
      renderMessages();
      return;
    }
    if (ev.type === 'session_row' && ev.sessionId === activeSessionId) {
      const row = {
        partId: ev.partId || ('row-' + Date.now()),
        role: ev.role || 'assistant',
        kind: ev.kind || 'text',
        text: ev.text || '',
        toolName: ev.toolName || null,
        isStreaming: !ev.isFinal
      };
      const idx = messages.findIndex(m => m.partId === row.partId);
      if (idx >= 0) messages[idx] = row;
      else messages.push(row);
      renderMessages();
      return;
    }
    if (ev.type === 'state_changed' || ev.type === 'session_snapshot') {
      refreshAll().catch(() => {});
    }
  }

  function connectSse() {
    if (sse) return;
    sse = new EventSource('/api/events');
    sse.onopen = () => {
      connPill.textContent = '实时已连接';
      connPill.className = 'pill ok';
    };
    sse.onerror = () => {
      connPill.textContent = '重连中…';
      connPill.className = 'pill warn';
      if (!sseAuthProbing) {
        sseAuthProbing = true;
        fetch('/api/state', { credentials: 'same-origin' })
          .then(res => {
            if (res.status === 401) {
              showLogin('访问令牌已失效或已重置，请重新验证');
            }
          })
          .catch(() => {})
          .finally(() => { setTimeout(() => { sseAuthProbing = false; }, 1500); });
      }
    };
    const handle = (e) => {
      try { applySseEvent(JSON.parse(e.data)); } catch (_) {}
    };
    sse.onmessage = handle;
    ['session_delta', 'session_row', 'session_status', 'session_snapshot',
     'permission_requested', 'permission_resolved', 'state_changed'].forEach(t => {
      sse.addEventListener(t, handle);
    });
  }

  async function respondPermission(requestId, decision) {
    try {
      await api('/api/permissions/' + encodeURIComponent(requestId) + '/respond', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ decision })
      });
      pendingPermissions = pendingPermissions.filter(p => p.requestId !== requestId);
      renderPermissions();
    } catch (err) {
      if (err.message !== 'unauthorized') alert('审批失败：' + err.message);
    }
  }

  loginForm.addEventListener('submit', async (e) => {
    e.preventDefault();
    loginError.textContent = '';
    const token = tokenInput.value.trim();
    if (!token) return;
    try {
      const res = await fetch('/api/auth/login', {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ token })
      });
      const data = await res.json().catch(() => ({}));
      if (!res.ok) {
        loginError.textContent = data.error || '令牌无效或已锁定，请重试。';
        return;
      }
      tokenInput.value = '';
      await refreshAll();
    } catch (err) {
      loginError.textContent = '连接失败：' + err.message;
    }
  });

  logoutBtn.addEventListener('click', async () => {
    try {
      await fetch('/api/auth/logout', {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json' },
        body: '{}'
      });
    } catch (_) {}
    showLogin('已退出登录');
  });

  refreshBtn.addEventListener('click', () => refreshAll().catch(() => {}));

  sessionSelect.addEventListener('change', () => {
    activeSessionId = sessionSelect.value || null;
    loadMessages(activeSessionId).catch(() => {});
  });

  composerForm.addEventListener('submit', async (e) => {
    e.preventDefault();
    if (!activeSessionId) return;
    const text = promptInput.value.trim();
    if (!text) return;
    sendBtn.disabled = true;
    try {
      await api('/api/sessions/' + encodeURIComponent(activeSessionId) + '/send', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ text })
      });
      promptInput.value = '';
      setStreaming(true);
    } catch (err) {
      if (err.message !== 'unauthorized') alert('发送失败：' + err.message);
    } finally {
      sendBtn.disabled = false;
    }
  });

  stopBtn.addEventListener('click', async () => {
    if (!activeSessionId) return;
    try {
      await api('/api/sessions/' + encodeURIComponent(activeSessionId) + '/interrupt', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: '{}'
      });
      setStreaming(false);
    } catch (err) {
      if (err.message !== 'unauthorized') alert('停止失败：' + err.message);
    }
  });

  promptInput.addEventListener('keydown', (e) => {
    if (e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault();
      composerForm.requestSubmit();
    }
  });

  refreshAll().catch(() => {});
})();
</script>
</body>
</html>
""";
}
