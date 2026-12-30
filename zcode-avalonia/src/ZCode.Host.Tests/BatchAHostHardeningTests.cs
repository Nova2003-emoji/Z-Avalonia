using System.Text.Json;
using Xunit;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Security;
using ZCode.Host.Storage;

namespace ZCode.Host.Tests;

public sealed class BatchAHostHardeningTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ZCodePaths _paths;

    public BatchAHostHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "zcode-batcha-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _paths = new ZCodePaths(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void BuildRuntimePreferences_defaults_when_settings_null_or_empty()
    {
        var defaults = AgentProcess.BuildRuntimePreferences(null);
        Assert.True(defaults["askUserQuestionAutoResolutionEnabled"]!.GetValue<bool>());
        Assert.True(defaults["nativeSearchEnhancementsEnabled"]!.GetValue<bool>());
        Assert.False(defaults["memoryEnabled"]!.GetValue<bool>());
        Assert.True(defaults["subagentRuntimeConfigEnabled"]!.GetValue<bool>());
        Assert.False(defaults["appControlEnabled"]!.GetValue<bool>());
    }

    [Fact]
    public void BuildRuntimePreferences_reads_top_level_and_nested_settings()
    {
        var store = new SettingsStore(_paths);
        using var doc = JsonDocument.Parse("""
        {
          "memory": { "enabled": true },
          "subagentRuntimeConfigEnabled": false,
          "askUserQuestionAutoResolutionEnabled": false,
          "replyLanguage": "en-US"
        }
        """);
        store.UpdateSettings(doc.RootElement);

        var prefs = AgentProcess.BuildRuntimePreferences(store);
        Assert.True(prefs["memoryEnabled"]!.GetValue<bool>());
        Assert.False(prefs["subagentRuntimeConfigEnabled"]!.GetValue<bool>());
        Assert.False(prefs["askUserQuestionAutoResolutionEnabled"]!.GetValue<bool>());
        Assert.Equal("en-US", AgentProcess.ReadReplyLanguage(store));
    }

    [Fact]
    public void ReadReplyLanguage_falls_back_to_language_then_zh_cn()
    {
        var store = new SettingsStore(_paths);
        Assert.Equal("zh-CN", AgentProcess.ReadReplyLanguage(store));

        using var doc = JsonDocument.Parse("""{ "language": "ja-JP" }""");
        store.UpdateSettings(doc.RootElement);
        Assert.Equal("ja-JP", AgentProcess.ReadReplyLanguage(store));
    }

    [Fact]
    public void BuildSubagentRuntimeConfig_returns_strict_ready_snapshot_and_filters_disabled_user_agents()
    {
        Assert.Equal("built-in-fallback", AgentProcess.BuildSubagentRuntimeConfig(null, null, _tempDir)["kind"]!.GetValue<string>());

        var wsDir = Path.Combine(_tempDir, "ws");
        Directory.CreateDirectory(wsDir);
        var store = new SubagentsStore(_paths);

        store.SaveAgent(wsDir, new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = "user-helper",
            ["description"] = "User level helper",
            ["systemPrompt"] = "You help the user.",
            ["color"] = "blue",
            ["permissionMode"] = "plan",
            ["maxTurns"] = 8,
        }, scope: "user", oldFilePath: null, agentId: null);

        store.SaveAgent(wsDir, new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = "disabled-helper",
            ["description"] = "Disabled user helper",
            ["systemPrompt"] = "Should be filtered out.",
        }, scope: "user", oldFilePath: null, agentId: null);
        store.SetAgentEnabled(wsDir, "user:user:disabled-helper", enabled: false);

        store.SaveAgent(wsDir, new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = "repo-auditor",
            ["description"] = "Workspace auditor",
            ["systemPrompt"] = "Audit workspace changes.",
        }, scope: "workspace", oldFilePath: null, agentId: null);

        store.SetBuiltInModelOverride(wsDir, "Explore", new System.Text.Json.Nodes.JsonObject
        {
            ["providerId"] = "openai",
            ["modelId"] = "gpt-5-mini",
        });

        var reqParams = new System.Text.Json.Nodes.JsonObject
        {
            ["sessionId"] = "sess_1",
            ["workspace"] = new System.Text.Json.Nodes.JsonObject
            {
                ["workspacePath"] = wsDir,
                ["workspaceKey"] = "ws-key",
            },
        };

        var cfg = AgentProcess.BuildSubagentRuntimeConfig(store, reqParams, _tempDir);
        Assert.Equal("ready", cfg["kind"]!.GetValue<string>());

        var profiles = cfg["profiles"]!.AsArray();
        Assert.Equal(2, profiles.Count);
        var byName = profiles.ToDictionary(n => n!["name"]!.GetValue<string>(), n => n!.AsObject());
        Assert.True(byName.ContainsKey("user-helper"));
        Assert.True(byName.ContainsKey("repo-auditor"));
        Assert.False(byName.ContainsKey("disabled-helper"));

        // Strict schema check: workspace -> "project", no settings-only keys (id/scope/enabled/readOnly).
        Assert.Equal("user", byName["user-helper"]["source"]!.GetValue<string>());
        Assert.Equal("project", byName["repo-auditor"]["source"]!.GetValue<string>());
        foreach (var profile in byName.Values)
        {
            Assert.Null(profile["id"]);
            Assert.Null(profile["scope"]);
            Assert.Null(profile["enabled"]);
            Assert.Null(profile["readOnly"]);
        }

        var overrides = cfg["builtInModelSelectionOverrides"]!.AsObject();
        Assert.Equal("gpt-5-mini", overrides["Explore"]!["modelId"]!.GetValue<string>());
        Assert.NotNull(cfg["pluginAgentModelSelectionOverrides"]?.AsObject());
    }

    [Fact]
    public void BuildBrowserUnavailableReply_returns_backend_unavailable_and_rejects_openScope()
    {
        var req = new System.Text.Json.Nodes.JsonObject
        {
            ["controlScopeId"] = "scope_1",
            ["command"] = new System.Text.Json.Nodes.JsonObject { ["method"] = "openScope" },
        };
        var reply = AgentProcess.BuildBrowserUnavailableReply(req);
        Assert.False(reply["ok"]!.GetValue<bool>());
        Assert.Equal("backend_unavailable", reply["error"]!["code"]!.GetValue<string>());
        Assert.Equal("rejected", reply["scope"]!["state"]!.GetValue<string>());
        Assert.Equal("scope_1", reply["scope"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public void OAuthClient_SetDesktopRedirect_replaces_existing_redirect_param_without_duplicating()
    {
        var creds = CredentialStore.Resolve(_paths);
        using var client = new OAuthClient(creds);

        var rawBigModel = "https://bigmodel.cn/login?appId=zcode&redirect=https%3A%2F%2Fzcode.z.ai%2Fapi%2Fv1%2Foauth%2Fcli%2Fcallback%2Fbigmodel&state=st123";
        var updated = client.SetDesktopRedirect(rawBigModel, "bigmodel");
        Assert.DoesNotContain("oauth%2Fcli%2Fcallback", updated, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("redirect=https%3A%2F%2Fzcode.z.ai%2Fapp%2Foauth%2Flogin", updated, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("state=st123", updated, StringComparison.Ordinal);
        // Must have strictly one redirect= parameter
        Assert.Equal(1, updated.Split("redirect=").Length - 1);

        var rawZai = "https://chat.z.ai/api/oauth/authorize?client_id=abc&redirect_uri=https%3A%2F%2Fzcode.z.ai%2Fapi%2Fv1%2Foauth%2Fcli%2Fcallback%2Fzai&state=st456";
        var updatedZai = client.SetDesktopRedirect(rawZai, "zai");
        Assert.DoesNotContain("oauth%2Fcli%2Fcallback", updatedZai, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("redirect_uri=https%3A%2F%2Fzcode.z.ai%2Fapp%2Foauth%2Flogin", updatedZai, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("state=st456", updatedZai, StringComparison.Ordinal);
        Assert.Equal(1, updatedZai.Split("redirect_uri=").Length - 1);
    }

    [Fact]
    public async Task OAuthClient_dispose_does_not_dispose_injected_http_client()
    {
        var creds = CredentialStore.Resolve(_paths);
        using var handler = new StubOkHandler();
        using var externalHttp = new HttpClient(handler);
        var client = new OAuthClient(creds, externalHttp);
        client.Dispose();

        using var resp = await externalHttp.GetAsync("https://example.invalid/ping");
        Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
    }

    private sealed class StubOkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }
}
