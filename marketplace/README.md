# Z-Avalonia Plugin Marketplace Skeleton

The official Z-Avalonia community plugin marketplace is hosted at:
**`https://github.com/Nova2003-emoji/Z-Avalonia-Plugins`** (pre-configured as a default marketplace source `Nova2003-emoji/Z-Avalonia-Plugins` in ZCode Avalonia).

This directory provides a local `marketplace.json` template for distributing standalone **Skills**, **MCP servers**, **Subagents**, **Hooks**, and **Commands** compatible with ZCode CLI and ZCode Avalonia.

## Directory Layout

```text
marketplace/
├── marketplace.json
└── plugins/
    ├── example-skill-pack/
    │   ├── .zcode-plugin/plugin.json
    │   └── skills/<skill-name>/SKILL.md
    ├── example-mcp-bridge/
    │   ├── .zcode-plugin/plugin.json
    │   └── .mcp.json
    └── example-subagent-hooks/
        ├── .zcode-plugin/plugin.json
        ├── agents/<agent-name>.md
        └── hooks/hooks.json
```

## Using a Custom Marketplace in ZCode Avalonia

1. Open **扩展中心 (Extensions Center)** → **浏览插件市场 (Browse Marketplace)**.
2. In **市场来源 (Marketplace Sources)**, enter either:
   - A local directory path containing `marketplace.json` (or `.claude-plugin/marketplace.json`), or
   - A public HTTPS URL serving `marketplace.json`.
3. Click **添加市场 (Add Marketplace)** and install plugins from the unified 2-column catalog.

## Compatibility Notes

- **Supported in ZCode Avalonia**: `skill`, `mcp`, `agent` (Subagents), `hook`, and `command` components, plus first-party Z-Avalonia native client extensions.
- **Not rendered in ZCode Avalonia**: Electron / `<webview>` UI pages. Plugins declaring Webview UI pages can still be inspected and used for their Skills / MCP / Hooks / Agent capabilities, with an explicit compatibility notice shown in the UI.
- **Security**: Never commit private hostnames, IP addresses, usernames, API keys, or secrets into `marketplace.json` or plugin manifests.
