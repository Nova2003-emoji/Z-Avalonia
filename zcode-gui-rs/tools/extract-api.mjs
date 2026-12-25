#!/usr/bin/env node
// Extract the window.zcode API surface from the minified Electron preload bundle.
//
// Inputs:
//   - preload bundle: out/preload/index.cjs (one-line, minified)
//   - tools/zcode-api-keys.json: top-level method keys of the exposed object
//   - tools/ipc-channel-enum.json: [[EnumKey, "zcode:..."], ...]
//
// Outputs:
//   - docs/window-zcode-api.json : [{name, kind, channels, args, raw}]
//   - docs/window-zcode-api.md   : human-readable, grouped by prefix

import { readFileSync, writeFileSync, mkdirSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const HERE = dirname(fileURLToPath(import.meta.url));
const ROOT = join(HERE, "..");
const BUNDLE = process.env.ZCODE_PRELOAD_BUNDLE || "/path/to/asar-out/out/preload/index.cjs";
const KEYS_FILE = join(HERE, "zcode-api-keys.json");
const ENUM_FILE = join(HERE, "ipc-channel-enum.json");
const OUT_JSON = join(ROOT, "docs", "window-zcode-api.json");
const OUT_MD = join(ROOT, "docs", "window-zcode-api.md");

const src = readFileSync(BUNDLE, "utf8");

// ---------------------------------------------------------------------------
// 1. Channel enum reverse map: "zcode:..." -> enum key, and enum key -> channel
// ---------------------------------------------------------------------------
const enumEntries = JSON.parse(readFileSync(ENUM_FILE, "utf8")); // [["Key","zcode:..."],...]
const enumKeyToChannel = new Map(enumEntries.map(([k, ch]) => [k, ch]));

// Also scan the whole bundle for `X={Key:"zcode:...",...}` objects (~170 pairs)
// to catch enum vars whose keys are not in the JSON (belt & braces).
const enumObjRe = /([A-Za-z_$][\w$]*)=\{((?:"[A-Za-z][\w$]*":"zcode:[\w./:-]+",?)+)\}/g;
for (const m of src.matchAll(enumObjRe)) {
  for (const p of m[2].matchAll(/"([A-Za-z][\w$]*)":"(zcode:[\w./:-]+)"/g)) {
    if (!enumKeyToChannel.has(p[1])) enumKeyToChannel.set(p[1], p[2]);
  }
}
console.log(`channel enum: ${enumKeyToChannel.size} keys resolved`);

// Some channels are plain string constants instead of enum members, e.g.
// `var bc="zcode:app-control-navigation"` used directly in .send(bc, ...) / .on(bc, ...).
const strConstRe = /([A-Za-z_$][\w$]*)="(zcode:[\w./:-]+)"/g;
const varToChannel = new Map();
for (const m of src.matchAll(strConstRe)) varToChannel.set(m[1], m[2]);
console.log(`string-constant channels: ${varToChannel.size} (e.g. ${[...varToChannel.keys()].slice(0, 5).join(", ")})`);

// resolveChannels also accepts direct string-constant vars like `bc`.
const channelsOf = (snippet) => {
  const chans = [];
  for (const m of snippet.matchAll(enumRefRe)) {
    const ch = enumKeyToChannel.get(m[2]) ?? varToChannel.get(m[2]);
    if (ch !== undefined) chans.push(ch);
  }
  for (const m of snippet.matchAll(/[^\w$.]([A-Za-z_$][\w$]*)\b/g)) {
    if (varToChannel.has(m[1])) chans.push(varToChannel.get(m[1]));
  }
  return [...new Set(chans)];
};

// Hand-resolved fallbacks for methods whose channel wiring is indirect
// (callback registered into a Set, notified from an ipcRenderer.on handler elsewhere
// in the bundle) or purely local (no IPC at all). Each entry cites the evidence.
const FALLBACKS = {
  // `y.ipcRenderer.on(v.OpenWorkspacePath,(t,n)=>{...for(let r of Sc)r(n)})` @ ~798425;
  // onOpenWorkspacePath registers into Sc (and drains queued hy).
  onOpenWorkspacePath: ["zcode:open-workspace-path"],
  // `y.ipcRenderer.on(v.ShareImport,(t,n)=>{...for(let r of xc)r(n)})` @ ~798480;
  // onShareImport registers into xc (queued in yy).
  onShareImport: ["zcode:share-import"],
  // `y.ipcRenderer.on(v.UpdateStateChanged,(t,n)=>{v0(n)})`; v0 notifies py.
  onUpdateStateChanged: ["zcode:update-state-changed"],
  // `y.ipcRenderer.on(v.UpdateReady,(t,n)=>{b0(n)})`; b0 notifies uy.
  onUpdateReady: ["zcode:update-ready"],
  // `y.ipcRenderer.on(v.PostUpdateReleaseNotes,(t,n)=>{S0(n)})`; S0 notifies my.
  onPostUpdateReleaseNotes: ["zcode:post-update-release-notes"],
  // Local only: reads cached metrics `kc` or `qR()` — no IPC channel involved.
  getWindowControlsOverlayMetrics: [],
  // Local only: `y.webUtils.getPathForFile(t)` — no IPC channel involved.
  getPathForFile: [],
};

// ---------------------------------------------------------------------------
// 2. Locate the `exposeInMainWorld("zcode", { ... })` object literal
// ---------------------------------------------------------------------------
const anchor = src.indexOf('exposeInMainWorld("zcode",{');
if (anchor === -1) throw new Error('exposeInMainWorld("zcode" not found');
// object literal starts right after the comma
const objStart = src.indexOf("{", anchor);
// brace matching (strings, escapes, template literals, comments-aware-ish)
function matchBrace(s, start) {
  let depth = 0, i = start;
  let inStr = null; // ' " `
  for (; i < s.length; i++) {
    const c = s[i];
    if (inStr) {
      if (c === "\\") { i++; continue; }
      if (c === inStr) inStr = null;
      continue;
    }
    if (c === '"' || c === "'" || c === "`") { inStr = c; continue; }
    if (c === "{") depth++;
    else if (c === "}") { depth--; if (depth === 0) return i; }
  }
  throw new Error("unbalanced braces");
}
const objEnd = matchBrace(src, objStart);
const objSrc = src.slice(objStart + 1, objEnd); // inside the object literal
console.log(`zcode object literal: ${objSrc.length} chars`);

// ---------------------------------------------------------------------------
// 3. Split top-level properties of the object literal
// ---------------------------------------------------------------------------
function splitTopProps(s) {
  const parts = [];
  let depth = 0, inStr = null, start = 0;
  for (let i = 0; i < s.length; i++) {
    const c = s[i];
    if (inStr) {
      if (c === "\\") { i++; continue; }
      if (c === inStr) inStr = null;
      continue;
    }
    if (c === '"' || c === "'" || c === "`") { inStr = c; continue; }
    if (c === "{" || c === "(" || c === "[") depth++;
    else if (c === "}" || c === ")" || c === "]") depth--;
    else if (c === "," && depth === 0) { parts.push(s.slice(start, i)); start = i + 1; }
  }
  if (s.slice(start).trim()) parts.push(s.slice(start));
  return parts;
}
const props = splitTopProps(objSrc);
console.log(`top-level properties: ${props.length}`);

// ---------------------------------------------------------------------------
// 4. Parse each property
// ---------------------------------------------------------------------------
// property name = leading identifier before ':' (all keys are plain identifiers here)
function parseProp(p) {
  const m = p.match(/^([A-Za-z_$][\w$]*)\s*:\s*/);
  if (!m) return null;
  return { name: m[1], body: p.slice(m[0].length) };
}

// Find all `ENUMVAR.Key` references inside a snippet -> resolved channels (ordered, deduped)
const enumRefRe = /([A-Za-z_$][\w$]*)\.([A-Za-z_$][\w$]*)/g;
function resolveChannels(snippet) {
  return channelsOf(snippet);
}

// Extract arrow-fn parameter names. Body may start with the `s(fn,"name")` wrapper,
// so search for the first top-level `(params)=>` / `param=>` arrow signature.
function extractArgs(body) {
  const m = body.match(/\(([^()]*(?:\([^()]*\)[^()]*)*)\)\s*=>/) || body.match(/(?:^|[=(]\s*)([A-Za-z_$][\w$]*)\s*=>/);
  if (!m) return [];
  if (!m[1].trim()) return [];
  // destructure params like {a,b} appear inside parens; split top-level commas
  const raw = m[1];
  const args = [];
  let depth = 0, cur = "";
  for (const c of raw) {
    if (c === "{" || c === "(" || c === "[") { depth++; cur += c; }
    else if (c === "}" || c === ")" || c === "]") { depth--; cur += c; }
    else if (c === "," && depth === 0) { args.push(cur.trim()); cur = ""; }
    else cur += c;
  }
  if (cur.trim()) args.push(cur.trim());
  // normalize: `x=y` default -> "x"; destructured -> keep as-is
  return args.map((a) => {
    const mm = a.match(/^[A-Za-z_$][\w$]*$/) ? a : a;
    const d = a.match(/^([A-Za-z_$][\w$]*)\s*=/);
    return d ? d[1] : a;
  });
}

const out = [];
const unresolved = [];

for (const p of props) {
  const parsed = parseProp(p);
  if (!parsed) { unresolved.push(p.slice(0, 60)); continue; }
  const { name, body } = parsed;
  const args = extractArgs(body);
  let chans = resolveChannels(body);
  if (!chans.length && name in FALLBACKS) {
    // Empty fallback = verified local-only (no IPC); mark explicitly, not "?".
    const fb = FALLBACKS[name];
    chans = fb.length ? fb : ["local (no IPC)"];
  }

  let kind = "sync";
  if (name.startsWith("on")) kind = "listener";
  else if (/\.ipcRenderer\.invoke\(/.test(body)) kind = "invoke";
  else if (/\.ipcRenderer\.send(Sync)?\(/.test(body)) kind = /\.sendSync\(/.test(body) ? "sync" : "send";

  out.push({
    name,
    kind,
    channels: chans.length ? chans : ["?"],
    args,
    raw: body.slice(0, 300),
  });
  if (!chans.length) unresolved.push(name);
}

// ---------------------------------------------------------------------------
// 5. Extra: listener channels registered via `.on()` anywhere in the preload
//    (covers onXxx methods plus any second expose segment subscriptions)
// ---------------------------------------------------------------------------
const onCallRe = /\.on\(([A-Za-z_$][\w$]*)\.([A-Za-z_$][\w$]*)/g;
const listenerChannels = new Set();
for (const m of src.matchAll(onCallRe)) {
  const ch = enumKeyToChannel.get(m[2]);
  if (ch) listenerChannels.add(ch);
}
console.log(`listener channels found via .on(): ${listenerChannels.size}`);

// ---------------------------------------------------------------------------
// 6. Write JSON
// ---------------------------------------------------------------------------
mkdirSync(join(ROOT, "docs"), { recursive: true });
writeFileSync(OUT_JSON, JSON.stringify(out, null, 2) + "\n");

// ---------------------------------------------------------------------------
// 7. Write Markdown grouped by prefix
// ---------------------------------------------------------------------------
function groupOf(name) {
  const g = [
    ["remote", /^connectRemote|RemoteSession|^disposeRemote|requestSourceSettingsAttachment|cancelPendingRemoteConnection|bindRemoteWorkspace/],
    ["webRemoteControl", /WebRemoteControl/i],
    ["docker", /docker|wsl|ssh/i],
    ["mcp", /mcp/i],
    ["file-dialog", /^(select|saveFile|printPageToPdf|getPathForFile|createTemp|materialize|getFileApplications|openFileWith|openInFileManager|openInEditor|openExternal|getInstalledEditors|getApplicationIcon)/],
    ["microphone", /microphone/i],
    ["browserView", /browser|Browser|[Tt]ab$/],
    ["embeddedBrowser", /EmbeddedBrowser|embedded/i],
    // browserView must come after embeddedBrowser so EmbeddedBrowser* wins there

    ["window-controls", /Window|TitleBar|Zoom|FullScreen|Tray|Shortcut|DesktopCommand|CloseActive|DeviceId|AppControl|OpenWorkspace|OpenFeedback|OpenTip|Locale|CuaPermission|CuaHelper|Tickets|Settings/],
    ["telemetry", /report|Arms|Ttft|Trace|HeapSample|Log|log\b|Notification|[Tt]elemetry/],
    ["update", /Update/i],
    ["workspace", /workspace|project|directory|ShareImport|OAuth|Payment|Community|Extension/i],
    ["session", /session|conversation|thread|Task/i],
    ["app-settings", /AppSettings|StdioTap|RendererAction|RendererReady|Screenshot/i],
  ];
  for (const [label, re] of g) if (re.test(name)) return label;
  if (name.startsWith("on")) return "events (unclassified)";
  return "other";
}

const groups = new Map();
for (const m of out) {
  const g = groupOf(m.name);
  if (!groups.has(g)) groups.set(g, []);
  groups.get(g).push(m);
}

const sorted = [...groups.entries()].sort((a, b) => b[1].length - a[1].length);
let md = `# window.zcode API surface\n\nExtracted from the Electron preload bundle (\`out/preload/index.cjs\`).\n\n` +
  `- Total methods: **${out.length}**\n` +
  `- Fully resolved channels: **${out.filter((m) => m.channels[0] !== "?").length}**\n` +
  `- Unresolved: ${unresolved.length ? unresolved.join(", ") : "none"}\n\n`;

for (const [g, methods] of sorted) {
  md += `## ${g} (${methods.length})\n\n`;
  md += "| method | kind | channel(s) | args |\n|---|---|---|---|\n";
  for (const m of methods) {
    md += `| \`${m.name}\` | ${m.kind} | ${m.channels.join(", ")} | ${m.args.join(", ") || "—"} |\n`;
  }
  md += "\n";
}

md += `## Listener channels (.on() registrations across preload)\n\n`;
for (const ch of [...listenerChannels].sort()) md += `- \`${ch}\`\n`;
md += "\n";

writeFileSync(OUT_MD, md);

// ---------------------------------------------------------------------------
// 8. Verify: every key from zcode-api-keys.json appears in the JSON output
// ---------------------------------------------------------------------------
const keys = JSON.parse(readFileSync(KEYS_FILE, "utf8"));
const extracted = new Set(out.map((m) => m.name));
const missing = keys.filter((k) => !extracted.has(k));
const extra = [...extracted].filter((k) => !keys.includes(k));

console.log(`\nkeys file: ${keys.length}, extracted: ${out.length}`);
console.log(`missing from output: ${missing.length ? missing.join(", ") : "none"}`);
console.log(`extra in output: ${extra.length ? extra.join(", ") : "none"}`);
console.log(`resolved channels: ${out.filter((m) => m.channels[0] !== "?").length}/${out.length}`);
console.log(`\nwrote ${OUT_JSON}`);
console.log(`wrote ${OUT_MD}`);
