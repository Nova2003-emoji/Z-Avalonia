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
