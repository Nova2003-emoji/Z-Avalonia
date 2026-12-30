using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using ZCode.Domain.Rpc;
using ZCode.Host.Handlers;
using ZCode.Host.Host;
using ZCode.Host.Security;
using ZCode.Host.Storage;
using ZCode.Rpc;

namespace ZCode.Host.Tests;

public sealed class SmartModelConfigTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "zcode-smart-model-" + Guid.NewGuid().ToString("N"));

    private const string SampleBuiltinJson = """
    {
      "schemaVersion": 1,
      "revision": 44,
      "config": {
        "modelConfigRules": {
          "modelRules": [
            {
              "modelMatch": ".*",
              "config": {
                "enabled": true,
                "properties": {
                  "contextWindow": 1000000,
                  "inputFormat": {
                    "supportsText": true,
                    "supportsImage": false
                  },
                  "supportsToolCall": true
                },
                "optionSpecs": {
                  "maxOutputTokens": { "max": 128000 }
                }
              }
            },
            {
              "modelMatch": ".*glm-5.*",
              "config": {
                "properties": {
                  "contextWindow": 200000,
                  "inputFormat": { "supportsImage": false }
                },
                "optionSpecs": {
                  "maxOutputTokens": { "max": 64000 }
                }
              }
            },
            {
              "modelMatch": ".*GLM-5\\.2.*",
              "config": {
                "properties": {
                  "contextWindow": 1000000
                }
              }
            },
            {
              "modelMatch": ".*gpt-5\\.4.*",
              "config": {
                "properties": {
                  "contextWindow": 1050000,
                  "inputFormat": { "supportsImage": true }
                },
                "optionSpecs": {
                  "maxOutputTokens": { "max": 128000 }
                }
              }
            }
          ],
          "modelApiRules": [
            {
              "modelMatch": ".*",
              "apiTypeMatch": "anthropic-messages",
              "config": {
                "optionSpecs": {
                  "maxOutputTokens": { "map": "{'max_tokens': maxOutputTokens}" }
                }
              }
            }
          ]
        }
      }
    }
    """;

    public SmartModelConfigTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private string WriteSampleBuiltin()
    {
        var path = Path.Combine(_tempDir, "zcode-builtin.json");
        File.WriteAllText(path, SampleBuiltinJson, Encoding.UTF8);
        return path;
    }

    [Fact]
    public void Builtin_catalog_layers_rules_in_order_and_ignores_catch_all_for_unknown_models()
    {
        var path = WriteSampleBuiltin();
        var catalog = new BuiltinModelRuleCatalog(() => path);

        // Layered match: .* (1M) -> .*glm-5.* (200K, maxOut 64K) -> .*GLM-5\.2.* (1M, keeps maxOut 64K)
        var glm52 = catalog.Resolve("openai/GLM-5.2", "anthropic-messages");
        Assert.True(glm52.Matched);
        Assert.Equal(1_000_000, glm52.ContextWindow);
        Assert.Equal(64_000, glm52.MaxOutputTokens);
        Assert.False(glm52.SupportsVision);
        Assert.Equal("{'max_tokens': maxOutputTokens}",
            glm52.MergedConfig?["optionSpecs"]?["maxOutputTokens"]?["map"]?.GetValue<string>());

        // Specific vision model
        var gpt54 = catalog.Resolve("gpt-5.4");
        Assert.True(gpt54.Matched);
        Assert.Equal(1_050_000, gpt54.ContextWindow);
        Assert.True(gpt54.SupportsVision);

        // Unmatched model must NOT inherit 1M from catch-all ".*"
        var unknown = catalog.Resolve("my-local-llama-8b");
        Assert.False(unknown.Matched);
        Assert.Null(unknown.ContextWindow);
        Assert.False(unknown.SupportsVision);
    }

    [Fact]
    public void ParseModelsResponseWithMetadata_extracts_upstream_context_and_vision_fields()
    {
        const string json = """
        {
          "data": [
            {
              "id": "openrouter/custom-vision",
              "context_length": 131072,
              "architecture": { "input_modalities": ["text", "image"] }
            },
            {
              "id": "vllm/custom-text",
              "max_model_len": 32768,
              "supports_vision": false
            },
            {
              "id": "minimal-model"
            }
          ]
        }
        """;

        var parsed = ProviderConfigStore.ParseModelsResponseWithMetadata(json);
        Assert.Equal(3, parsed.Count);

        var openrouter = parsed.Single(m => m.ModelId == "openrouter/custom-vision");
        Assert.Equal(131072, openrouter.ContextWindow);
        Assert.True(openrouter.SupportsVision);

        var vllm = parsed.Single(m => m.ModelId == "vllm/custom-text");
        Assert.Equal(32768, vllm.ContextWindow);
        Assert.False(vllm.SupportsVision);

        var minimal = parsed.Single(m => m.ModelId == "minimal-model");
        Assert.Null(minimal.ContextWindow);
        Assert.Null(minimal.SupportsVision);
    }

    [Fact]
    public async Task ProviderConfigStore_enriches_fetched_models_and_preserves_smart_config_on_save()
    {
        var builtinPath = WriteSampleBuiltin();
        var paths = new ZCodePaths(homeDir: _tempDir);
        var creds = CredentialStore.Resolve(paths);
        var catalog = new BuiltinModelRuleCatalog(() => builtinPath);

        const string remoteBody = """
        {
          "data": [
            { "id": "gpt-5.4", "context_length": 128000 },
            { "id": "custom-unlisted", "context_length": 65536, "supports_vision": true }
          ]
        }
        """;
        using var http = new HttpClient(new StubHandler(remoteBody));
        var store = new ProviderConfigStore(paths, creds, http, catalog);

        var (_, _, ids, details) = await store.ListRemoteModelsAsync(
            providerId: null,
            explicitBaseUrl: "https://api.example.com/v1",
            explicitApiType: "openai-chat-completions",
            explicitApiKey: "sk-test");

        Assert.Equal(["custom-unlisted", "gpt-5.4"], ids);

        var gpt = details.Single(d => d.ModelId == "gpt-5.4");
        Assert.True(gpt.MatchedSmartConfig);
        // Smart config (1.05M) takes precedence over stale upstream 128K.
        Assert.Equal(1_050_000, gpt.ContextWindow);
        Assert.True(gpt.SupportsVision);
        Assert.Equal(128_000, gpt.MaxOutputTokens);

        var custom = details.Single(d => d.ModelId == "custom-unlisted");
        Assert.False(custom.MatchedSmartConfig);
        // Unmatched model falls back to upstream /v1/models context_length & vision.
        Assert.Equal(65536, custom.ContextWindow);
        Assert.True(custom.SupportsVision);

        // SaveProvider with omitted contextWindow must adopt smart config's 1.05M and maxOutputTokens 128K.
        var saveParams = JsonDocument.Parse("""
        {
          "providerName": "Smart Test",
          "baseUrl": "https://api.example.com/v1",
          "apiType": "openai-chat-completions",
          "models": [
            { "modelId": "gpt-5.4", "enabled": true }
          ]
        }
        """).RootElement.Clone();

        var saved = store.SaveProvider(saveParams);
        var savedModel = Assert.Single(saved.Models);
        Assert.Equal(1_050_000, savedModel.ContextWindow);
        Assert.True(savedModel.SupportsVision);
        Assert.True(savedModel.MatchedSmartConfig);

        // Verify persisted provider_config.json kept maxOutputTokens=128000 from zcode-builtin.json (not hardcoded 8192).
        var rawConfig = JsonNode.Parse(File.ReadAllText(paths.ProviderConfigPath)) as JsonObject;
        var rule = rawConfig?["config"]?["modelConfigRules"]?["providerModelRules"]?[0] as JsonObject;
        Assert.Equal(128_000, rule?["config"]?["optionSpecs"]?["maxOutputTokens"]?["max"]?.GetValue<long>());

        // Verify provider.resolveModelConfig RPC handler round-trip.
        var bus = new HostEventBus();
        var dispatcher = new InProcessHostDispatcher(bus);
        new ProviderHandlers(store).RegisterAll(dispatcher);
        await using var rpc = new RpcClient(new InProcessHostTransport(dispatcher, bus));
        await rpc.StartAsync();

        var rpcDoc = (await rpc.RequestRawAsync(
            DomainProtocol.Methods.ProviderResolveModelConfig,
            JsonDocument.Parse("""{"modelId":"GLM-5.2","apiType":"anthropic-messages"}""").RootElement.Clone()))!.Value;
        Assert.True(rpcDoc.GetProperty("matchedSmartConfig").GetBoolean());
        Assert.Equal(1_000_000, rpcDoc.GetProperty("contextWindow").GetInt64());
        Assert.Equal(64_000, rpcDoc.GetProperty("maxOutputTokens").GetInt64());
    }

    [Fact]
    public void SaveProvider_preserves_custom_model_fields_and_deduplicates_duplicate_ids_and_guards_overflow()
    {
        var builtinPath = WriteSampleBuiltin();
        var paths = new ZCodePaths(homeDir: _tempDir);
        var creds = CredentialStore.Resolve(paths);
        var store = new ProviderConfigStore(paths, creds, builtinCatalog: new BuiltinModelRuleCatalog(() => builtinPath));

        // Huge floating-point context_length must not overflow into negative long.
        var parsed = ProviderConfigStore.ParseModelsResponseWithMetadata(
            """{"data":[{"id":"overflow-model","context_length":1e30}]}""");
        Assert.Null(Assert.Single(parsed).ContextWindow);

        var initial = store.SaveProvider(JsonDocument.Parse("""
        {
          "providerName": "Custom Keep",
          "baseUrl": "https://api.example.com/v1",
          "apiType": "openai-chat-completions",
          "models": [
            { "modelId": "gpt-5.4", "enabled": true },
            { "modelId": "gpt-5.4", "enabled": true }
          ]
        }
        """).RootElement.Clone());

        // Inject a user-customized displayName & supportsPdf into provider_config.json, then re-save.
        var cfgRoot = JsonNode.Parse(File.ReadAllText(paths.ProviderConfigPath))!.AsObject();
        var rules = cfgRoot["config"]!["modelConfigRules"]!["providerModelRules"]!.AsArray();
        Assert.Single(rules); // deduplicated on save
        rules[0]!["config"]!["displayName"] = "My Custom GPT";
        rules[0]!["config"]!["properties"]!["inputFormat"]!["supportsPdf"] = true;
        File.WriteAllText(paths.ProviderConfigPath, cfgRoot.ToJsonString());

        var resaved = store.SaveProvider(JsonDocument.Parse($$"""
        {
          "providerId": "{{initial.ProviderId}}",
          "providerName": "Custom Keep",
          "baseUrl": "https://api.example.com/v1",
          "apiType": "openai-chat-completions",
          "models": [
            { "modelId": "gpt-5.4", "contextWindow": 512000, "supportsVision": false, "enabled": true }
          ]
        }
        """).RootElement.Clone());

        var model = Assert.Single(resaved.Models);
        Assert.Equal("My Custom GPT", model.DisplayName);
        Assert.Equal(512_000, model.ContextWindow);
        Assert.False(model.SupportsVision);

        var afterRoot = JsonNode.Parse(File.ReadAllText(paths.ProviderConfigPath))!.AsObject();
        var afterRule = afterRoot["config"]!["modelConfigRules"]!["providerModelRules"]![0]!;
        Assert.Null(afterRule["config"]!["displayName"]);
        Assert.True(afterRule["config"]!["properties"]!["inputFormat"]!["supportsPdf"]!.GetValue<bool>());
    }

    [Fact]
    public void ProviderConfigStore_and_ModelHandlers_attach_reasoningLevel_for_personal_models()
    {
        var path = Path.Combine(_tempDir, "zcode-builtin-reasoning.json");
        File.WriteAllText(path, """
        {
          "schemaVersion": 1,
          "config": {
            "modelConfigRules": {
              "modelRules": [
                {
                  "modelMatch": ".*deepseek-v4[.-]1-flash.*",
                  "config": {
                    "properties": { "contextWindow": 200000 },
                    "optionSpecs": {
                      "reasoningLevel": { "values": ["disabled", "low", "high", "max"] }
                    }
                  }
                }
              ]
            }
          }
        }
        """, Encoding.UTF8);

        var paths = new ZCodePaths(homeDir: _tempDir);
        var creds = CredentialStore.Resolve(paths);
        var store = new ProviderConfigStore(paths, creds, builtinCatalog: new BuiltinModelRuleCatalog(() => path));
        var saved = store.SaveProvider(JsonDocument.Parse("""
        {
          "providerName": "MyGateway",
          "baseUrl": "https://api.example.com/v1",
          "apiType": "openai-chat-completions",
          "models": [{ "modelId": "auto/deepseek-v4.1-flash", "enabled": true }]
        }
        """).RootElement.Clone());

        Assert.Equal("max", store.ResolveDefaultReasoningLevel(saved.ProviderId, "auto/deepseek-v4.1-flash"));

        var model = Assert.Single(saved.Models);
        Assert.NotNull(model.ReasoningLevels);
        Assert.Equal(["disabled", "low", "high", "max"], model.ReasoningLevels!);

        var handlers = new ModelHandlers(null!, null!, store, null!);
        var view = handlers.BuildModelView(agentModelSettings: null, requested: null, includeDisabled: false);
        var eff = view["effectiveSelection"] as JsonObject;
        Assert.NotNull(eff);
        Assert.Equal("max", eff!["options"]?["reasoningLevel"]?.GetValue<string>());
    }

    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }
}
