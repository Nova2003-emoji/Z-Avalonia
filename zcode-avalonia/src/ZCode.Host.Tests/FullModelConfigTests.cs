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

/// <summary>
/// Hand-feel batch 2: the full model capability surface (display name, output cap, reasoning levels,
/// modalities, tool/JSON/web-search/mid-system flags) must round-trip through provider.save and
/// provider.list while partial updates never clobber the saved reasoningLevel.map or
/// requiresMfjsToolSchema.
/// </summary>
public sealed class FullModelConfigTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "zcode-full-model-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void SaveProvider_round_trips_every_full_model_field()
    {
        var store = CreateStore(out var paths);

        var saved = store.SaveProvider(JsonDocument.Parse("""
        {
          "providerName": "Full Config",
          "baseUrl": "https://api.example.com/v1",
          "apiType": "openai-chat-completions",
          "models": [
            {
              "modelId": "vision-pro",
              "contextWindow": 512000,
              "displayName": "Vision Pro",
              "maxOutputTokens": 64000,
              "reasoningLevels": ["disabled", "low", "high", "max"],
              "supportsVision": true,
              "supportsPdf": true,
              "supportsAudio": true,
              "supportsVideo": true,
              "supportsToolCall": true,
              "supportsJsonSchemaOutput": true,
              "supportsNativeWebSearch": true,
              "supportsMidConversationSystem": false
            }
          ]
        }
        """).RootElement.Clone());

        var model = Assert.Single(saved.Models);
        Assert.Equal("vision-pro", model.ModelId);
        Assert.Equal("Vision Pro", model.DisplayName);
        Assert.Equal(512_000, model.ContextWindow);
        Assert.Equal(64_000, model.MaxOutputTokens);
        Assert.Equal(["disabled", "low", "high", "max"], model.ReasoningLevels!);
        Assert.True(model.SupportsVision);
        Assert.True(model.SupportsPdf);
        Assert.True(model.SupportsAudio);
        Assert.True(model.SupportsVideo);
        Assert.True(model.SupportsToolCall);
        Assert.True(model.SupportsJsonSchemaOutput);
        Assert.True(model.SupportsNativeWebSearch);
        Assert.False(model.SupportsMidConversationSystem);

        // Re-read from disk (fresh store, same home) to prove the summary comes from persisted JSON.
        var rereadPaths = new ZCodePaths(homeDir: paths.HomeDir);
        var reread = new ProviderConfigStore(rereadPaths, CredentialStore.Resolve(rereadPaths),
            builtinCatalog: new BuiltinModelRuleCatalog(() => null))
            .ListProviders().Providers.Single(p => p.ProviderId == saved.ProviderId);
        var again = Assert.Single(reread.Models);
        Assert.Equal("Vision Pro", again.DisplayName);
        Assert.Equal(64_000, again.MaxOutputTokens);
        Assert.Equal(["disabled", "low", "high", "max"], again.ReasoningLevels!);
        Assert.True(again.SupportsPdf);
        Assert.True(again.SupportsAudio);
        Assert.True(again.SupportsVideo);
        Assert.True(again.SupportsToolCall);
        Assert.True(again.SupportsJsonSchemaOutput);
        Assert.True(again.SupportsNativeWebSearch);
        Assert.False(again.SupportsMidConversationSystem);

        // Official @zcode/shared/model-config `modelConfigDataSchema` is `.strict()` and forbids
        // `displayName` inside provider_config.json; custom labels persist in avalonia-model-labels.json.
        var rule = ReadModelRule(paths, saved.ProviderId);
        Assert.Null(rule["displayName"]);
        Assert.Equal(64_000, rule["optionSpecs"]!["maxOutputTokens"]!["max"]!.GetValue<long>());
        Assert.True(rule["properties"]!["inputFormat"]!["supportsPdf"]!.GetValue<bool>());
        Assert.False(rule["properties"]!["supportsMidConversationSystem"]!.GetValue<bool>());
    }

    [Fact]
    public void Startup_auto_heals_legacy_displayName_out_of_provider_config_json_into_sidecar()
    {
        var paths = new ZCodePaths(homeDir: Path.Combine(_tempDir, "heal"));
        Directory.CreateDirectory(Path.GetDirectoryName(paths.ProviderConfigPath)!);
        File.WriteAllText(paths.ProviderConfigPath, """
        {
          "schemaVersion": 1,
          "config": {
            "providerOrder": ["provider-legacy"],
            "providerConfigRules": {
              "providerRules": [
                {
                  "providerId": "provider-legacy",
                  "providerName": "Legacy",
                  "enabled": true,
                  "config": {
                    "group": "standard-personal",
                    "access": { "type": "api-key", "apiKey": "test-key" },
                    "api": { "type": "openai-chat-completions", "baseUrl": "https://api.example.com/v1" },
                    "personalModelIds": ["auto/deepseek-v4.1-flash"],
                    "modelOrder": ["auto/deepseek-v4.1-flash"]
                  }
                }
              ]
            },
            "modelConfigRules": {
              "providerModelRules": [
                {
                  "providerId": "provider-legacy",
                  "modelId": "auto/deepseek-v4.1-flash",
                  "config": {
                    "enabled": true,
                    "displayName": "DeepSeek V4.1 Flash",
                    "properties": { "contextWindow": 1000000 }
                  }
                }
              ]
            }
          }
        }
        """, Encoding.UTF8);

        using var store = new ProviderConfigStore(paths, CredentialStore.Resolve(paths),
            builtinCatalog: new BuiltinModelRuleCatalog(() => null));

        // Legacy displayName must be stripped from provider_config.json and manualProviderModelRules added.
        var healedRoot = JsonNode.Parse(File.ReadAllText(paths.ProviderConfigPath))!.AsObject();
        var mcr = healedRoot["config"]!["modelConfigRules"]!.AsObject();
        Assert.IsType<JsonArray>(mcr["manualProviderModelRules"]);
        var ruleCfg = mcr["providerModelRules"]![0]!["config"]!.AsObject();
        Assert.Null(ruleCfg["displayName"]);

        // Yet ListProviders still surfaces the migrated custom label from avalonia-model-labels.json.
        var (providers, _) = store.ListProviders();
        var model = Assert.Single(Assert.Single(providers).Models);
        Assert.Equal("DeepSeek V4.1 Flash", model.DisplayName);
    }

    [Fact]
    public void Partial_update_preserves_reasoningLevel_map_and_requiresMfjsToolSchema()
    {
        var store = CreateStore(out var paths);
        var saved = store.SaveProvider(JsonDocument.Parse("""
        {
          "providerName": "Partial",
          "baseUrl": "https://api.anthropic.com/v1",
          "apiType": "anthropic-messages",
          "models": [{ "modelId": "claude-x", "enabled": true }]
        }
        """).RootElement.Clone());

        // Simulate a user/built-in rule carrying the wire-protocol mapping and a tool-schema flag.
        var root = JsonNode.Parse(File.ReadAllText(paths.ProviderConfigPath))!.AsObject();
        var ruleConfig = root["config"]!["modelConfigRules"]!["providerModelRules"]![0]!["config"]!.AsObject();
        ruleConfig["optionSpecs"]!["reasoningLevel"]!["map"] = "{\"thinking\": {\"type\": reasoningLevel}}";
        ruleConfig["properties"]!["requiresMfjsToolSchema"] = true;
        ruleConfig["optionSpecs"]!["reasoningLevel"]!["values"] = new JsonArray("off", "on");
        File.WriteAllText(paths.ProviderConfigPath, root.ToJsonString());

        // Update only the output cap and PDF flag: the map & tool-schema flag must survive verbatim.
        store.SaveProvider(JsonDocument.Parse($$"""
        {
          "providerId": "{{saved.ProviderId}}",
          "providerName": "Partial",
          "baseUrl": "https://api.anthropic.com/v1",
          "apiType": "anthropic-messages",
          "models": [
            { "modelId": "claude-x", "maxOutputTokens": 32000, "supportsPdf": true, "enabled": true }
          ]
        }
        """).RootElement.Clone());

        var rule = ReadModelRule(paths, saved.ProviderId);
        Assert.Equal("{\"thinking\": {\"type\": reasoningLevel}}",
            rule["optionSpecs"]!["reasoningLevel"]!["map"]!.GetValue<string>());
        Assert.True(rule["properties"]!["requiresMfjsToolSchema"]!.GetValue<bool>());
        Assert.Equal(32_000, rule["optionSpecs"]!["maxOutputTokens"]!["max"]!.GetValue<long>());
        Assert.True(rule["properties"]!["inputFormat"]!["supportsPdf"]!.GetValue<bool>());
        Assert.Equal(["off", "on"], rule["optionSpecs"]!["reasoningLevel"]!["values"]!
            .AsArray().Select(n => n!.GetValue<string>()).ToArray());

        // Now replace the reasoning list: values change, map still preserved.
        var updated = store.SaveProvider(JsonDocument.Parse($$"""
        {
          "providerId": "{{saved.ProviderId}}",
          "providerName": "Partial",
          "baseUrl": "https://api.anthropic.com/v1",
          "apiType": "anthropic-messages",
          "models": [
            { "modelId": "claude-x", "reasoningLevels": ["low", "high", "max"], "enabled": true }
          ]
        }
        """).RootElement.Clone());
        var model = Assert.Single(updated.Models);
        Assert.Equal(["low", "high", "max"], model.ReasoningLevels!);
        rule = ReadModelRule(paths, saved.ProviderId);
        Assert.Equal("{\"thinking\": {\"type\": reasoningLevel}}",
            rule["optionSpecs"]!["reasoningLevel"]!["map"]!.GetValue<string>());
        Assert.Equal(32_000, rule["optionSpecs"]!["maxOutputTokens"]!["max"]!.GetValue<long>());
    }

    [Fact]
    public void Display_name_and_capabilities_fall_back_to_smart_config_when_unset()
    {
        var builtinPath = Path.Combine(_tempDir, "zcode-builtin-full.json");
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(builtinPath, """
        {
          "schemaVersion": 1,
          "config": {
            "modelConfigRules": {
              "modelRules": [
                {
                  "modelMatch": ".*gemini-ultra.*",
                  "config": {
                    "displayName": "Gemini Ultra",
                    "properties": {
                      "contextWindow": 2000000,
                      "inputFormat": { "supportsImage": true, "supportsPdf": true, "supportsVideo": true },
                      "supportsToolCall": true,
                      "supportsNativeWebSearch": true
                    },
                    "optionSpecs": {
                      "maxOutputTokens": { "max": 65536 },
                      "reasoningLevel": { "values": ["low", "high"] }
                    }
                  }
                }
              ]
            }
          }
        }
        """, Encoding.UTF8);

        var paths = new ZCodePaths(homeDir: _tempDir);
        var store = new ProviderConfigStore(paths, CredentialStore.Resolve(paths),
            builtinCatalog: new BuiltinModelRuleCatalog(() => builtinPath));

        var saved = store.SaveProvider(JsonDocument.Parse("""
        {
          "providerName": "Smart",
          "baseUrl": "https://api.example.com/v1",
          "models": [{ "modelId": "gemini-ultra-1", "enabled": true }]
        }
        """).RootElement.Clone());

        var model = Assert.Single(saved.Models);
        Assert.True(model.MatchedSmartConfig);
        Assert.Equal("Gemini Ultra", model.DisplayName);
        Assert.Equal(65_536, model.MaxOutputTokens);
        Assert.Equal(["low", "high"], model.ReasoningLevels!);
        Assert.True(model.SupportsPdf);
        Assert.True(model.SupportsVideo);
        Assert.False(model.SupportsAudio);
        Assert.True(model.SupportsToolCall);
        Assert.True(model.SupportsNativeWebSearch);
    }

    [Fact]
    public async Task Provider_handlers_emit_full_capabilities_for_list_resolve_and_list_models()
    {
        var builtinPath = Path.Combine(_tempDir, "zcode-builtin-handlers.json");
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(builtinPath, """
        {
          "schemaVersion": 1,
          "config": {
            "modelConfigRules": {
              "modelRules": [
                {
                  "modelMatch": ".*handled-model.*",
                  "config": {
                    "properties": {
                      "contextWindow": 300000,
                      "inputFormat": { "supportsPdf": true }
                    },
                    "optionSpecs": {
                      "maxOutputTokens": { "max": 32000 },
                      "reasoningLevel": { "values": ["low", "max"] }
                    }
                  }
                }
              ]
            }
          }
        }
        """, Encoding.UTF8);

        var paths = new ZCodePaths(homeDir: _tempDir);
        var store = new ProviderConfigStore(paths, CredentialStore.Resolve(paths),
            builtinCatalog: new BuiltinModelRuleCatalog(() => builtinPath));
        store.SaveProvider(JsonDocument.Parse("""
        {
          "providerName": "Handled",
          "baseUrl": "https://api.example.com/v1",
          "models": [{ "modelId": "handled-model", "displayName": "Handled", "enabled": true }]
        }
        """).RootElement.Clone());

        var bus = new HostEventBus();
        var dispatcher = new InProcessHostDispatcher(bus);
        new ProviderHandlers(store).RegisterAll(dispatcher);
        await using var rpc = new RpcClient(new InProcessHostTransport(dispatcher, bus));
        await rpc.StartAsync();

        var listDoc = (await rpc.RequestRawAsync(DomainProtocol.Methods.ProviderList,
            JsonDocument.Parse("{}").RootElement.Clone()))!.Value;
        var modelJson = listDoc.GetProperty("providers")[0].GetProperty("models")[0];
        Assert.Equal("Handled", modelJson.GetProperty("displayName").GetString());
        Assert.Equal(32000, modelJson.GetProperty("maxOutputTokens").GetInt64());
        Assert.True(modelJson.GetProperty("supportsPdf").GetBoolean());
        Assert.True(modelJson.TryGetProperty("supportsMidConversationSystem", out _));
        Assert.Equal("low", modelJson.GetProperty("reasoningLevels")[0].GetString());

        var resolveDoc = (await rpc.RequestRawAsync(
            DomainProtocol.Methods.ProviderResolveModelConfig,
            JsonDocument.Parse("""{"modelId":"handled-model","apiType":"openai-chat-completions"}""").RootElement.Clone()))!.Value;
        Assert.Equal("handled-model", resolveDoc.GetProperty("modelId").GetString());
        Assert.Equal(32000, resolveDoc.GetProperty("maxOutputTokens").GetInt64());
        Assert.True(resolveDoc.GetProperty("supportsPdf").GetBoolean());
        Assert.True(resolveDoc.TryGetProperty("supportsJsonSchemaOutput", out _));
        Assert.Equal("max", resolveDoc.GetProperty("reasoningLevels")[1].GetString());
    }

    private static ProviderConfigStore CreateStore(out ZCodePaths paths)
    {
        paths = new ZCodePaths(homeDir: Path.Combine(Path.GetTempPath(),
            "zcode-full-model-" + Guid.NewGuid().ToString("N")));
        return new ProviderConfigStore(paths, CredentialStore.Resolve(paths),
            builtinCatalog: new BuiltinModelRuleCatalog(() => null));
    }

    private static JsonObject ReadModelRule(ZCodePaths paths, string providerId)
    {
        var root = JsonNode.Parse(File.ReadAllText(paths.ProviderConfigPath))!.AsObject();
        foreach (var item in root["config"]!["modelConfigRules"]!["providerModelRules"]!.AsArray())
        {
            if (item is JsonObject rule && rule["providerId"]?.GetValue<string>() == providerId)
            {
                return rule["config"]!.AsObject();
            }
        }
        throw new InvalidOperationException("model rule not found");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
    }
}
