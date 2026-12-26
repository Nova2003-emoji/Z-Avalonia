using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Security;
using ZCode.Host.Storage;
using ZCode.Rpc;

namespace ZCode.Host.Tests;

public sealed class Phase2CredentialAndProviderTests : IDisposable
{
    private readonly string _tempHome;
    private readonly string _ws;

    public Phase2CredentialAndProviderTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), $"zcode-p2-{Guid.NewGuid():N}");
        _ws = Path.Combine(_tempHome, "ws");
        Directory.CreateDirectory(_ws);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static string J(string s) => JsonValue.Create(s)!.ToJsonString();

    [Fact]
    public void CredentialStore_EncV2_EncV1_Plaintext_And_TamperGuards()
    {
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var store = new CredentialStore(Path.Combine(_tempHome, ".zcode", "v2", "credentials.json"), _tempHome);

        // Encrypt creates credential-secret automatically and seals with enc:v2:env:<fp>:<iv>.<tag>.<ct>
        var sealedVal = store.Encrypt("demo-cred-value-001");
        Assert.StartsWith("enc:v2:env:", sealedVal, StringComparison.Ordinal);
        Assert.True(File.Exists(store.SecretFilePath));
        Assert.Equal("demo-cred-value-001", store.Decrypt(sealedVal));

        // Plaintext passthrough (official migration path)
        Assert.Equal("plain-legacy-token", store.Decrypt("plain-legacy-token"));

        // Unknown enc: prefix rejected
        Assert.Throws<CredentialStoreException>(() => store.Decrypt("enc:v99:abc"));

        // Tampered ciphertext rejected
        var tampered = sealedVal[..^2] + (sealedVal.EndsWith('A') ? "B" : "A");
        Assert.Throws<CredentialStoreException>(() => store.Decrypt(tampered));

        // Legacy enc:v1: decrypt using sibling credential-secret
        var secretBytes = File.ReadAllBytes(store.SecretFilePath);
        var v1Key = SHA256.HashData(secretBytes);
        var iv = RandomNumberGenerator.GetBytes(12);
        var pt = Encoding.UTF8.GetBytes("legacy-v1-value");
        var ct = new byte[pt.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(v1Key, 16))
            aes.Encrypt(iv, pt, ct, tag);
        var encV1 = $"enc:v1:{Base64Url.EncodeToString(iv)}.{Base64Url.EncodeToString(tag)}.{Base64Url.EncodeToString(ct)}";
        Assert.Equal("legacy-v1-value", store.Decrypt(encV1));

        // Refuses to replace missing secret when container already has encrypted values
        store.UpdateMany([("k1", "val1")]);
        File.Delete(store.SecretFilePath);
        var ex = Assert.Throws<CredentialStoreException>(() => store.Encrypt("val2"));
        Assert.Equal(CredentialStoreException.StorageUnavailable, ex.ErrorCode);
    }

    [Fact]
    public async Task Providers_CrudKeyPreservationAndListModelsHttpProbe()
    {
        var capturedAuth = string.Empty;
        var capturedAnthropicKey = string.Empty;
        var capturedUrl = string.Empty;

        var handler = new StubHttpHandler(req =>
        {
            capturedUrl = req.RequestUri!.ToString();
            capturedAuth = req.Headers.Authorization?.ToString() ?? string.Empty;
            if (req.Headers.TryGetValues("x-api-key", out var vals))
                capturedAnthropicKey = vals.FirstOrDefault() ?? string.Empty;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"data":[{"id":"claude-sonnet-4"},{"id":"claude-haiku-4"},{"id":"claude-sonnet-4"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var runtime = InProcessHostFactory.CreateRuntime(paths: paths, launchWorkspace: _ws, httpClient: http);
        await using var rpc = new RpcClient(new InProcessHostTransport(runtime.Dispatcher, runtime.EventBus));
        await rpc.StartAsync();

        // Save provider with API key & models
        var saved = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProviderSave, Parse("""
            {
              "providerName": "My Anthropic",
              "baseUrl": "https://example.invalid/v1/chat/completions",
              "apiType": "anthropic",
              "apiKey": "demo-anthropic-key-999",
              "models": [{ "modelId": "claude-sonnet-4", "contextWindow": 200000 }]
            }
            """)))!.Value;
        var prov = saved.GetProperty("provider");
        var provId = prov.GetProperty("providerId").GetString()!;
        Assert.Equal("My Anthropic", prov.GetProperty("providerName").GetString());
        Assert.Equal("anthropic-messages", prov.GetProperty("apiType").GetString());
        Assert.True(prov.GetProperty("hasApiKey").GetBoolean());

        // Sealed master copy exists in credentials.json
        Assert.Equal("demo-anthropic-key-999", runtime.Credentials.Get($"provider:{provId}:apiKey"));

        // provider.listModels uses saved baseUrl, apiType, and decrypted key from credsec
        var modelsRes = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProviderListModels, Parse($$"""
            { "providerId": {{J(provId)}} }
            """)))!.Value;
        Assert.Equal("https://example.invalid/v1/models", capturedUrl);
        Assert.Equal("Bearer demo-anthropic-key-999", capturedAuth);
        Assert.Equal("demo-anthropic-key-999", capturedAnthropicKey);
        var modelIds = modelsRes.GetProperty("models").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal(["claude-haiku-4", "claude-sonnet-4"], modelIds);

        // setEnabled(false)
        var disabled = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProviderSetEnabled, Parse($$"""
            { "providerId": {{J(provId)}}, "enabled": false }
            """)))!.Value;
        Assert.False(disabled.GetProperty("provider").GetProperty("enabled").GetBoolean());

        // clearApiKey removes key from credsec and provider_config.json
        var cleared = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProviderSave, Parse($$"""
            { "providerId": {{J(provId)}}, "providerName": "My Anthropic", "clearApiKey": true, "models": [] }
            """)))!.Value;
        Assert.False(cleared.GetProperty("provider").GetProperty("hasApiKey").GetBoolean());
        Assert.Null(runtime.Credentials.Get($"provider:{provId}:apiKey"));

        // delete removes provider completely
        await rpc.RequestRawAsync(DomainProtocol.Methods.ProviderDelete, Parse($$"""{ "providerId": {{J(provId)}} }"""));
        var listAfter = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProviderList))!.Value;
        Assert.Empty(listAfter.GetProperty("providers").EnumerateArray());
    }

    [Fact]
    public void ModelDisplayHumanization_NeverLeaksOpaqueProviderUuid()
    {
        Assert.True(ProviderConfigStore.IsOpaqueProviderId("provider-0123456789abcdef0123456789abcdef"));
        Assert.False(ProviderConfigStore.IsOpaqueProviderId("openai"));
        Assert.False(ProviderConfigStore.IsOpaqueProviderId("My Custom Provider"));

        Assert.Equal("DeepSeek · deepseek-r1", ProviderConfigStore.FormatDisplayModel("provider-0123456789abcdef0123456789abcdef", "DeepSeek", "deepseek-r1"));
        Assert.Equal("deepseek-r1", ProviderConfigStore.FormatDisplayModel("provider-0123456789abcdef0123456789abcdef", null, "deepseek-r1"));
        Assert.Equal("deepseek-r1", ProviderConfigStore.FormatDisplayModel("provider-0123456789abcdef0123456789abcdef", "provider-0123456789abcdef0123456789abcdef", "deepseek-r1"));

        // URL normalization checks
        Assert.Equal("https://api.example.com/v1/models", ProviderConfigStore.BuildModelsUrl("https://api.example.com"));
        Assert.Equal("https://api.example.com/v1/models", ProviderConfigStore.BuildModelsUrl("https://api.example.com/v1/"));
        Assert.Equal("https://api.example.com/v1/models", ProviderConfigStore.BuildModelsUrl("https://api.example.com/v1/responses"));
        Assert.Equal("https://api.example.com/custom/models", ProviderConfigStore.BuildModelsUrl("https://api.example.com/custom/models"));
    }

    [Fact]
    public async Task Auth_StartPollCompleteStatusAndLogoutFlow()
    {
        int pollCount = 0;
        var futureExp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var jwtPayload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($$"""{"exp":{{futureExp}}}"""));
        var fakeJwt = $"eyJhbGciOiJub25lIn0.{jwtPayload}.sig";

        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/oauth/cli/init", StringComparison.Ordinal))
            {
                return JsonOk("""
                    {
                      "code": 0,
                      "data": {
                        "flow_id": "flow-123",
                        "authorize_url": "https://auth.example.invalid/authorize?state=st-xyz",
                        "poll_interval_sec": 1
                      }
                    }
                    """);
            }
            if (url.Contains("/oauth/cli/poll/flow-123", StringComparison.Ordinal))
            {
                pollCount++;
                if (pollCount == 1)
                {
                    return JsonOk("""{"code":0,"data":{"status":"pending"}}""");
                }
                return JsonOk($$"""
                    {
                      "code": 0,
                      "data": {
                        "status": "ready",
                        "token": {{J(fakeJwt)}},
                        "zai": { "access_token": "oauth-temp-tok" },
                        "user": { "id": "u-1", "displayName": "Alice" }
                      }
                    }
                    """);
            }
            if (url.Contains("/api/auth/z/login", StringComparison.Ordinal))
            {
                return JsonOk("""{"code":0,"data":{"access_token":"biz-session-tok"}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var runtime = InProcessHostFactory.CreateRuntime(paths: paths, launchWorkspace: _ws, httpClient: http);
        await using var rpc = new RpcClient(new InProcessHostTransport(runtime.Dispatcher, runtime.EventBus));
        await rpc.StartAsync();

        // Initially signed out
        var st0 = (await rpc.RequestRawAsync(DomainProtocol.Methods.AuthStatus))!.Value;
        Assert.False(st0.GetProperty("signedIn").GetBoolean());
        Assert.Equal(3, st0.GetProperty("providers").GetArrayLength());

        // Start OAuth for zai
        var started = (await rpc.RequestRawAsync(DomainProtocol.Methods.AuthStart, Parse("""{ "provider": "zai" }""")))!.Value;
        Assert.Equal("st-xyz", started.GetProperty("state").GetString());
        Assert.Contains("redirect_uri=", started.GetProperty("authorizeUrl").GetString());

        // First poll -> pending
        var p1 = (await rpc.RequestRawAsync(DomainProtocol.Methods.AuthPoll))!.Value;
        Assert.Equal("pending", p1.GetProperty("state").GetString());

        // Wait past 1s poll interval -> second poll -> done (with zai business login exchange)
        await Task.Delay(1100);
        var p2 = (await rpc.RequestRawAsync(DomainProtocol.Methods.AuthPoll))!.Value;
        Assert.Equal("done", p2.GetProperty("state").GetString());
        Assert.Equal("Alice", p2.GetProperty("account").GetString());

        // Status now signed in, and business token stored encrypted in credsec
        var st1 = (await rpc.RequestRawAsync(DomainProtocol.Methods.AuthStatus))!.Value;
        Assert.True(st1.GetProperty("signedIn").GetBoolean());
        Assert.Equal("Alice", st1.GetProperty("account").GetString());
        Assert.Equal("biz-session-tok", runtime.Credentials.Get("oauth:zai:access_token"));

        // Logout clears everything
        await rpc.RequestRawAsync(DomainProtocol.Methods.AuthLogout);
        var st2 = (await rpc.RequestRawAsync(DomainProtocol.Methods.AuthStatus))!.Value;
        Assert.False(st2.GetProperty("signedIn").GetBoolean());
        Assert.Null(runtime.Credentials.Get("oauth:zai:access_token"));
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
