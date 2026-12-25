#!/usr/bin/env python3
"""Extract the ZCode GUI(host) <-> daemon(Source Server) WebSocket protocol surface.

Inputs (read-only):
  - Desktop host bundle:  ~/tmp-zcode-gui/asar-out/out/host/index.js + chunk-*.js
  - Daemon reference:     ~/.zcode/server/releases/<ver>/runtime/server-core.js

The daemon bundle (server-core.js) is the authoritative source: its protocol
tables are NOT minified there (var V4_METHODS = { connectionFlow: "v4/connection/flow", ... },
var V4_NOTIFICATIONS = { conversationFrame: "v4/conversation/frame", ... }, plus the
unminified zod schemas v4ConversationSubscribeParamsSchema etc.). The host bundle is
minified but carries the same tables under short names (Nt={connectionFlow:...},
Da={offPeakLifecycle:...}) and the same event enum (Nse=e.enum(["session.created",...])).

Outputs (written into docs/ next to this script's repo):
  - docs/protocol-methods.json  [{key, uri, kind, direction, schema:{params,result}}]
  - docs/protocol-events.json   {enums: [...], envelopes: {...}, notifications: {...}}
  - docs/protocol.md            human-readable protocol doc (transport, auth, framing,
                                method table, event table) with verbatim bundle snippets
"""

from __future__ import annotations

import json
import re
import sys
from pathlib import Path
from typing import Any

HOST_DIR = Path("/path/to/asar-out/out/host")
HOST_INDEX = HOST_DIR / "index.js"
SERVER_CORE = Path(
    "~/.zcode/server/releases/<version>/runtime/server-core.js"
)
REPO = Path(__file__).resolve().parent.parent
DOCS = REPO / "docs"


def read(p: Path) -> str:
    return p.read_text(encoding="utf-8", errors="replace")


# ---------------------------------------------------------------------------
# 1. Method tables
# ---------------------------------------------------------------------------

# server-core.js is unminified in the protocol sections: `key: "uri",`
# A URI-style method string preceded by an identifier key.
PAIR_RE = re.compile(r'([A-Za-z_$][A-Za-z0-9_$]*)\s*:\s*"(v[24]/[A-Za-z0-9/_-]+)"')


def extract_kv_pairs(text: str, uris: set[str]) -> dict[str, str]:
    """uri -> nearest preceding key, preferring the table-style pairs."""
    out: dict[str, str] = {}
    for m in PAIR_RE.finditer(text):
        uri = m.group(2)
        if uri in uris:
            # first (table) occurrence wins; tables are declared before use sites
            out.setdefault(uri, m.group(1))
    return out


def quoted_uris(text: str) -> set[str]:
    return set(re.findall(r'"(v[24]/[A-Za-z0-9/_-]+)"', text))


# Non-minified table extraction from server-core.js
TABLE_RE = re.compile(r"var\s+(\w+)\s*=\s*\{(.*?)\};", re.S)


def extract_named_tables(text: str) -> dict[str, dict[str, str]]:
    """Find `var NAME = { k: "v/..", ... };` blocks (comments stripped first)."""
    stripped = re.sub(r"//[^\n]*", "", text)
    tables: dict[str, dict[str, str]] = {}
    for m in TABLE_RE.finditer(stripped):
        body = m.group(2)
        if '"v' not in body:
            continue
        pairs = PAIR_RE.findall(body)
        if pairs:
            tables[m.group(1)] = {k: v for k, v in pairs}
    # zcodeProtocolMethods values are dotted refs (appControlProtocol.listProjects.method);
    # resolve them from the appControlProtocol table which holds literal URIs.
    mm = re.search(r"var zcodeProtocolMethods = \{(.*?)\n\};", stripped, re.S)
    if mm:
        proto = {}
        pm = re.search(r"var appControlProtocol = \{(.*?)\n\};", stripped, re.S)
        if pm:
            proto = dict(PAIR_RE.findall(pm.group(1)))
        resolved: dict[str, str] = {}
        # appControlProtocol entries: `name: method("uriName", ...)`
        proto_method_names = {}
        if pm:
            for nm in re.finditer(r'(\w+):\s*method\(\s*"([^"]+)"', pm.group(1)):
                proto_method_names[nm.group(1)] = f"appControl/{nm.group(2)}"
        for line in mm.group(1).splitlines():
            lm = re.match(r"\s*(\w+):\s*(.+?),?\s*$", line)
            if not lm:
                continue
            key, val = lm.group(1), lm.group(2).strip().rstrip(",").strip()
            sm = re.match(r'^"(.+)"$', val)
            if sm:
                resolved[key] = sm.group(1)
                continue
            dm = re.match(r"(\w+)\.(\w+)\.method$", val)
            if dm and dm.group(1) == "appControlProtocol":
                uri = proto.get(dm.group(2)) or proto_method_names.get(dm.group(2))
                if uri:
                    resolved[key] = uri
        # bare identifier refs like `session/appControl/cancel` style constants
        for cm in re.finditer(r"(\w+):\s*(\w+),", mm.group(1)):
            const = re.search(
                r"var\s+" + re.escape(cm.group(2)) + r'\s*=\s*"([^"]+)"', stripped
            )
            if const:
                resolved[cm.group(1)] = const.group(1)
        if resolved:
            tables["zcodeProtocolMethods"] = resolved
    return tables


# ---------------------------------------------------------------------------
# 2. Event enum
# ---------------------------------------------------------------------------

# e.enum(["session.created", ...])  (host, minified z as e / Nse=...)
# z85.enum(["session.created", ...]) (daemon, unminified)
ENUM_ARR_RE = re.compile(
    r'(\w[\w$]*)\s*=\s*\w[\w$]*\.enum\(\[("session\.created".*?)\]\)', re.S
)


def extract_event_enum(text: str) -> tuple[list[str], str | None]:
    for m in ENUM_ARR_RE.finditer(text):
        names = re.findall(r'"([a-zA-Z0-9_.]+)"', m.group(2))
        if names and names[0] == "session.created":
            return names, m.group(1)
    return [], None


# Event payload envelope union (daemon): zcodeSessionEventEnvelopeFor("t", schema)
ENVELOPE_RE = re.compile(
    r'zcodeSessionEventEnvelopeFor\("([a-zA-Z0-9_.]+)",\s*(\w+)\)'
)
# Host payload union: se("session.created",MZ)
HOST_ENVELOPE_RE = re.compile(r'\bse\("([a-zA-Z0-9_.]+)",(\w+)\)')


# ---------------------------------------------------------------------------
# 3. Zod schema -> pseudo-schema (best effort, against unminified server-core)
# ---------------------------------------------------------------------------

class SchemaParser:
    """Very small best-effort parser of unminified zod definitions:
    zNN.object({...}), .strict()/.strictObject, .extend({...}), .optional(),
    zNN.enum([...]), zNN.literal(x), zNN.array(x), zNN.record(a,b),
    zNN.union([...]), zNN.discriminatedUnion("field",[...]), zNN.boolean() etc.
    We only need field names + a readable type string."""

    def __init__(self, text: str):
        self.text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
        self.text = re.sub(r"//[^\n]*", "", self.text)
        self.cache: dict[str, dict[str, Any] | str | None] = {}

    def var(self, name: str) -> str | None:
        m = re.search(r"var\s+" + re.escape(name) + r"\s*=\s*", self.text)
        if not m:
            return None
        return self._expr(self.text, m.end())

    @staticmethod
    def _expr(text: str, start: int) -> str:
        """Grab the (balanced) expression starting at `start` up to the
        terminating ';' at depth 0."""
        depth = 0
        i = start
        in_str = None
        while i < len(text):
            c = text[i]
            if in_str:
                if c == "\\":
                    i += 2
                    continue
                if c == in_str:
                    in_str = None
            elif c in "\"'`":
                in_str = c
            elif c in "([{":
                depth += 1
            elif c in ")]}":
                depth -= 1
            elif c == ";" and depth == 0:
                break
            i += 1
        return text[start:i].strip().rstrip(";").strip()

    # ---- pseudo-schema rendering -------------------------------------
    def render(self, expr: str, depth: int = 0) -> Any:
        if depth > 6:
            return {"...": expr[:80]}
        expr = expr.strip()
        # trailing chained modifiers: .min(1).max(x).optional() etc.
        stripped_expr = re.sub(
            r"(\.(min|max|trim|nonnegative|int|positive|max\([0-9*+ ]+\))\(\))*$",
            "",
            expr,
        )
        stripped_expr = re.sub(r"\.optional\(\)$", "", stripped_expr)
        stripped_expr = re.sub(r"\.nullable\(\)$", "", stripped_expr)
        if stripped_expr and not re.match(
            r"^\w[\w$]*\.(object|strictObject|enum|literal|array|record|union|discriminatedUnion|extend|boolean|number|string)\(",
            stripped_expr,
        ) and "." in stripped_expr:
            # resolve dotted identifier chains (e.g. Foo.Bar.schema)
            m0 = re.match(r"^(\w[\w$]*)$", stripped_expr)
            if m0:
                pass  # handled below via var()
        key = expr[:200]
        if key in self.cache:
            return self.cache[key]

        result: Any = None
        m = re.match(r"^(\w[\w$]*)\.(object|strictObject)\(", expr)
        if m:
            body = self._balance(expr, m.end() - 1)
            result = {
                "type": "object"
                + (" (strict)" if m.group(2) == "strictObject" or ".strict()" in expr else ""),
                "fields": self._fields(body, depth),
            }
        else:
            m = re.match(r"^(\w[\w$]*)\.enum\(", expr)
            if m:
                body = self._balance(expr, m.end() - 1)
                vals = re.findall(r'"([^"]+)"', body)
                if not vals:
                    vals = [
                        v.strip()
                        for v in body.split(",")
                        if v.strip() and re.match(r"^[A-Za-z0-9_.]+$", v.strip())
                    ]
                result = {"type": "enum", "values": vals}
            else:
                m = re.match(r'^(\w[\w$]*)\.literal\(("?[^)]*)\)', expr)
                if m:
                    result = {"type": "literal", "value": m.group(2).strip('"')}
                elif re.match(r"^(\w[\w$]*)\.(boolean|number|string)\(\)", expr):
                    result = {"type": re.match(r"^(\w[\w$]*)\.(boolean|number|string)\(\)", expr).group(2)}
                elif re.match(r"^\w[\w$]*\.(string|number|boolean)\(", expr):
                    # chained validators: z.string().trim().min(1).max(5) / z.number().int().nonnegative()
                    base = re.match(r"^\w[\w$]*\.(string|number|boolean)\(", expr).group(1)
                    result = {"type": base}
                elif re.match(r"^\w[\w$]*\.array\(", expr):
                    inner = self._balance(expr, expr.index("("))
                    result = {
                        "type": "array",
                        "items": self.render(inner, depth + 1),
                    }
                elif re.match(r"^\w[\w$]*\.record\(", expr):
                    parts = self._split_top(expr[expr.index("(") + 1 : -1])
                    result = {
                        "type": "record",
                        "key": parts[0].strip() if parts else "string",
                        "value": self.render(parts[1], depth + 1) if len(parts) > 1 else "unknown",
                    }
                elif re.match(r"^\w[\w$]*\.union\(|^\w[\w$]*\.discriminatedUnion\(", expr):
                    disc = None
                    dm = re.search(r'discriminatedUnion\("(\w+)",', expr)
                    if dm:
                        disc = dm.group(1)
                    open_idx = expr.index("(")
                    inner = self._balance(expr, open_idx)
                    if disc:
                        # drop the leading "discriminator" argument
                        parts = self._split_top(inner)
                        inner = ",".join(parts[1:]).strip()
                    if inner.startswith("[") and inner.endswith("]"):
                        inner = inner[1:-1].strip()
                    variants = self._split_top(inner)
                    rendered = [self.render(v, depth + 1) for v in variants]
                    result = (
                        {"type": "discriminatedUnion", "by": disc, "variants": rendered}
                        if disc
                        else {"type": "union", "variants": rendered}
                    )
                else:
                    m = re.match(r"^(\w[\w$]*)\.extend\(", expr)
                    if m:
                        base = self.render(m.group(1), depth + 1)
                        body = self._balance(expr, m.end() - 1)
                        extra = self._fields(body, depth)
                        if isinstance(base, dict) and "fields" in base:
                            fields = dict(base["fields"])
                            fields.update(extra)
                            result = {"type": base.get("type", "object"), "fields": fields}
                        else:
                            result = {"type": "extend", "base": m.group(1), "fields": extra}
                    else:
                        m = re.match(r"^(\w[\w$]*)", expr)
                        if m:
                            ref = self.var(m.group(1))
                            if ref:
                                inner = self.render(ref, depth + 1)
                                # append remaining chain (e.g. ".optional()")
                                if isinstance(inner, dict):
                                    rest = expr[m.end(1):]
                                    if re.search(r"\.optional\(\)", rest):
                                        inner = dict(inner)
                                        inner["optional"] = True
                                result = inner
                        if result is None:
                            result = expr[:120]
        # post-decorators: only trailing .optional()/.nullable() apply to the whole expr
        if isinstance(result, dict):
            if re.search(r"\.optional\(\)\s*$", expr):
                result = dict(result)
                result["optional"] = True
            if re.search(r"\.nullable\(\)\s*$", expr):
                result = dict(result)
                result["nullable"] = True
        self.cache[key] = result
        return result

    def _fields(self, body: str, depth: int) -> dict[str, Any]:
        fields: dict[str, Any] = {}
        body = body.strip()
        # strip an outer enclosing brace pair if present
        if body.startswith("{") and body.endswith("}"):
            body = body[1:-1].strip()
        for chunk in self._split_top(body):
            chunk = chunk.strip()
            if not chunk:
                continue
            fm = re.match(r'^"?([A-Za-z0-9_$]+)"?\s*:\s*(.+)$', chunk, re.S)
            if not fm:
                continue
            name, val = fm.group(1), fm.group(2).strip()
            optional = bool(re.search(r"\.optional\(\)\s*$", val))
            nullable = bool(re.search(r"\.nullable\(\)\s*$", val))
            val = re.sub(r"\.(superRefine|refine)\(.*$", "", val, flags=re.S).strip()
            rendered = self.render(val, depth + 1)
            entry = rendered if isinstance(rendered, dict) else {"type": str(rendered)}
            if isinstance(entry, dict):
                entry = dict(entry)
                if optional:
                    entry["optional"] = True
                if nullable:
                    entry["nullable"] = True
            fields[name] = entry
        return fields

    @staticmethod
    def _balance(expr: str, open_idx: int) -> str:
        """Return contents inside the paren opened at open_idx (which points at '(')."""
        depth = 0
        i = open_idx
        in_str = None
        while i < len(expr):
            c = expr[i]
            if in_str:
                if c == "\\":
                    i += 2
                    continue
                if c == in_str:
                    in_str = None
            elif c in "\"'`":
                in_str = c
            elif c == "(":
                depth += 1
            elif c == ")":
                depth -= 1
                if depth == 0:
                    return expr[open_idx + 1 : i]
            i += 1
        return expr[open_idx + 1 :]

    @staticmethod
    def _split_top(s: str) -> list[str]:
        parts: list[str] = []
        depth = 0
        in_str = None
        in_regex = False
        cur: list[str] = []
        i = 0
        while i < len(s):
            c = s[i]
            if in_str:
                cur.append(c)
                if c == "\\":
                    cur.append(s[i + 1] if i + 1 < len(s) else "")
                    i += 2
                    continue
                if c == in_str:
                    in_str = None
            elif in_regex:
                cur.append(c)
                if c == "\\":
                    cur.append(s[i + 1] if i + 1 < len(s) else "")
                    i += 2
                    continue
                if c == "/":
                    in_regex = False
            elif c == "/" and cur and (cur[-1] in "(,:" or cur[-1].isspace()):
                in_regex = True
                cur.append(c)
            elif c in "\"'`":
                in_str = c
                cur.append(c)
            elif c in "([{":
                depth += 1
                cur.append(c)
            elif c in ")]}":
                depth -= 1
                cur.append(c)
            elif c == "," and depth == 0:
                parts.append("".join(cur))
                cur = []
            else:
                cur.append(c)
            i += 1
        if cur:
            parts.append("".join(cur))
        return parts


# ---------------------------------------------------------------------------
# Schema mapping for the top methods/notifications
# ---------------------------------------------------------------------------

SCHEMA_MAP = {
    "v4/conversation/subscribe": ("v4ConversationSubscribeParamsSchema", "v4ConversationSubscribeResultSchema"),
    "v4/conversation/unsubscribe": ("v4ConversationUnsubscribeParamsSchema", None),
    "v4/conversation/resync": ("v4ConversationResyncParamsSchema", "v4ConversationResyncResultSchema"),
    "v4/conversation/rowsRange": ("v4ConversationRowsRangeParamsSchema", "v4ConversationRowsRangeResultSchema"),
    "v4/conversation/plans": ("v4ConversationPlansParamsSchema", "v4ConversationPlansResultSchema"),
    "v4/conversation/fileChanges": ("v4ConversationFileChangesParamsSchema", "v4ConversationFileChangesResultSchema"),
    "v4/conversation/fileRewindPreview": ("v4ConversationFileRewindPreviewParamsSchema", "v4ConversationFileRewindPreviewResultSchema"),
    "v4/conversation/inputPrediction": ("v4ConversationInputPredictionParamsSchema", "v4ConversationInputPredictionResultSchema"),
    "v4/conversation/usage": ("v4ConversationUsageParamsSchema", "v4ConversationUsageResultSchema"),
    "v4/conversation/contextComposition": ("v4ConversationContextCompositionParamsSchema", "v4ConversationContextCompositionResultSchema"),
    "v4/conversation/attachmentRead": ("v4ConversationAttachmentReadParamsSchema", "v4ConversationAttachmentReadResultSchema"),
    "v4/conversation/attachmentStat": ("v4ConversationAttachmentStatParamsSchema", "v4ConversationAttachmentStatResultSchema"),
    "v4/conversation/backgroundBashOutput": ("v4BackgroundBashOutputParamsSchema", "backgroundBashOutputResultSchema"),
    "v4/conversation/workflowRunEvents": ("v4ConversationWorkflowRunEventsParamsSchema", "v4ConversationWorkflowRunEventsResultSchema"),
    "v4/conversation/workflowRuns": ("v4ConversationWorkflowRunsParamsSchema", "v4ConversationWorkflowRunsResultSchema"),
    "v4/usage/stats": ("v4UsageStatsParamsSchema", "v4UsageStatsResultSchema"),
    "v4/attachment/begin": ("v4AttachmentBeginParamsSchema", "v4AttachmentBeginResultSchema"),
    "v4/attachment/chunk": ("v4AttachmentChunkParamsSchema", "v4AttachmentChunkResultSchema"),
    "v4/attachment/commit": ("v4AttachmentTerminalParamsSchema", "v4AttachmentCommitResultSchema"),
    "v4/attachment/abort": ("v4AttachmentTerminalParamsSchema", "v4AttachmentAbortResultSchema"),
    "v4/attachment/read": ("v4AttachmentReadParamsSchema", "v4AttachmentReadResultSchema"),
    "v4/attachment/previewSource": ("v4AttachmentPreviewSourceParamsSchema", None),
    "v4/controller/subscribe": ("controllerSubscribeParamsSchema", "controllerSubscribeResultSchema"),
    "v4/controller/resync": ("controllerResyncParamsSchema", "controllerResyncResultSchema"),
    "v4/controller/unsubscribe": ("controllerUnsubscribeParamsSchema", None),
    "v4/sessionsIndex/reconcile": ("sessionsIndexReconcileParamsSchema", "sessionsIndexReconcileResultSchema"),
    "v4/connection/flow": ("v4ConnectionFlowParamsSchema", "v4ConnectionFlowResultSchema"),
    "v4/command": (None, "commandAckSchema"),
    "v4/commands/query": ("commandsQueryParamsSchema", "commandsQueryResultSchema"),
    "v4/offPeak/lifecycle": (None, "offPeakLifecycleNotificationSchema"),
    "v4/conversation/offPeakControl": ("offPeakControlParamsSchema", None),
    # v4/conversation/frame payload is createTopicFrameSchema(snapshot, deltas).extend(...) —
    # rendered structurally below from the generator call.
    "v4/conversation/frame": (None, None),
    "v4/telemetry/event": (None, None),
    "v4/storage/sessionData/measure": (None, None),
}

DIRECTION = {
    "v4/conversation/frame": "daemon→gui (notification)",
    "v4/telemetry/event": "gui→daemon→cli (fact forwarding)",
    "v4/telemetry/local-ttft": "gui→daemon→cli (fact forwarding)",
    "v4/telemetry/model-request-metrics": "cli→daemon→gui (live-only)",
    "v4/telemetry/turn-admission": "cli→daemon (live-only)",
    "v4/offPeak/lifecycle": "cli→daemon→gui (notification)",
    "v4/cua/permission-observation": "cli→daemon (live-only)",
    "v4/plugin-ui/tool-result": "plugin→daemon→gui (live-only)",
    "v4/conversation/contextCompositionChanged": "cli→daemon→gui (live-only)",
}


def main() -> int:
    host = read(HOST_INDEX)
    # include chunks for completeness (event enum lives in chunk-IEBWXNOE)
    host_chunks = {p.name: read(p) for p in sorted(HOST_DIR.glob("chunk-*.js"))}
    host_all = host + "\n".join(host_chunks.values())
    daemon = read(SERVER_CORE)

    report: dict[str, Any] = {}

    # ---- tables ----
    daemon_tables = extract_named_tables(daemon)
    host_tables = extract_named_tables(re.sub(r"//[^\n]*", "", host_all))

    v4_methods = daemon_tables.get("V4_METHODS", {})
    v4_notifications = daemon_tables.get("V4_NOTIFICATIONS", {})
    host_v4_methods = {}
    host_v4_notifications = {}
    for name, tbl in host_tables.items():
        if any(u.startswith("v4/") for u in tbl.values()):
            if "offPeakLifecycle" in tbl and "conversationFrame" in tbl and "modelRequestMetrics" in tbl:
                host_v4_notifications = tbl
            elif "connectionFlow" in tbl and "controllerSubscribe" in tbl:
                host_v4_methods = tbl

    # CLI-protocol table (daemon<->cli over stdio NDJSON)
    cli_methods = daemon_tables.get("zcodeProtocolMethods", {})
    cli_notifications = daemon_tables.get("zcodeProtocolNotifications", {})

    daemon_uris = quoted_uris(daemon)
    host_uris = quoted_uris(host_all)
    union = sorted(daemon_uris | host_uris)
    v4_union = sorted(u for u in union if u.startswith("v4/"))
    v2_union = sorted(u for u in union if u.startswith("v2/"))

    # v2 category (storage namespace) classification, from PREFIX_RULES / jze
    v2_category = {}
    cat = re.search(r"(?:PREFIX_RULES|jze)=\{(.*?)\}\s*[,;]", daemon + host_all, re.S)
    if cat:
        for cm in re.finditer(r'(\w+):\s*\[(.*?)\]', "{" + cat.group(1) + "}", re.S):
            for um in re.finditer(r'"(v2/[^"]+)"', cm.group(2)):
                v2_category[um.group(1)] = cm.group(1)
    # fallback via the other bundle
    if not v2_category:
        for cm in re.finditer(r'(\w+):\s*\[((?:"v2/[^"]+"|,|\s)*)\]', daemon + host_all):
            v2s = re.findall(r'"(v2/[^"]+)"', cm.group(2))
            if v2s:
                for u in v2s:
                    v2_category[u] = cm.group(1)

    # ---- events ----
    daemon_events, daemon_evt_var = extract_event_enum(daemon)
    host_events, host_evt_var = extract_event_enum(host_all)
    events = host_events or daemon_events

    daemon_env = dict(ENVELOPE_RE.findall(daemon))
    host_env = dict(HOST_ENVELOPE_RE.findall(host_all))

    # payload schemas resolved from daemon
    sp = SchemaParser(daemon)
    envelopes = {}
    for ev, schema_var in daemon_env.items():
        expr = sp.var(schema_var)
        envelopes[ev] = sp.render(expr) if expr else {"schema": schema_var}

    # ---- schema extraction for mapped methods ----
    schemas = {}
    for uri, (p_var, r_var) in SCHEMA_MAP.items():
        entry = {}
        if p_var:
            expr = sp.var(p_var)
            if expr:
                entry["params"] = sp.render(expr)
        if r_var:
            expr = sp.var(r_var)
            if expr:
                entry["result"] = sp.render(expr)
        if entry:
            schemas[uri] = entry

    # conversation/frame is a generated frame schema; describe it structurally.
    def _render_named(name: str) -> Any:
        expr = sp.var(name)
        return sp.render(expr) if expr else {"schemaRef": name}

    schemas["v4/conversation/frame"] = {
        "result": {
            "type": "object",
            "note": "Wire frame = createTopicFrameSchema(snapshot, deltas) — daemon pushes these as notifications on conversation/<sessionId> topics; supports 'complete' and 'fragment' wire kinds (kind, wireVersion=3, deliveryKind, logicalFrameId, logicalFrameOrdinal, topic, subscriptionId, frame | fragmentIndex/fragmentCount/logicalBytes/checksum/dataBase64).",
            "fields": {
                "topic": {"type": "string", "note": "conversation/<sessionId>"},
                "subscriptionId": {"type": "string"},
                "fromSeq": {"type": "number", "note": "(fromSeq, toSeq] interval; snapshot fromSeq=0"},
                "toSeq": {"type": "number"},
                "sentAt": {"type": "number (CLI timestamp, for clockOffset)"},
                "payload": {
                    "type": "discriminatedUnion",
                    "by": "kind",
                    "variants": [
                        {"kind": "snapshot", "snapshot": _render_named("conversationSnapshotSchema")},
                        {"kind": "deltas", "deltas": _render_named("conversationDeltaSchema")},
                    ],
                },
                "ttft": {"optional": True, "ref": "localTtftFactsSchema"},
                "ttftRelated": {"type": "array", "optional": True, "max": 16, "ref": "localTtftFactsSchema"},
            },
        }
    }

    # ---- assemble protocol-methods.json ----
    # invert tables (uri -> key)
    inv_v4_methods = {v: k for k, v in v4_methods.items()}
    inv_v4_notifications = {v: k for k, v in v4_notifications.items()}
    inv_host_methods = {v: k for k, v in host_v4_methods.items()}
    inv_host_notifications = {v: k for k, v in host_v4_notifications.items()}

    methods = []
    for uri in v4_union:
        kind = "notification" if uri in inv_v4_notifications else "request"
        key = (
            inv_v4_notifications.get(uri)
            or inv_v4_methods.get(uri)
            or inv_host_notifications.get(uri)
            or inv_host_methods.get(uri)
        )
        # direction heuristics from daemon comments
        direction = DIRECTION.get(uri)
        if not direction:
            if kind == "notification":
                direction = "daemon→gui"
            else:
                direction = "gui→daemon"
        entry: dict[str, Any] = {
            "uri": uri,
            "key": key,
            "kind": kind,
            "direction": direction,
            "in_host_bundle": uri in host_uris,
            "in_server_core": uri in daemon_uris,
        }
        if uri in schemas:
            entry["schema"] = schemas[uri]
        methods.append(entry)

    # v2 storage-prefix entries
    v2_methods = []
    for uri in v2_union:
        v2_methods.append(
            {
                "uri": uri,
                "kind": "storage-namespace",
                "category": v2_category.get(uri),
                "note": "Not an RPC method: v2/* strings are storage path prefixes (storage catalog PREFIX_RULES). v2/sessions, v2/session-bindings, v2/checkpoints are the session store categories.",
                "in_host_bundle": uri in host_uris,
                "in_server_core": uri in daemon_uris,
            }
        )

    # CLI (daemon<->cli stdio NDJSON) protocol methods
    cli = []
    for k, u in sorted(cli_methods.items(), key=lambda kv: kv[1]):
        cli.append(
            {
                "key": k,
                "uri": u,
                "kind": "request",
                "transport": "daemon<->cli stdio NDJSON",
                "in_server_core": u in daemon_uris,
            }
        )
    if not cli_notifications:
        # notifications table URIs lack a v2/v4 prefix (e.g. "startup/pluginsDegraded");
        # extract it with a dedicated scan.
        nm = re.search(
            r"var zcodeProtocolNotifications = \{(.*?)\n\};", daemon, re.S
        )
        if nm:
            cli_notifications = {
                k: v for k, v in re.findall(r"(\w+):\s*\"([^\"]+)\"", nm.group(1))
            }
    for k, u in sorted(cli_notifications.items(), key=lambda kv: kv[1]):
        cli.append(
            {
                "key": k,
                "uri": u,
                "kind": "notification",
                "transport": "daemon<->cli stdio NDJSON",
                "in_server_core": u in daemon_uris,
            }
        )

    report = {
        "v4_count": len(v4_union),
        "v2_count": len(v2_union),
        "event_count": len(events),
    }

    # ---- write outputs ----
    DOCS.mkdir(exist_ok=True)

    (DOCS / "protocol-methods.json").write_text(
        json.dumps(
            {
                "generated_by": "tools/extract-protocol.py",
                "sources": {
                    "host_bundle": str(HOST_INDEX),
                    "server_core": str(SERVER_CORE),
                },
                "counts": report,
                "gui_daemon_v4": methods,
                "v2_storage_namespaces": v2_methods,
                "daemon_cli_stdio_protocol": cli,
                "v4_tables": {
                    "server_core_V4_METHODS": v4_methods,
                    "server_core_V4_NOTIFICATIONS": v4_notifications,
                    "host_bundle_requests": host_v4_methods,
                    "host_bundle_notifications": host_v4_notifications,
                },
            },
            indent=2,
            ensure_ascii=False,
        )
        + "\n"
    )

    (DOCS / "protocol-events.json").write_text(
        json.dumps(
            {
                "generated_by": "tools/extract-protocol.py",
                "count": len(events),
                "host_enum_var": host_evt_var,
                "daemon_enum_var": daemon_evt_var,
                "enum": events,
                "payload_schemas_from_server_core": envelopes,
                "host_payload_union_vars": host_env,
                "cli_notifications": cli_notifications,
            },
            indent=2,
            ensure_ascii=False,
        )
        + "\n"
    )

    # ---- protocol.md ----
    md = build_markdown(
        host_all=host_all,
        daemon=daemon,
        methods=methods,
        v2_methods=v2_methods,
        cli=cli,
        events=events,
        envelopes=envelopes,
        v4_methods=v4_methods,
        v4_notifications=v4_notifications,
        cli_methods=cli_methods,
        cli_notifications=cli_notifications,
        report=report,
    )
    (DOCS / "protocol.md").write_text(md, encoding="utf-8")

    print(json.dumps(report, indent=2))
    print(f"v4 methods: {len(v4_union)}  v2: {len(v2_union)}  events: {len(events)}  cli-protocol: {len(cli)}")
    print(f"host v4 request table keys: {len(host_v4_methods)}  notification keys: {len(host_v4_notifications)}")
    return 0


VERBATIM = []


def verbatim(label: str, text: str, max_lines: int = 40) -> str:
    lines = text.rstrip().splitlines()
    if len(lines) > max_lines:
        lines = lines[:max_lines] + ["  // ..."]
    body = "\n".join(lines)
    return f"{label}:\n\n```js\n{body}\n```\n"


def build_markdown(
    host_all: str,
    daemon: str,
    methods: list[dict],
    v2_methods: list[dict],
    cli: list[dict],
    events: list[str],
    envelopes: dict,
    v4_methods: dict,
    v4_notifications: dict,
    cli_methods: dict,
    cli_notifications: dict,
    report: dict,
) -> str:
    out: list[str] = []
    out.append("# ZCode GUI (host) <-> daemon (Source Server) WebSocket protocol\n")
    out.append(
        f"> Generated by `tools/extract-protocol.py` from the desktop host bundle "
        f"(`~/tmp-zcode-gui/asar-out/out/host/`) and the daemon bundle "
        f"(`~/.zcode/server/releases/3.19.0-linux-x64-60f71efd6a01/runtime/server-core.js`).\n"
    )
    out.append(
        f"- {report['v4_count']} unique `v4/*` RPC methods/notifications (identical sets in host bundle and daemon)\n"
        f"- {report['v2_count']} `v2/*` strings — these are **storage path prefixes**, not RPC methods\n"
        f"- {report['event_count']} session event types (`session.*`, `turn.*`, `message.*`, `part.*`, …)\n"
        f"- {len(cli)} daemon<->CLI (stdio NDJSON) protocol methods/notifications for reference\n"
    )

    # ---------------- transport ----------------
    out.append("\n## 1. Transport\n")
    out.append(
        "### Discovery\n\n"
        "The host locates the daemon (which the app calls the \"Source Server\") via "
        "`$HOME/.zcode/server/run/status.json` (`{pid, port, ...}`, written by `zcode server serve --daemon --json`) "
        "and reads the shared secret from `$HOME/.zcode/server/run/ingress-token`:\n"
    )
    out.append(verbatim(
        "host bundle (index.js, minified)",
        "var wT='\"$HOME/.zcode/server\"',Tg=`${wT}/current.json`,Wz=`${wT}/run/status.json` ...\n"
        "... let d=(await(await this.getBackend(t)).readFile(`${PQe}/run/ingress-token`)).trim();\n"
        '    if(!d)throw new Error("Source Server ingress token is missing");\n'
        "    return{port:a,ingressToken:d,...}",
    ))
    out.append(
        "### Endpoints\n\n"
        "The daemon (Hono + `@hono/node-ws`) exposes:\n\n"
        "| Endpoint | Purpose |\n|---|---|\n"
        "| `GET /api/server-info` | version/protocolVersion/authRequired/capabilities |\n"
        "| `GET /ws` | GUI / web-terminal WebSocket (clientMode `web-remote-replayable`) |\n"
        "| `GET /ws/host` | desktop host WebSocket (clientMode `desktop-continuous`); requires `x-zcode-rpc-host-capability` header issued by `POST /api/rpc-host-capability` |\n"
        "| `POST /api/rpc-host-capability` | issue a one-shot host capability token |\n\n"
        "The desktop host connects to `http://127.0.0.1:<port>/ws/host` (over a TCP channel, possibly "
        "SSH `direct-tcpip` or `proxy-stdio` for remote environments).\n"
    )
    out.append(verbatim(
        "host bundle (index.js) — endpoint resolution",
        'n.pathname=lT(a,"/api/server-info"),r.pathname=lT(c,"/ws"),\n'
        'o.pathname=lT(d,"/api/rpc-host-capability"),s.pathname=lT(l,"/ws/host"),\n'
        '... {infoUrl:n.toString(),wsUrl:r.toString(),hostCapabilityUrl:o.toString(),hostWsUrl:s.toString()}',
    ))

    out.append("\n### Authentication\n\n")
    out.append(
        "The daemon middleware (server-core.js, unminified) accepts the ingress token via **either** an "
        "`Authorization: Bearer <token>` header **or** a `?token=<token>` query parameter, compared with "
        "`timingSafeEqual`. `/api/server-info` remains reachable unauthenticated (returns `authRequired: true`) "
        "so clients can discover the requirement. Non-loopback listeners are rejected outright.\n"
    )
    out.append(verbatim(
        "server-core.js:134086-134139 — auth middleware (verbatim)",
        "const ingressToken = options2.ingressToken?.trim();\n"
        "...\n"
        "  const authorization = context.req.header(\"authorization\");\n"
        "  const bearerToken = authorization?.startsWith(\"Bearer \") ? authorization.slice(\"Bearer \".length).trim() : void 0;\n"
        "  const queryToken = new URL(context.req.url).searchParams.get(\"token\")?.trim();\n"
        "  const candidate = bearerToken || queryToken;\n"
        "  const authenticated = candidate ? (() => {\n"
        "    const expected = Buffer.from(ingressToken);\n"
        "    const received = Buffer.from(candidate);\n"
        "    return expected.length === received.length && timingSafeEqual(expected, received);\n"
        "  })() : false;\n"
        "  ...\n"
        '  if (context.req.path === "/api/server-info") {\n'
        "    return context.json({ version: info.version, protocolVersion: info.protocolVersion, authRequired: true, compatibility: info.compatibility });\n"
        "  }\n"
        '  return context.json({ error: "Ingress authentication required" }, 401);',
    ))
    out.append(
        "The desktop host sends the token as a Bearer header (and additionally authenticates "
        "`/ws/host` with the one-shot capability header `x-zcode-rpc-host-capability` obtained from "
        "`POST /api/rpc-host-capability`):\n"
    )
    out.append(verbatim(
        "host bundle (index.js) — Source Server handshake",
        'async function pT(e){let t=e.ingressToken.trim();\n'
        '  if(!t)throw new Error("Source Server ingress token is required");\n'
        '  let n=dme("http://source-server.invalid"),r={authorization:`Bearer ${t}`},o=await ame(e.createConnection),s;\n'
        "  let a=await xz({url:n.infoUrl,headers:r,...});            // GET /api/server-info\n"
        "  let d=await xz({url:n.hostCapabilityUrl,method:\"POST\",headers:r,...}); // POST /api/rpc-host-capability\n"
        "  let l=qE.safeParse(d.body);                               // {capability}\n"
        "  let u=await cme({url:n.hostWsUrl,headers:{...r,[KE]:l.data.capability},...}); // GET /ws/host\n"
        '  // KE = "x-zcode-rpc-host-capability"',
    ))
    out.append(
        "For browser/remote (" + "`connectServerRemote`" + ") flows the same token may also be appended to the "
        "URL as `?token=...` (`Oz` = `authenticatedUrl`) with `authorization: Bearer <token>` headers on the WebSocket.\n"
    )
    out.append(verbatim(
        "host bundle (index.js) — authenticatedUrl helper",
        "function Oz(e,t){let n=t.token?.trim();\n"
        "  if(!n)return e;\n"
        "  let r=new URL(e);\n"
        '  return r.searchParams.set("token",n),r.toString()\n}',
        max_lines=10,
    ))

    # ---------------- framing ----------------
    out.append("\n## 2. Wire framing on the WebSocket\n\n")
    out.append(
        "**Important correction to the space-delimited hypothesis:** the `/ws` WebSocket does **not** use "
        "space-delimited JSON. It uses the VSCode-style binary channel RPC also used over stdio between the "
        "daemon and CLI (13-byte header framing + a compact tagged serialization, `../rpc/src/protocol.ts` and "
        "`../rpc/src/channelServer.ts` in server-core.js, identical code in the host chunk `chunk-ZDLGWCUS.js`).\n\n"
        "### Binary frame (SocketProtocol)\n\n"
        "```text\n"
        "offset  size  field\n"
        "0       1     type        (1 = Regular; others unused on the wire)\n"
        "1       4     id          uint32 BE\n"
        "5       4     ack         uint32 BE\n"
        "9       4     data length uint32 BE\n"
        "13      len   data        VSBuffer payload\n"
        "```\n\n"
        "### Channel message serialization (inside `data`)\n\n"
        "Each message is a tagged value stream (not JSON):\n\n"
        "```text\n"
        "0x00 Undefined          0x01 String  <vql len><utf8>\n"
        "0x02 Buffer <vql len>   0x03 VSBuffer <vql len>\n"
        "0x04 Array <vql count> items...        0x05 Object <vql len><json>\n"
        "0x06 Int   <vql>       (vql = varint, little-endian 7-bit groups)\n"
        "```\n\n"
        "### Channel protocol (request/response/event)\n\n"
        "Server sends `[200]` (Initialize) on connect. Client requests are `[100, id, channelName, method, arg]`; "
        "responses `[201, id, data]` (PromiseSuccess), `[202, id, {name,message,stack,code,...}]` (PromiseError), "
        "`[203, id, data]` (PromiseErrorObj); event subscriptions `[102, id, channelName, event, arg]` fire "
        "`[204, id, data]`; cancels `[101, id]` / `[103, id]`. Service channels are named per "
        "`ServiceChannels` (e.g. `zcode-agent`, `zcode-session`, `window-controller`, `file`, `terminal`, …).\n"
    )
    out.append(verbatim(
        "chunk-ZDLGWCUS.js (host) — writeProtocolMessage + header size (verbatim)",
        "var S=13,B=class{constructor(e,t,s,r){this.type=e;this.id=t;this.ack=s;this.data=r}\n"
        "  get byteLength(){return S+this.data.byteLength}};\n"
        "function Y(n){let e=p.alloc(S+n.data.byteLength);\n"
        "  return e.writeUInt8(n.type,0),e.writeUInt32BE(n.id,1),e.writeUInt32BE(n.ack,5),\n"
        "  e.writeUInt32BE(n.data.byteLength,9),e.set(n.data,S),e}",
    ))
    out.append(verbatim(
        "server-core.js — ChannelServer.sendResponse / onRawMessage (verbatim)",
        "sendResponse(response2){switch(response2.type){\n"
        "  case 200: this.send([response2.type]); return;\n"
        "  case 201: case 202: case 204: case 205: case 203:\n"
        "    this.send([response2.type,response2.id],response2.data); return;}}\n"
        "onRawMessage(message){let t=new I(e),s=y(t),r=s[0];switch(r){\n"
        "  case 100: this.onPromise({type:r,id:s[1],channelName:s[2],name:s[3],arg:y(t)}); return;\n"
        "  case 102: this.onEventListen({type:r,id:s[1],channelName:s[2],name:s[3],arg:y(t)}); return;\n"
        "  case 101: case 103: this.disposeActiveRequest(s[1]); return;}}",
    ))
    out.append(
        "### Where does space/newline-delimited JSON apply?\n\n"
        "Newline-delimited (`NDJSON`) `{id, method, params}` / `{id, result}` / `{id, error}` JSON **is** used on:\n"
        "- the daemon <-> CLI stdio transport (`ZCodeStdioTransport.send` writes `JSON.stringify(message) + \"\\n\"`), and\n"
        "- the Computer-Use permission broker Unix socket (`PermissionBrokerClient`, first line `{id:0,method:\"authenticate\",params:{}}`).\n\n"
        "It is not the GUI<->daemon WS framing.\n"
    )
    out.append(verbatim(
        "server-core.js — ZCodeProtocolClient (daemon->CLI) message shapes (verbatim)",
        "await this.transport.send({ id: id3, method: method2, params, ...options2?.trace ? { trace: options2.trace } : {} });\n"
        "async notify(method2, params){ await this.transport.send({ method: method2, params }); }\n"
        "async respond(id3, result){ await this.transport.send({ id: id3, result }); }\n"
        "async respondError(id3, error){ await this.transport.send({ id: id3, error }); }\n"
        "// handleMessage: \"result\"+\"id\" -> resolve; \"error\"+\"id\" -> reject(ZCodeProtocolClientError(message, code, data));\n"
        '               "method"+"id" -> requestEmitter (CLI->daemon request); "method" -> notification',
    ))

    # ---------------- v4 layer ----------------
    out.append("\n## 3. The v4 ZCode Protocol layer\n\n")
    out.append(
        "On top of the channel RPC, the agent service (channel `zcode-agent`) exposes the URI-style "
        "`v4/*` methods. `V4_METHODS` are request/response methods; `V4_NOTIFICATIONS` are one-way "
        "notifications (daemon→GUI frames, CLI→daemon facts). Wire protocol version constant: "
        "`V4_WIRE_PROTOCOL_VERSION = 3`.\n"
    )
    out.append(verbatim(
        "server-core.js:26101 — var V4_METHODS = { ... } (verbatim, first entries)",
        "var V4_METHODS = {\n" + json_table_snippet(v4_methods) + "};",
        max_lines=20,
    ))
    out.append(verbatim(
        "server-core.js:26177 — var V4_NOTIFICATIONS = { ... } (verbatim)",
        "var V4_NOTIFICATIONS = {\n" + json_table_snippet(v4_notifications) + "};",
        max_lines=20,
    ))
    out.append(verbatim(
        "host bundle (index.js) — the same tables, minified (Nt = requests, Da = notifications)",
        "Nt={connectionFlow:\"v4/connection/flow\",controllerSubscribe:\"v4/controller/subscribe\",...};\n"
        "Da={offPeakLifecycle:\"v4/offPeak/lifecycle\",conversationFrame:\"v4/conversation/frame\",...};",
        max_lines=8,
    ))
    out.append(
        "### Connection handshake (v4)\n\n"
        "After the channel initializes, the agent service sends a `hello` and expects a `clientHello`:\n"
    )
    out.append(verbatim(
        "server-core.js — createHello (verbatim)",
        "function createHello(context) {\n"
        '  const continuous = context.clientMode === "desktop-continuous";\n'
        "  return {\n"
        '    kind: "hello",\n'
        "    protocolVersion: V4_WIRE_PROTOCOL_VERSION,\n"
        "    connectionId: context.connectionId,\n"
        "    clientMode: context.clientMode,\n"
        "    deliveryProfile: deliveryProfileFor(context.clientMode),\n"
        "    serverTime: Date.now(),\n"
        "    capabilities: {\n"
        '      nativeDialogs: continuous, localTerminal: continuous, binaryFrames: false,\n'
        '      compression: "none", workspaceHookReview: true, independentPlanState: true,\n'
        '      genUiContext: true, workflowRunDeltas: true, pluginDiscovery: true,\n'
        '      historyFirst: true, inputPrediction: isRemoteInputPredictionEnabled(),\n'
        '      residentRowsRange: true\n},\n'
        "    auth: {}\n  };\n}",
        max_lines=30,
    ))
    out.append(verbatim(
        "server-core.js — clientHelloSchema (verbatim)",
        "var clientHelloSchema = z113.object({\n"
        '  kind: z113.literal("clientHello"),\n'
        "  protocolVersion: z113.literal(V4_WIRE_PROTOCOL_VERSION),\n"
        "  clientId: z113.string(),\n"
        '  clientKind: z113.enum(["desktop", "web", "mobileRemote", "mobileApp"]).optional(),\n'
        "  appVersion: z113.string(),\n"
        "  capabilities: z113.object({ workspaceHookReviewUi: ..., workflowRunDeltas: ..., pluginDiscoveryUi: ..., historyFirst: ... }).strict().optional()\n"
        "}).strict();",
        max_lines=16,
    ))

    # ---------------- method table ----------------
    out.append("\n### Method table (v4)\n\n")
    out.append("| key | uri | kind | direction | schema |\n|---|---|---|---|---|\n")
    for m in methods:
        sch = "yes" if "schema" in m else ""
        out.append(
            f"| `{m['key']}` | `{m['uri']}` | {m['kind']} | {m['direction']} | {sch} |\n"
        )

    out.append("\nNotable schemas (best-effort pseudo-schema; full JSON in `protocol-methods.json`):\n\n")
    for uri in (
        "v4/conversation/subscribe",
        "v4/conversation/frame",
        "v4/conversation/rowsRange",
        "v4/usage/stats",
        "v4/attachment/begin",
        "v4/attachment/chunk",
        "v4/controller/subscribe",
    ):
        m = next((x for x in methods if x["uri"] == uri), None)
        if m and "schema" in m:
            out.append(f"#### `{uri}`\n\n```json\n{json.dumps(m['schema'], indent=1, ensure_ascii=False)[:2200]}\n```\n")

    out.append("\n### v2/* strings are storage namespaces, not RPC\n\n")
    out.append(
        "Every `v2/*` string appears only inside the storage catalog "
        "(`PREFIX_RULES` in server-core.js / `jze` in the host bundle) — categories of "
        "on-disk prefixes used for data management (deletion/backup/exports), and as topic/"
        "storage namespace names. There is no `v2/sessions` RPC.\n\n"
        "| uri | category |\n|---|---|\n"
    )
    for v in v2_methods:
        out.append(f"| `{v['uri']}` | {v.get('category') or '-'} |\n")

    # ---------------- events ----------------
    out.append("\n## 4. Session events (CLI -> daemon -> GUI)\n\n")
    out.append(
        "The CLI emits `session/event` notifications (params = envelope below); the daemon validates "
        "them with `zcodeSessionEventSchema` and forwards rendered rows/facts to subscribed GUIs via "
        "`v4/conversation/frame`.\n"
    )
    out.append(verbatim(
        "server-core.js — zcodeEventEnvelopeSchema (verbatim)",
        "var zcodeEventEnvelopeSchema = z85.object({\n"
        "  eventId: nonEmptyString6,\n"
        "  sessionId: nonEmptyString6,\n"
        "  turnId: nonEmptyString6.optional(),\n"
        "  seq: z85.number().int().nonnegative(),\n"
        "  traceId: nonEmptyString6.optional(),\n"
        "  timestamp: timestampMsSchema2,\n"
        "  deliveryKind: zcodeDeliveryKindSchema.optional()\n}).strict();",
        max_lines=14,
    ))
    out.append("Full event enum (" + str(len(events)) + "):\n\n```text\n" + "\n".join(events) + "\n```\n")
    out.append("\nPayload schema per type (from server-core):\n\n| type | payload schema |\n|---|---|\n")
    for ev in events:
        sch = envelopes.get(ev)
        desc = describe_payload(sch)
        out.append(f"| `{ev}` | {desc} |\n")

    # ---------------- CLI table ----------------
    out.append("\n## 5. Reference: daemon<->CLI stdio NDJSON protocol methods\n\n")
    out.append("| key | uri | kind |\n|---|---|---|\n")
    for c in cli:
        out.append(f"| `{c['key']}` | `{c['uri']}` | {c['kind']} |\n")

    out.append("\n## 6. Flow-control / misc\n\n")
    out.append(
        "- Frame size limit `maxFrameBytes = 1 MiB`; logical frames reassemble up to 16 MiB from "
        "≤1024 fragments; attachment chunks ≤ 512 KiB decoded, uploads ≤ 20 MiB.\n"
        "- Connection flow control: `{__zcodeRpcControl:\"connection-flow-v1\", state:\"saturated\"|\"drained\"}` "
        "messages over MessagePortProtocol, and `v4/connection/flow` requests (`{connectionId, state}`) over the agent channel.\n"
        "- Topics: `conversation/<sessionId>`, `sessions-index/<workspaceId>`, `workspace-config/...`, "
        "`controller/workspaces`, `controller/tasks-index`.\n"
    )
    return "".join(out)


def json_table_snippet(table: dict[str, str], limit: int = 14) -> str:
    lines = [f'  {k}: "{v}",' for k, v in list(table.items())[:limit]]
    if len(table) > limit:
        lines.append(f"  // ... {len(table) - limit} more")
    return "\n".join(lines) + "\n"


def describe_payload(sch: Any) -> str:
    if not sch:
        return "-"
    if isinstance(sch, dict):
        t = sch.get("type", "")
        if "payload" in sch and isinstance(sch["payload"], dict):
            inner = describe_payload(sch["payload"])
            return f"envelope: {inner}"
        if t.startswith("object"):
            fields = sch.get("fields", {})
            if not fields:
                return "object (empty / passthrough)"
            parts = []
            for k, v in list(fields.items())[:8]:
                vt = v.get("type", "?") if isinstance(v, dict) else str(v)
                opt = "+" if isinstance(v, dict) and v.get("optional") else ""
                parts.append(f"{k}{opt}:{vt}")
            more = f" (+{len(fields)-8} more)" if len(fields) > 8 else ""
            return "object{" + ", ".join(parts) + more + "}"
        if t in ("enum",):
            return "enum(" + ", ".join(map(str, sch.get("values", []))) + ")"
        if t in ("discriminatedUnion", "union"):
            return t + "[" + str(len(sch.get("variants", []))) + " variants]"
        if t == "literal":
            return f"literal({sch.get('value')})"
        return t
    return str(sch)[:80]


if __name__ == "__main__":
    sys.exit(main())
