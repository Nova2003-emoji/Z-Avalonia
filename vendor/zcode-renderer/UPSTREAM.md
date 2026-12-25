# ZCode renderer build source (vendored)

- Upstream: <https://github.com/zai-org/ZCode>
- Commit: `a4b4445141eb7d3b3e99eada9292775383bfc44e` (ZCode v4.0.0)
- License: Apache-2.0 — see `LICENSE`, `NOTICE.md`, `THIRD-PARTY-NOTICES.md`

## Contents

- `packages/*` source (upstream `node_modules/`, `out/`, `dist/`, `test/`, `tests/`,
  `docs/` and `.e2e-*` removed)
- Root build inputs: `package.json`, `pnpm-lock.yaml`, `pnpm-workspace.yaml`,
  `.npmrc`, `tsconfig.base.json`, `.env.*`
- `scripts/`, `config/`, `patches/`, `public/`, `third-party/`

This is the source needed to rebuild the desktop renderer. It is not the full
upstream monorepo: `apps/` and upstream test/documentation trees are omitted.

## Local modifications (marked for Apache-2.0 §4(b))

- `pnpm-workspace.yaml` only lists `packages/*`; the unvendored `apps/*` entries are removed.
- `supportedArchitectures` is limited to the current platform to avoid downloading
  macOS/Linux binaries on every install.
- Two unused `patchedDependencies` entries (`@ai-sdk/openai-compatible@2.0.60`,
  `@ai-sdk/anthropic@3.0.81`) were removed from `package.json` because only the
  unvendored CLI apps used them.
- `pnpm-lock.yaml` was regenerated for the reduced workspace.
- `.npmrc` registry points at `https://registry.npmmirror.com` for the LAN/China
  development environment. CI and non-China machines override it with
  `--registry=https://registry.npmjs.org`.
- Removed feedback/ticket UI (`packages/ui/src/feedback/`), including the feedback
  host, help/quick-pick/task-menu entries, and feedback buttons in error panels.
- Removed community and product-docs entry points from the help menus and quick pick.
- Removed the conversation-share header trigger, the settings share-management page
  and navigation item, and the root "open task from settings" wiring.
  The `conversation-share-interaction` popover internals remain rendered from
  `SessionPane` but are unreachable without a trigger; removing them is a separate
  refactor.

The renderer source is otherwise upstream at this commit. `zcode-gui-rs/src-tauri/
build.rs` / `renderer_patch.js` are retained as a fallback for installs that still
use the official `app.asar`; they are no-ops on the source-built renderer.

## Build

Requires Node >= 24 and pnpm 10.33.2.

```bash
pnpm install --frozen-lockfile --ignore-scripts --filter "@zcode/desktop..."
cd packages/desktop
pnpm exec vite build
# output: packages/desktop/out/renderer
```

If the system Node is older than 24, use the Node runtime bundled with ZCode:

```bash
ELECTRON_RUN_AS_NODE=1 "/path/to/ZCode" ../../node_modules/vite/bin/vite.js build
```

Copy the result (without `.map` files) to `zcode-gui-rs/shell/renderer-copy` so the
Tauri build embeds it instead of extracting the official `app.asar`.

Registry: the vendored `.npmrc` defaults to `https://registry.npmmirror.com` for
this LAN/China environment. On machines where npmjs is faster (CI, overseas), override
the project config with a CLI flag:

```bash
pnpm install --registry=https://registry.npmjs.org \
  --frozen-lockfile --ignore-scripts --filter "@zcode/desktop..."
```

Do not commit `node_modules/` or `packages/desktop/out/`.
