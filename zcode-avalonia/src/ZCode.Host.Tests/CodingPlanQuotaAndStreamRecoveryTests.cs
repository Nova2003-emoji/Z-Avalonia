using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Handlers;
using ZCode.Host.Host;
using ZCode.Host.Security;
using ZCode.Host.Storage;
using ZCode.Rpc;

namespace ZCode.Host.Tests;

/// <summary>
/// Official Coding Plan quota (<see cref="CodingPlanQuotaClient"/>) and live stream-recovery
/// translation (<see cref="V4ProtocolTranslator"/>). Zero real network: every HTTP call goes to a
/// stub handler that records it.
/// </summary>
public sealed class CodingPlanQuotaAndStreamRecoveryTests : IDisposable
{
    private readonly string _tempHome;

    public CodingPlanQuotaAndStreamRecoveryTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), $"zcode-quota-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempHome);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    // ---------- helpers ----------

    private CredentialStore NewStore() =>
        new(Path.Combine(_tempHome, ".zcode", "v2", "credentials.json"), _tempHome);

    private static OAuthUserSeed SignIn(CredentialStore store, string provider, string userId = "user-42")
    {
        // Non-expired JWT payload ({ "exp": far future }) so GetSessionUser() succeeds.
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"exp\":9999999999}"));
        var jwt = $"header.{payload}.sig";
        store.UpdateMany(
        [
            ("oauth:active_provider", provider),
            ("zcodejwttoken", jwt),
            ($"oauth:{provider}:user_info", new JsonObject
            {
                ["id"] = userId,
                ["username"] = "tester",
            }.ToJsonString()),
            ($"oauth:{provider}:access_token", "Bearer oauth-token-abc"),
        ]);
        return new OAuthUserSeed(provider, userId);
    }

    private sealed record OAuthUserSeed(string Provider, string UserId);

    /// <summary>Records every outbound request; the responder decides the reply.</summary>
    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(string Method, string Url, string? Authorization, string? Accept)> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var auth = request.Headers.TryGetValues("authorization", out var values)
                ? values.FirstOrDefault()
                : null;
            var accept = request.Headers.TryGetValues("accept", out var acc) ? acc.FirstOrDefault() : null;
            Calls.Add((request.Method.Method, request.RequestUri!.ToString(), auth, accept));
            if (responder is null)
                throw new HttpRequestException("no responder");
            return Task.FromResult(responder(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static Dictionary<string, string?> Env(params (string Key, string? Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    private static CodingPlanQuotaClient NewClient(
        CredentialStore store, RecordingHandler handler, Dictionary<string, string?> env) =>
        new(store, new OAuthClient(store, new HttpClient(handler)), new HttpClient(handler),
            key => env.TryGetValue(key, out var v) ? v : null,
            () => DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000));

    // ---------- CodingPlanQuotaClient ----------

    [Fact]
    public async Task Unauthenticated_makes_zero_http_calls()
    {
        var store = NewStore();
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, "{}"));
        using var client = NewClient(store, handler, Env(("ZCODE_BIGMODEL_USAGE_API_KEY", "env-key")));

        var result = await client.GetQuotaAsync();

        Assert.Equal("unauthenticated", result.Status);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task BigModel_signed_in_uses_raw_authorization_and_parses_official_envelope()
    {
        var store = NewStore();
        var seeded = SignIn(store, "bigmodel");
        // Coding-plan account key wins over the OAuth token and carries a stored "Bearer " prefix.
        store.UpdateMany(
        [
            ($"account-provider:coding-plan:account:account:bigmodel-individual-coding-plan:account:{Uri.EscapeDataString(seeded.UserId)}:api-key",
                "Bearer plan-account-key"),
        ]);

        const string body = """
        {
          "success": true,
          "code": 200,
          "data": {
            "level": "pro",
            "limits": [
              { "type": "TIME_LIMIT", "percentage": 5, "nextResetTime": 1700003600000 },
              { "type": "TOKENS_LIMIT", "unit": 6, "number": 1, "percentage": 20,
                "currentValue": 100, "usage": 20, "remaining": 80 },
              { "type": "TOKENS_LIMIT", "unit": 3, "number": 5, "percentage": 25,
                "currentValue": 40, "usage": 10, "remaining": 30, "nextResetTime": 1700007200000 }
            ]
          }
        }
        """;
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, body));
        using var client = NewClient(store, handler, Env(("BIGMODEL_API_BASE_URL", "https://bigmodel.cn/")));

        var result = await client.GetQuotaAsync();

        Assert.Equal("ok", result.Status);
        Assert.Equal("bigmodel", result.Provider);
        Assert.Equal("GLM Coding Pro", result.PlanName);
        Assert.Equal(1_700_000_000_000, result.FetchedAtMs);

        var call = Assert.Single(handler.Calls);
        Assert.Equal("GET", call.Method);
        Assert.Equal("https://bigmodel.cn/api/monitor/usage/quota/limit", call.Url);
        // Raw token: the `Bearer ` prefix is stripped because the endpoint wants it bare.
        Assert.Equal("plan-account-key", call.Authorization);
        Assert.Equal("application/json", call.Accept);

        Assert.Equal(3, result.Windows.Length);
        Assert.Equal(["five_hour", "weekly", "tool_monthly"], result.Windows.Select(w => w.Kind).ToArray());

        var fiveHour = result.Windows[0];
        Assert.Equal("5 小时额度", fiveHour.Label);
        Assert.Equal(25, fiveHour.UsedPercent);
        Assert.Equal(75, fiveHour.RemainingPercent);
        Assert.Equal(1_700_007_200_000, fiveHour.NextResetTimeMs);

        Assert.Equal("每周额度", result.Windows[1].Label);
        Assert.Equal(80, result.Windows[1].RemainingPercent);

        Assert.Equal("月度工具额度", result.Windows[2].Label);
        Assert.Equal(95, result.Windows[2].RemainingPercent);
    }

    [Fact]
    public async Task Zai_signed_in_hits_api_z_ai_and_handles_credit_limit_with_code_zero()
    {
        var store = NewStore();
        SignIn(store, "zai");

        const string body = """
        {
          "code": 0,
          "data": {
            "level": "max",
            "limits": [
              { "type": "CREDIT_LIMIT", "unit": 6, "number": 1, "percentage": 40 },
              { "type": "CREDIT_LIMIT", "unit": 3, "number": 5, "percentage": 10 }
            ]
          }
        }
        """;
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, body));
        using var client = NewClient(store, handler, Env());

        var result = await client.GetQuotaAsync();

        Assert.Equal("ok", result.Status);
        Assert.Equal("zai", result.Provider);
        Assert.Equal("GLM Coding Max", result.PlanName);
        var call = Assert.Single(handler.Calls);
        Assert.Equal("https://api.z.ai/api/monitor/usage/quota/limit", call.Url);
        // Falls back to the OAuth access token, with the stored "Bearer " prefix stripped.
        Assert.Equal("oauth-token-abc", call.Authorization);
        Assert.Equal(2, result.Windows.Length);
        Assert.Equal(90, result.Windows[0].RemainingPercent);
    }

    [Fact]
    public async Task No_plan_message_maps_to_no_plan_status()
    {
        var store = NewStore();
        SignIn(store, "zai");
        var handler = new RecordingHandler(_ =>
            Json(HttpStatusCode.OK, """{"success":false,"code":401,"msg":"当前账号不存在coding plan"}"""));
        using var client = NewClient(store, handler, Env());

        var result = await client.GetQuotaAsync();

        Assert.Equal("no_plan", result.Status);
        Assert.Empty(result.Windows);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task Http_500_and_network_exception_return_unavailable_without_throwing()
    {
        var store = NewStore();
        SignIn(store, "bigmodel");

        using (var fiveHundred = NewClient(store,
                   new RecordingHandler(_ => Json(HttpStatusCode.InternalServerError, """{"msg":"boom"}""")), Env()))
        {
            var result = await fiveHundred.GetQuotaAsync();
            Assert.Equal("unavailable", result.Status);
            Assert.False(string.IsNullOrWhiteSpace(result.Message));
        }

        using (var throwing = NewClient(store, new RecordingHandler(_ => throw new HttpRequestException("offline")), Env()))
        {
            var result = await throwing.GetQuotaAsync();
            Assert.Equal("unavailable", result.Status);
        }
    }

    [Fact]
    public async Task Quota_is_not_configured_without_any_token()
    {
        var store = NewStore();
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"exp\":9999999999}"));
        store.UpdateMany(
        [
            ("oauth:active_provider", "bigmodel"),
            ("zcodejwttoken", $"h.{payload}.s"),
            ("oauth:bigmodel:user_info", "{\"id\":\"u1\"}"),
        ]);
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, "{}"));
        using var client = NewClient(store, handler, Env());

        var result = await client.GetQuotaAsync();

        Assert.Equal("not_configured", result.Status);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task UsageHandlers_usage_codingPlanQuota_round_trips_through_rpc()
    {
        var store = NewStore();
        SignIn(store, "zai");
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            """{"code":0,"data":{"level":"pro","limits":[{"type":"TOKENS_LIMIT","unit":3,"number":5,"percentage":30}]}}"""));
        using var quotaClient = NewClient(store, handler, Env());

        var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
        var eventBus = new HostEventBus("quota-rpc");
        var dispatcher = new InProcessHostDispatcher(eventBus);
        var supervisor = new AgentSupervisor(new ThrowingAgentFactory(), eventBus,
            new AgentSupervisorOptions { EnableReaper = false });
        await using var supervisorLifetime = supervisor;
        var workspace = new WorkspaceResolver(new HostDatabase(paths), _tempHome);
        new UsageHandlers(new UsageDetailStore(paths), supervisor, workspace, quotaClient).RegisterAll(dispatcher);

        await using var transport = new InProcessHostTransport(dispatcher, eventBus);
        await using var rpc = new RpcClient(transport);
        await rpc.StartAsync();

        var result = await rpc.RequestAsync(
            DomainProtocol.Methods.UsageCodingPlanQuota,
            null,
            ZCodeJson.Info<CodingPlanQuotaResult>(),
            TimeSpan.FromSeconds(5));

        Assert.Equal("ok", result.Status);
        Assert.Equal("GLM Coding Pro", result.PlanName);
        var window = Assert.Single(result.Windows);
        Assert.Equal("five_hour", window.Kind);
        Assert.Equal(70, window.RemainingPercent);
        Assert.Single(handler.Calls);
    }

    // ---------- V4ProtocolTranslator stream recovery ----------

    private static (AgentSupervisor Supervisor, V4ProtocolTranslator Translator, HostEventBus EventBus) BuildTranslator()
    {
        var eventBus = new HostEventBus("stream-recovery");
        var supervisor = new AgentSupervisor(new ThrowingAgentFactory(), eventBus,
            new AgentSupervisorOptions { EnableReaper = false });
        var translator = new V4ProtocolTranslator(supervisor, eventBus, new NotificationHandlers(eventBus));
        return (supervisor, translator, eventBus);
    }

    private static IDisposable CollectRecovery(HostEventBus eventBus, List<JsonElement> sink)
    {
        return eventBus.Subscribe(bytes =>
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.GetProperty("method").GetString() != DomainProtocol.Events.SessionStreamRecovery)
                return;
            sink.Add(doc.RootElement.GetProperty("params").Clone());
        });
    }

    [Fact]
    public async Task Session_event_streamRecovery_emits_evt_session_streamRecovery()
    {
        var (supervisor, translator, eventBus) = BuildTranslator();
        await using var lifetime = supervisor;

        var emitted = new List<JsonElement>();
        using var sub = CollectRecovery(eventBus, emitted);

        translator.HandleNotification(null!, new AgentNotification("session/event", new JsonObject
        {
            ["type"] = "streamRecovery.updated",
            ["sessionId"] = "sess_rec",
            ["payload"] = new JsonObject
            {
                ["retryNumber"] = 2,
                ["maxRetries"] = 10,
                ["message"] = "upstream 429",
            },
        }));

        var payload = Assert.Single(emitted);
        Assert.Equal("sess_rec", payload.GetProperty("sessionId").GetString());
        Assert.Equal(2, payload.GetProperty("attempt").GetInt32());
        Assert.Equal(10, payload.GetProperty("maxRetries").GetInt32());
        Assert.Equal("upstream 429", payload.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Session_event_non_retry_streamRecovery_is_ignored()
    {
        var (supervisor, translator, eventBus) = BuildTranslator();
        await using var lifetime = supervisor;

        var emitted = new List<JsonElement>();
        using var sub = CollectRecovery(eventBus, emitted);

        translator.HandleNotification(null!, new AgentNotification("session/event", new JsonObject
        {
            ["type"] = "streamRecovery.updated",
            ["sessionId"] = "sess_rec",
            ["payload"] = new JsonObject { ["kind"] = "tool_result" },
        }));

        Assert.Empty(emitted);
    }

    [Fact]
    public async Task Conversation_frame_streamRecovery_delta_emits_event()
    {
        var (supervisor, translator, eventBus) = BuildTranslator();
        await using var lifetime = supervisor;

        var emitted = new List<JsonElement>();
        using var sub = CollectRecovery(eventBus, emitted);

        translator.HandleNotification(null!, new AgentNotification("v4/conversation/frame", new JsonObject
        {
            ["topic"] = "conversation/sess_frame",
            ["payload"] = new JsonObject
            {
                ["kind"] = "deltas",
                ["deltas"] = new JsonArray(new JsonObject
                {
                    ["op"] = "streamRecovery.updated",
                    ["payload"] = new JsonObject { ["attempt"] = 3, ["maxRetries"] = 5 },
                }),
            },
        }));

        var payload = Assert.Single(emitted);
        Assert.Equal("sess_frame", payload.GetProperty("sessionId").GetString());
        Assert.Equal(3, payload.GetProperty("attempt").GetInt32());
        Assert.Equal(5, payload.GetProperty("maxRetries").GetInt32());
    }

    private sealed class ThrowingAgentFactory : IAgentFactory
    {
        public Task<IAgentClient> SpawnAsync(string workspacePath, CancellationToken ct = default) =>
            throw new InvalidOperationException("agent start is not exercised in this test");
    }
}
