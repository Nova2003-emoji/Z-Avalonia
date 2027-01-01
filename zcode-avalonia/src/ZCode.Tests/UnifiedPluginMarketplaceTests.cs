using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.ClientPlugins;
using ZCode.ViewModels.Settings;

namespace ZCode.Tests;

public sealed class UnifiedPluginMarketplaceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _storePath;
    private readonly string _secretsPath;

    public UnifiedPluginMarketplaceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "zcode-marketplace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _storePath = Path.Combine(_tempDir, "avalonia-plugins.json");
        _secretsPath = Path.Combine(_tempDir, "avalonia-plugins.secrets.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { /* temp cleanup best-effort */ }
    }

    // ── 1. Official CDN HTTP client (ResponseHeadersRead, byte caps, zero auth headers) ────

    [Fact]
    public async Task OfficialCatalogClient_fetches_catalog_without_auth_headers_and_maps_webview_ui()
    {
        HttpRequestMessage? captured = null;
        const string json = """
        {
          "name": "zcode-plugins-official",
          "description": "Official ZCode Marketplace",
          "plugins": [
            {
              "name": "pdf",
              "displayName": "PDF Assistant",
              "description": "Generate PDF reports",
              "version": "1.2.0",
              "category": "documents",
              "author": { "name": "ZCode Team" },
              "tags": ["pdf", "report"],
              "componentTypes": ["skill", "mcp"]
            },
            {
              "name": "visualize",
              "displayName": "Interactive Canvas",
              "description": "Webview canvas with MCP tools",
              "version": "0.9.0",
              "category": "ui",
              "componentTypes": ["mcp", "ui"],
              "uiPages": [{ "id": "canvas", "title": "Canvas" }]
            }
          ]
        }
        """;

        using var handler = new StubHttpHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });
        using var http = new HttpClient(handler);
        using var client = new HttpOfficialMarketplaceCatalogClient(http);

        var result = await client.FetchAsync(OfficialMarketplaceConstants.ZcodeOfficialCdnUrl);

        Assert.True(result.Succeeded);
        Assert.Equal("zcode-plugins-official", result.MarketplaceId);
        Assert.Equal(2, result.Plugins.Length);
        Assert.NotNull(captured);
        Assert.Null(captured!.Headers.Authorization);
        Assert.False(captured.Headers.Contains("Cookie"));

        var pdf = Assert.Single(result.Plugins, p => p.Name == "pdf");
        Assert.Equal("pdf@zcode-plugins-official", pdf.ResolvedId);
        Assert.Equal("ZCode Team", pdf.Author);
        Assert.False(PluginCompatibilityHelper.HasUnsupportedWebviewUi(pdf));

        var viz = Assert.Single(result.Plugins, p => p.Name == "visualize");
        Assert.True(PluginCompatibilityHelper.HasUnsupportedWebviewUi(viz));
    }

    [Fact]
    public async Task OfficialCatalogClient_rejects_oversized_declared_and_streamed_bodies()
    {
        // 1. Oversized declared Content-Length.
        using (var declaredHandler = new StubHttpHandler(_ =>
        {
            var body = new string('x', 4096);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }))
        using (var http = new HttpClient(declaredHandler))
        using (var client = new HttpOfficialMarketplaceCatalogClient(http, maxBytes: 1024))
        {
            var result = await client.FetchAsync("https://cdn-zcode.z.ai/zcode/official-plugin/marketplace.json");
            Assert.False(result.Succeeded);
            Assert.Contains("安全上限", result.ErrorMessage);
        }

        // 2. Oversized streamed body without Content-Length header.
        using (var streamedHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new PushStreamContent(new byte[3000]),
        }))
        using (var http = new HttpClient(streamedHandler))
        using (var client = new HttpOfficialMarketplaceCatalogClient(http, maxBytes: 1024))
        {
            var result = await client.FetchAsync("https://cdn-zcode.z.ai/zcode/official-plugin/marketplace.json");
            Assert.False(result.Succeeded);
            Assert.Contains("安全上限", result.ErrorMessage);
        }
    }

    [Fact]
    public async Task OfficialCatalogClient_validates_uri_and_handles_offline_failures_gracefully()
    {
        Assert.False(HttpOfficialMarketplaceCatalogClient.TryValidateCatalogUri("http://evil.example/marketplace.json", out _));
        Assert.True(HttpOfficialMarketplaceCatalogClient.TryValidateCatalogUri("http://127.0.0.1:8080/marketplace.json", out _));
        Assert.True(HttpOfficialMarketplaceCatalogClient.TryValidateCatalogUri(OfficialMarketplaceConstants.ZcodeOfficialCdnUrl, out _));

        using var failingHandler = new StubHttpHandler(_ => throw new HttpRequestException("offline"));
        using var http = new HttpClient(failingHandler);
        using var client = new HttpOfficialMarketplaceCatalogClient(http);

        var res = await client.FetchAsync();
        Assert.False(res.Succeeded);
        Assert.Empty(res.Plugins);
        Assert.Contains("offline", res.ErrorMessage);
    }

    // ── 2. Auto-sync official CDN & silent tolerance of Claude GitHub failures ────────────

    [Fact]
    public async Task Marketplace_auto_syncs_official_cdn_with_cooldown_and_silently_tolerates_claude_failures()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var reg = new ClientPluginRegistry(_storePath, _secretsPath);

        var plugins = new StubPluginsService
        {
            Overview = new PluginsOverviewResult
            {
                Marketplaces =
                [
                    new PluginMarketplaceDto
                    {
                        Id = OfficialMarketplaceConstants.ZcodeOfficialId,
                        Name = OfficialMarketplaceConstants.ZcodeOfficialId,
                        IsOfficial = true,
                        PluginCount = 1,
                    },
                    new PluginMarketplaceDto
                    {
                        Id = OfficialMarketplaceConstants.ClaudeOfficialId,
                        Name = OfficialMarketplaceConstants.ClaudeOfficialId,
                        IsOfficial = true,
                        RefreshFailure = new PluginMarketplaceRefreshFailureDto
                        {
                            Code = "rate_limited",
                            Message = "GitHub API rate limit exceeded for claude-plugins-official",
                        },
                    },
                ],
                Diagnostics =
                [
                    new PluginDiagnosticDto
                    {
                        Code = "marketplace_refresh_failed",
                        PluginId = OfficialMarketplaceConstants.ClaudeOfficialId,
                        Message = "Failed to fetch anthropics/claude-plugins-official from GitHub",
                    },
                ],
                Capability = new PluginsCapabilityDto { Supported = true },
            },
            ThrowOnUpdateMarketplace = id =>
                string.Equals(id, OfficialMarketplaceConstants.ClaudeOfficialId, StringComparison.OrdinalIgnoreCase)
                    ? new InvalidOperationException("GitHub rate limited claude-plugins-official")
                    : null,
        };

        var zcodeCdnCalls = 0;
        var zAvaloniaCatalogCalls = 0;
        var cdnClient = new StubCatalogClient(url =>
        {
            if (string.Equals(url, OfficialMarketplaceConstants.ZAvaloniaPluginsCatalogUrl, StringComparison.OrdinalIgnoreCase))
            {
                zAvaloniaCatalogCalls++;
                return new OfficialMarketplaceCatalogResult(
                    Succeeded: true,
                    MarketplaceId: OfficialMarketplaceConstants.ZAvaloniaPluginsId,
                    MarketplaceName: OfficialMarketplaceConstants.ZAvaloniaPluginsId,
                    Description: "Z-Avalonia Plugins",
                    Plugins:
                    [
                        new PluginStoreEntryDto
                        {
                            Id = "z-avalonia-dev-kit@z-avalonia-plugins",
                            Name = "z-avalonia-dev-kit",
                            Marketplace = OfficialMarketplaceConstants.ZAvaloniaPluginsId,
                            DisplayName = "Z-Avalonia 开发助手套件",
                            Description = "NativeAOT 与 Avalonia 规范套件",
                            Version = "0.1.0",
                            Tags = ["avalonia", "nativeaot"],
                            ComponentTypes = ["skill", "command", "agent"],
                        },
                    ],
                    ErrorMessage: null);
            }

            zcodeCdnCalls++;
            return new OfficialMarketplaceCatalogResult(
                Succeeded: true,
                MarketplaceId: OfficialMarketplaceConstants.ZcodeOfficialId,
                MarketplaceName: OfficialMarketplaceConstants.ZcodeOfficialId,
                Description: "Official ZCode Marketplace",
                Plugins:
                [
                    new PluginStoreEntryDto
                    {
                        Id = "pdf@zcode-plugins-official",
                        Name = "pdf",
                        Marketplace = OfficialMarketplaceConstants.ZcodeOfficialId,
                        DisplayName = "PDF 工具",
                        Description = "从官方 CDN 同步的 PDF 插件",
                        Version = "1.0.0",
                        Tags = ["documents", "pdf"],
                        ComponentTypes = ["skill"],
                    },
                ],
                ErrorMessage: null);
        });

        using var vm = new PluginsViewModel(
            plugins: plugins,
            clientPlugins: reg,
            officialCatalogClient: cdnClient,
            utcNow: () => now);

        await vm.LoadAsync();

        // Both default remote catalogs synced cleanly; default Z-Avalonia-Plugins source was auto-registered;
        // Claude GitHub diagnostic was silently ignored!
        Assert.Equal(1, zcodeCdnCalls);
        Assert.Equal(1, zAvaloniaCatalogCalls);
        Assert.Contains(OfficialMarketplaceConstants.ZAvaloniaPluginsRepoSource, plugins.AddedMarketplaces);
        Assert.Contains(OfficialMarketplaceConstants.ZcodeOfficialId, plugins.UpdatedMarketplaces);
        Assert.DoesNotContain("诊断", vm.StatusText);
        Assert.Contains(vm.FilteredMarketplaceItems, i => i.Id == "pdf@zcode-plugins-official");
        Assert.Contains(vm.FilteredMarketplaceItems, i => i.Id == "z-avalonia-dev-kit@z-avalonia-plugins");

        // Claude marketplace row marks silent offline notice cleanly without crashing.
        var claudeMarket = Assert.Single(vm.Marketplaces, m => m.Id == OfficialMarketplaceConstants.ClaudeOfficialId);
        Assert.True(claudeMarket.HasSilentOfflineNotice);

        // Immediate re-sync inside 10-minute cooldown is throttled.
        await vm.SyncOfficialMarketplaceAsync(force: false);
        Assert.Equal(1, zcodeCdnCalls);
        Assert.Equal(1, zAvaloniaCatalogCalls);

        // After cooldown elapses, re-entering / syncing runs again.
        now = now.AddMinutes(11);
        await vm.SyncOfficialMarketplaceAsync(force: false);
        Assert.Equal(2, zcodeCdnCalls);
        Assert.Equal(2, zAvaloniaCatalogCalls);

        // Manually updating claude-plugins-official when GitHub fails is silently tolerated.
        vm.SelectedMarketplace = claudeMarket;
        await vm.UpdateMarketplaceCommand.ExecuteAsync(null);
        Assert.DoesNotContain("插件操作失败", vm.StatusText);
    }

    // ── 3. Group filters & live multi-field search ────────────────────────────────────────

    [Fact]
    public async Task Marketplace_group_filters_and_live_search_cover_all_five_groups()
    {
        var reg = new ClientPluginRegistry(_storePath, _secretsPath);
        var plugins = new StubPluginsService
        {
            Overview = new PluginsOverviewResult
            {
                AvailablePlugins =
                [
                    new PluginStoreEntryDto
                    {
                        Id = "spreadsheets@zcode-plugins-official",
                        Name = "spreadsheets",
                        Marketplace = OfficialMarketplaceConstants.ZcodeOfficialId,
                        DisplayName = "电子表格",
                        Description = "Excel 与 CSV 自动化分析",
                        Category = "office",
                        Tags = ["excel", "csv"],
                        ComponentTypes = ["skill"],
                    },
                    new PluginStoreEntryDto
                    {
                        Id = "code-review@claude-plugins-official",
                        Name = "code-review",
                        Marketplace = OfficialMarketplaceConstants.ClaudeOfficialId,
                        DisplayName = "Code Review",
                        Description = "Automated pull request reviewer",
                        Category = "dev",
                        Tags = ["git", "pr"],
                        ComponentTypes = ["agent", "command"],
                    },
                ],
                RestorableBuiltins =
                [
                    new PluginStoreEntryDto
                    {
                        Id = "zcode-guide@zcode-plugins-official",
                        Name = "zcode-guide",
                        Marketplace = OfficialMarketplaceConstants.ZcodeOfficialId,
                        DisplayName = "ZCode 指南",
                        Description = "内置使用指南插件",
                    },
                ],
                Capability = new PluginsCapabilityDto { Supported = true },
            },
        };

        using var vm = new PluginsViewModel(plugins: plugins, clientPlugins: reg);
        await vm.LoadAsync();

        // Counts: 4 native + 1 zcode-official + 1 claude-official + 1 restorable = 7 total.
        Assert.Equal(7, vm.AllMarketplaceCount);
        Assert.Equal(4, vm.NativeMarketplaceCount);
        Assert.Equal(2, vm.ZcodeOfficialMarketplaceCount); // spreadsheets + zcode-guide
        Assert.Equal(1, vm.ClaudeOfficialMarketplaceCount);
        Assert.Equal(1, vm.RestorableBuiltinsCount);

        vm.SelectMarketplaceGroupCommand.Execute(PluginMarketplaceGroups.Native);
        Assert.Equal(4, vm.FilteredMarketplaceItems.Count);
        Assert.All(vm.FilteredMarketplaceItems, i => Assert.True(i.IsClientPlugin));

        vm.SelectMarketplaceGroupCommand.Execute(PluginMarketplaceGroups.ZcodeOfficial);
        Assert.Equal(2, vm.FilteredMarketplaceItems.Count);
        Assert.All(vm.FilteredMarketplaceItems, i => Assert.Equal(OfficialMarketplaceConstants.ZcodeOfficialId, i.Marketplace));

        vm.SelectMarketplaceGroupCommand.Execute(PluginMarketplaceGroups.ClaudeOfficial);
        Assert.Single(vm.FilteredMarketplaceItems);
        Assert.Equal("code-review@claude-plugins-official", vm.FilteredMarketplaceItems[0].Id);

        vm.SelectMarketplaceGroupCommand.Execute(PluginMarketplaceGroups.Restorable);
        Assert.Single(vm.FilteredMarketplaceItems);
        Assert.True(vm.FilteredMarketplaceItems[0].IsRestorableBuiltin);

        // Live search across tags, ID, description, and source/marketplace.
        vm.SelectMarketplaceGroupCommand.Execute(PluginMarketplaceGroups.All);
        vm.MarketplaceSearchQuery = "excel";
        Assert.Single(vm.FilteredMarketplaceItems);
        Assert.Equal("spreadsheets@zcode-plugins-official", vm.FilteredMarketplaceItems[0].Id);

        vm.MarketplaceSearchQuery = "claude-plugins-official";
        Assert.Single(vm.FilteredMarketplaceItems);
        Assert.Equal("code-review@claude-plugins-official", vm.FilteredMarketplaceItems[0].Id);

        vm.MarketplaceSearchQuery = "zcode.client.autonomous-decision";
        Assert.Single(vm.FilteredMarketplaceItems);
        Assert.Equal(ClientPluginIds.AutonomousDecision, vm.FilteredMarketplaceItems[0].Id);
    }

    // ── 4. plugins/describe detail panel & honest Webview UI compatibility notice ─────────

    [Fact]
    public async Task Detail_panel_calls_plugins_describe_and_surfaces_honest_webview_notice()
    {
        var reg = new ClientPluginRegistry(_storePath, _secretsPath);
        var describeJson = """
        {
          "metadata": {
            "author": "ZCode Official",
            "homepage": "https://example.org/browser-use",
            "version": "2.1.0"
          },
          "components": [
            {
              "kind": "skill",
              "items": [{ "name": "web-browse", "description": "Browse web pages safely" }]
            },
            {
              "kind": "mcp",
              "items": [{ "name": "browser-mcp", "description": "Headless browser MCP server" }]
            },
            {
              "kind": "hook",
              "items": [{ "name": "PreToolUse", "description": "Audit browser URLs" }]
            },
            {
              "kind": "ui",
              "items": [{ "name": "live-viewport", "description": "Embedded Chromium webview pane" }]
            }
          ]
        }
        """;
        var describeResult = JsonSerializer.Deserialize(describeJson, ZCodeJson.Info<PluginsDescribeResult>())!;

        var plugins = new StubPluginsService
        {
            Overview = new PluginsOverviewResult
            {
                AvailablePlugins =
                [
                    new PluginStoreEntryDto
                    {
                        Id = "browser-use@zcode-plugins-official",
                        Name = "browser-use",
                        Marketplace = OfficialMarketplaceConstants.ZcodeOfficialId,
                        DisplayName = "浏览器操作",
                        Description = "自动化浏览器访问与抓取",
                        ComponentTypes = ["skill", "mcp", "hook", "ui"],
                    },
                ],
                Capability = new PluginsCapabilityDto { Supported = true },
            },
            DescribeHandler = (_, _) => describeResult,
        };

        using var vm = new PluginsViewModel(plugins: plugins, clientPlugins: reg);
        await vm.LoadAsync();

        var browserCard = vm.FilteredMarketplaceItems.Single(i => i.Name == "browser-use");
        Assert.True(browserCard.HasUnsupportedWebviewUi);

        await vm.OpenPluginDetailCommand.ExecuteAsync(browserCard);

        Assert.True(vm.IsDetailPanelOpen);
        Assert.False(vm.IsDetailLoading);
        Assert.NotNull(vm.SelectedDetail);
        Assert.Equal(("browser-use", OfficialMarketplaceConstants.ZcodeOfficialId), plugins.LastDescribe);
        Assert.Equal("ZCode Official", vm.SelectedDetail!.Author);
        Assert.Equal("https://example.org/browser-use", vm.SelectedDetail.Homepage);
        Assert.Equal("2.1.0", vm.SelectedDetail.Version);
        Assert.True(vm.SelectedDetail.HasUnsupportedWebviewUi);
        Assert.Contains("Skills / MCP / Hooks / Agent", vm.SelectedDetail.WebviewCompatibilityNotice);
        Assert.Contains("<webview>", vm.SelectedDetail.WebviewCompatibilityNotice);
        Assert.Equal(4, vm.SelectedDetail.Components.Count);
        Assert.Contains(vm.SelectedDetail.Components, g => g.Kind == "skill");
        Assert.Contains(vm.SelectedDetail.Components, g => g.Kind == "mcp");
        Assert.Contains(vm.SelectedDetail.Components, g => g.Kind == "hook");
        Assert.Contains(vm.SelectedDetail.Components, g => g.Kind == "ui" && g.IsUnsupportedUiGroup);

        // Native client plugin detail does NOT call plugins/describe and has no Webview warning.
        var nativeCard = vm.FilteredMarketplaceItems.Single(i => i.Id == ClientPluginIds.SystemMonitor);
        var describeCallsBefore = plugins.DescribeCallCount;
        await vm.OpenPluginDetailCommand.ExecuteAsync(nativeCard);
        Assert.Equal(describeCallsBefore, plugins.DescribeCallCount);
        Assert.False(vm.SelectedDetail!.HasUnsupportedWebviewUi);
        Assert.Single(vm.SelectedDetail.Components);
    }

    // ── 5. restorableBuiltins one-click restore ───────────────────────────────────────────

    [Fact]
    public async Task Restorable_builtin_one_click_restore_calls_rpc_and_reloads()
    {
        var restored = false;
        var plugins = new StubPluginsService
        {
            OverviewProvider = () => new PluginsOverviewResult
            {
                RestorableBuiltins = restored
                    ? []
                    :
                    [
                        new PluginStoreEntryDto
                        {
                            Id = "pdf@zcode-plugins-official",
                            Name = "pdf",
                            Marketplace = OfficialMarketplaceConstants.ZcodeOfficialId,
                            DisplayName = "PDF 工具",
                            Description = "内置 PDF 生成工具",
                        },
                    ],
                Capability = new PluginsCapabilityDto { Supported = true },
            },
            OnRestoreBuiltin = id =>
            {
                if (id == "pdf@zcode-plugins-official") restored = true;
            },
        };

        using var vm = new PluginsViewModel(plugins: plugins);
        await vm.LoadAsync();

        vm.SelectMarketplaceGroupCommand.Execute(PluginMarketplaceGroups.Restorable);
        var builtin = Assert.Single(vm.FilteredMarketplaceItems);
        Assert.True(builtin.CanRestore);

        await vm.RestoreBuiltinEntryCommand.ExecuteAsync(builtin);

        Assert.Equal("pdf@zcode-plugins-official", plugins.LastRestoredBuiltinId);
        Assert.Empty(vm.RestorableBuiltins);
        Assert.Empty(vm.FilteredMarketplaceItems);
        Assert.Contains("恢复", vm.StatusText);
    }

    // ── 6. Worktree marketplace/marketplace.json skeleton validation ──────────────────────

    [Fact]
    public void Marketplace_skeleton_json_is_valid_aot_schema_and_sanitized()
    {
        var dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        while (!string.IsNullOrEmpty(dir))
        {
            var candidate = Path.Combine(dir, "marketplace", "marketplace.json");
            if (File.Exists(candidate))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(repoRoot);
        var jsonPath = Path.Combine(repoRoot!, "marketplace", "marketplace.json");
        var raw = File.ReadAllText(jsonPath);

        var catalog = ZCodeJson.Deserialize<OfficialMarketplaceCatalogDto>(raw);
        Assert.NotNull(catalog);
        Assert.False(string.IsNullOrWhiteSpace(catalog!.Name));
        Assert.True(catalog.Plugins.Length >= 3);
        Assert.Contains(catalog.Plugins, p => p.ComponentTypes?.Contains("skill") == true);
        Assert.Contains(catalog.Plugins, p => p.ComponentTypes?.Contains("mcp") == true);
        Assert.Contains(catalog.Plugins, p => p.ComponentTypes?.Contains("agent") == true);
        Assert.Contains(catalog.Plugins, p => p.ComponentTypes?.Contains("hook") == true);

        // No private IPs or secrets.
        Assert.DoesNotContain("192.168.", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("10.0.", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-", raw, StringComparison.Ordinal);
    }

    // ── 7. Default Z-Avalonia-Plugins marketplace source lifecycle ────────────────────────

    [Fact]
    public async Task Default_z_avalonia_plugins_source_filters_auto_registers_on_install_and_respects_user_removal()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var reg = new ClientPluginRegistry(_storePath, _secretsPath);
        var registered = false;

        var plugins = new StubPluginsService
        {
            OverviewProvider = () => new PluginsOverviewResult
            {
                Marketplaces = registered
                    ?
                    [
                        new PluginMarketplaceDto
                        {
                            Id = OfficialMarketplaceConstants.ZAvaloniaPluginsId,
                            Name = OfficialMarketplaceConstants.ZAvaloniaPluginsId,
                            PluginCount = 1,
                        },
                    ]
                    : [],
                Capability = new PluginsCapabilityDto { Supported = true },
            },
            ThrowOnAddMarketplace = _ => !registered ? new InvalidOperationException("offline at boot") : null,
        };

        var cdnClient = new StubCatalogClient(url =>
        {
            if (string.Equals(url, OfficialMarketplaceConstants.ZAvaloniaPluginsCatalogUrl, StringComparison.OrdinalIgnoreCase))
            {
                return new OfficialMarketplaceCatalogResult(
                    Succeeded: true,
                    MarketplaceId: OfficialMarketplaceConstants.ZAvaloniaPluginsId,
                    MarketplaceName: OfficialMarketplaceConstants.ZAvaloniaPluginsId,
                    Description: "Z-Avalonia Plugins",
                    Plugins:
                    [
                        new PluginStoreEntryDto
                        {
                            Id = "workspace-notes-mcp@z-avalonia-plugins",
                            Name = "workspace-notes-mcp",
                            Marketplace = OfficialMarketplaceConstants.ZAvaloniaPluginsId,
                            DisplayName = "项目便签 MCP",
                            Description = "零依赖本地项目待办 MCP",
                            Version = "0.1.0",
                            ComponentTypes = ["mcp", "skill", "command"],
                        },
                    ],
                    ErrorMessage: null);
            }
            return new OfficialMarketplaceCatalogResult(
                Succeeded: false,
                MarketplaceId: OfficialMarketplaceConstants.ZcodeOfficialId,
                MarketplaceName: OfficialMarketplaceConstants.ZcodeOfficialId,
                Description: null,
                Plugins: [],
                ErrorMessage: "offline");
        });

        using var vm = new PluginsViewModel(
            plugins: plugins,
            clientPlugins: reg,
            officialCatalogClient: cdnClient,
            utcNow: () => now);

        await vm.LoadAsync();

        // Even when boot AddMarketplace failed offline, direct catalog card renders under Z-Avalonia 插件库.
        vm.SelectMarketplaceGroup(PluginMarketplaceGroups.ZAvaloniaCommunity);
        var card = Assert.Single(vm.FilteredMarketplaceItems);
        Assert.Equal("workspace-notes-mcp@z-avalonia-plugins", card.Id);
        Assert.Equal("Z-Avalonia 插件库", card.SourceBadgeLabel);
        Assert.Equal(1, vm.ZAvaloniaCommunityMarketplaceCount);

        // Network comes back: clicking Install auto-registers Nova2003-emoji/Z-Avalonia-Plugins first.
        plugins.ThrowOnAddMarketplace = null;
        plugins.OnAddMarketplace = src =>
        {
            if (string.Equals(src, OfficialMarketplaceConstants.ZAvaloniaPluginsRepoSource, StringComparison.Ordinal))
                registered = true;
        };
        await vm.InstallEntryCommand.ExecuteAsync(card);
        Assert.Equal(2, plugins.AddedMarketplaces.Count(s => s == OfficialMarketplaceConstants.ZAvaloniaPluginsRepoSource));
        Assert.Equal(("workspace-notes-mcp", OfficialMarketplaceConstants.ZAvaloniaPluginsId), plugins.LastInstall);

        // Removing the marketplace suppresses auto-re-adding during the same session.
        registered = false;
        vm.SelectedMarketplace = Assert.Single(vm.Marketplaces, m => m.Id == OfficialMarketplaceConstants.ZAvaloniaPluginsId);
        await vm.RemoveMarketplaceCommand.ExecuteAsync(null);
        Assert.Equal(0, vm.ZAvaloniaCommunityMarketplaceCount);

        now = now.AddMinutes(15);
        await vm.SyncOfficialMarketplaceAsync(force: true);
        Assert.Equal(2, plugins.AddedMarketplaces.Count(s => s == OfficialMarketplaceConstants.ZAvaloniaPluginsRepoSource));
    }

    // ── 8. Cross-repo Z-Avalonia-Plugins catalog parsing (including browser-harness-mcp) ──

    [Fact]
    public async Task OfficialCatalogClient_ParsesBrowserHarnessMcp_AndResolvesDisplayCatalog()
    {
        const string json = """
            {
              "name": "z-avalonia-plugins",
              "description": "Community and companion plugin marketplace for ZCode Avalonia and ZCode CLI.",
              "plugins": [
                {
                  "name": "browser-harness-mcp",
                  "version": "0.1.0",
                  "displayName": "Browser Harness MCP",
                  "description": "Zero-dependency swappable-engine headless browser MCP server (CDP or static HTTP).",
                  "category": "development",
                  "author": { "name": "Nova2003-emoji" },
                  "tags": ["browser", "cdp", "mcp", "headless", "testing"],
                  "componentTypes": ["mcp", "skill", "command"],
                  "source": "./plugins/browser-harness-mcp",
                  "listing": {
                    "displayName": "Browser Harness MCP",
                    "category": "development",
                    "publisherType": "community",
                    "tags": ["browser", "cdp", "mcp"]
                  }
                }
              ]
            }
            """;

        using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
        using var http = new HttpClient(handler);
        using var client = new HttpOfficialMarketplaceCatalogClient(http);

        var result = await client.FetchAsync(OfficialMarketplaceConstants.ZAvaloniaPluginsCatalogUrl);

        Assert.True(result.Succeeded);
        Assert.Equal(OfficialMarketplaceConstants.ZAvaloniaPluginsId, result.MarketplaceId);
        var entry = Assert.Single(result.Plugins);
        Assert.Equal("browser-harness-mcp@z-avalonia-plugins", entry.Id);
        Assert.NotNull(entry.ComponentTypes);
        Assert.Equal(["mcp", "skill", "command"], entry.ComponentTypes!);
        Assert.Null(entry.Listing?.Webview);
        Assert.Null(entry.Listing?.UiPages);
        Assert.Null(entry.Listing?.UiSurfaces);
        Assert.Equal("IconGlobe", PluginDisplayCatalog.ResolveIconKey(entry.Id, entry.Name, entry.Category, isClientPlugin: false));
        Assert.Equal("无头浏览器自动化 MCP", PluginDisplayCatalog.ResolveDisplayName(entry.Id, entry.Name, entry.DisplayName));
        Assert.Contains("CDP", PluginDisplayCatalog.ResolveDescription(entry.Id, entry.Name, entry.Description));
    }

    // ── Test doubles ──────────────────────────────────────────────────────────────────────

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class PushStreamContent(byte[] data) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(data, 0, data.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private sealed class StubCatalogClient(Func<string?, OfficialMarketplaceCatalogResult> handler)
        : IOfficialMarketplaceCatalogClient
    {
        public Task<OfficialMarketplaceCatalogResult> FetchAsync(string? catalogUrl = null, CancellationToken ct = default) =>
            Task.FromResult(handler(catalogUrl));
    }

    private sealed class StubPluginsService : IPluginsService
    {
        public PluginsListResult List { get; set; } = new();
        public PluginsOverviewResult Overview { get; set; } = new();
        public Func<PluginsOverviewResult>? OverviewProvider { get; set; }
        public Func<string?, Exception?>? ThrowOnUpdateMarketplace { get; set; }
        public Func<string, Exception?>? ThrowOnAddMarketplace { get; set; }
        public Action<string>? OnAddMarketplace { get; set; }
        public Func<string, string, PluginsDescribeResult>? DescribeHandler { get; set; }
        public Action<string>? OnRestoreBuiltin { get; set; }

        public List<string?> UpdatedMarketplaces { get; } = [];
        public List<string> AddedMarketplaces { get; } = [];
        public (string Name, string Marketplace)? LastInstall { get; private set; }
        public (string Name, string Marketplace)? LastDescribe { get; private set; }
        public int DescribeCallCount { get; private set; }
        public string? LastRestoredBuiltinId { get; private set; }

        public Task<PluginsListResult> ListAsync(string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(List);

        public Task<PluginsOverviewResult> GetOverviewAsync(string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(OverviewProvider is not null ? OverviewProvider() : Overview);

        public Task<PluginsDescribeResult> DescribeAsync(string pluginName, string marketplace,
            string? workspacePath = null, CancellationToken ct = default)
        {
            DescribeCallCount++;
            LastDescribe = (pluginName, marketplace);
            return Task.FromResult(DescribeHandler?.Invoke(pluginName, marketplace) ?? new PluginsDescribeResult());
        }

        public Task<PluginsInstallResult> InstallAsync(string pluginName, string marketplace,
            string? scope = null, string? workspacePath = null, CancellationToken ct = default)
        {
            LastInstall = (pluginName, marketplace);
            return Task.FromResult(new PluginsInstallResult());
        }

        public Task<PluginsUninstallResult> UninstallAsync(string pluginId, bool removeCache = false,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsUninstallResult());

        public Task<JsonElement> UpdateAsync(string? pluginId, string? marketplace = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(default(JsonElement));

        public Task<PluginsSetEnabledResult> SetEnabledAsync(string pluginId, bool enabled,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsSetEnabledResult { Enabled = enabled });

        public Task<PluginsConfigureResult> ConfigureAsync(string pluginId, JsonElement options,
            string? scope = null, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsConfigureResult { PluginId = pluginId });

        public Task<PluginsConfigureResult> ResetConfigAsync(string pluginId, string? scope = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsConfigureResult { PluginId = pluginId });

        public Task<PluginsValidateResult> ValidateAsync(string? pluginName = null, string? marketplace = null,
            string? source = null, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsValidateResult { Ok = true });

        public Task<PluginOperationResult> RestoreBuiltinAsync(string pluginId, string? workspacePath = null,
            CancellationToken ct = default)
        {
            LastRestoredBuiltinId = pluginId;
            OnRestoreBuiltin?.Invoke(pluginId);
            return Task.FromResult(new PluginOperationResult { PluginId = pluginId });
        }

        public Task<PluginsCancelOperationResult> CancelOperationAsync(string operationId, CancellationToken ct = default) =>
            Task.FromResult(new PluginsCancelOperationResult { OperationId = operationId });

        public Task<PluginsReferenceCatalogResult> GetReferenceCatalogAsync(string? sessionId = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsReferenceCatalogResult());

        public Task<PluginsMarketplaceMutationResult> AddMarketplaceAsync(string source,
            string? workspacePath = null, CancellationToken ct = default)
        {
            AddedMarketplaces.Add(source);
            if (ThrowOnAddMarketplace?.Invoke(source) is { } ex)
            {
                return Task.FromException<PluginsMarketplaceMutationResult>(ex);
            }
            OnAddMarketplace?.Invoke(source);
            return Task.FromResult(new PluginsMarketplaceMutationResult());
        }

        public Task<PluginsMarketplaceMutationResult> RemoveMarketplaceAsync(string marketplace,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsMarketplaceMutationResult());

        public Task<PluginsMarketplaceMutationResult> UpdateMarketplaceAsync(string? marketplace = null,
            string? workspacePath = null, CancellationToken ct = default)
        {
            UpdatedMarketplaces.Add(marketplace);
            if (ThrowOnUpdateMarketplace?.Invoke(marketplace) is { } ex)
            {
                return Task.FromException<PluginsMarketplaceMutationResult>(ex);
            }
            return Task.FromResult(new PluginsMarketplaceMutationResult());
        }

        public Task<JsonElement> SetWorkspaceTrustAsync(string pluginRoot, string declarationDigest,
            bool trusted, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(default(JsonElement));
    }
}
