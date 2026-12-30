using System.Net;
using System.Net.Http.Headers;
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
/// Offline coverage for the models.dev smart catalog, its disk cache / ETag lifecycle, the
/// builtin-vs-models.dev merge priority, <see cref="ProviderConfigStore.BuildModelsUrl"/>, and the
/// <c>provider.refreshModelsCatalog</c> RPC. No real network requests are ever made: every test
/// injects a fake <see cref="HttpMessageHandler"/> and a temp cache directory.
/// </summary>
public sealed class ModelsDevCatalogTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "zcode-models-dev-" + Guid.NewGuid().ToString("N"));

    private static readonly DateTimeOffset FixedNow = new(2026, 12, 29, 8, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// A realistic subset of <c>https://models.dev/api.json</c>: direct providers (deepseek, openai,
    /// anthropic), a canonical variant id with a date suffix, and a gateway/aggregator (openrouter).
    /// </summary>
    private const string SampleCatalog = """
    {
      "deepseek": {
        "id": "deepseek",
        "name": "DeepSeek",
        "api": "https://api.deepseek.com",
        "models": {
          "deepseek-v4-flash": {
            "id": "deepseek-v4-flash",
            "name": "DeepSeek V4 Flash",
            "canonical_model_id": "deepseek/deepseek-v4-flash",
            "reasoning": true,
            "reasoning_options": [
              { "type": "toggle" },
              { "type": "effort", "values": ["low", "high", "max"] }
            ],
            "tool_call": true,
            "structured_output": true,
            "modalities": { "input": ["text", "image", "pdf"], "output": ["text"] },
            "limit": { "context": 1048576, "output": 393216 }
          },
          "deepseek-v4.1-flash-1214": {
            "id": "deepseek-v4.1-flash-1214",
            "name": "DeepSeek V4.1 Flash (1214)",
            "canonical_model_id": "deepseek/deepseek-v4.1-flash-1214",
            "reasoning": true,
            "tool_call": true,
            "structured_output": true,
            "modalities": { "input": ["text"], "output": ["text"] },
            "limit": { "context": 524288, "output": 65536 }
          }
        }
      },
      "openai": {
        "id": "openai",
        "name": "OpenAI",
        "api": "https://api.openai.com/v1",
        "models": {
          "gpt-5.4": {
            "id": "gpt-5.4",
            "name": "GPT-5.4",
            "canonical_model_id": "openai/gpt-5.4",
            "reasoning": true,
            "tool_call": true,
            "structured_output": true,
            "modalities": { "input": ["text", "image", "pdf", "audio"], "output": ["text"] },
            "limit": { "context": 1050000, "output": 128000 }
          }
        }
      },
      "anthropic": {
        "id": "anthropic",
        "name": "Anthropic",
        "api": "https://api.anthropic.com",
        "models": {
          "claude-sonnet-4-6": {
            "id": "claude-sonnet-4-6",
            "name": "Claude Sonnet 4.6",
            "canonical_model_id": "anthropic/claude-sonnet-4-6",
            "reasoning": true,
            "tool_call": true,
            "structured_output": false,
            "modalities": { "input": ["text", "image"], "output": ["text"] },
            "limit": { "context": 1000000, "output": 64000 }
          }
        }
      },
      "openrouter": {
        "id": "openrouter",
        "name": "OpenRouter",
        "api": "https://openrouter.ai/api/v1",
        "models": {
          "deepseek-v4-flash": {
            "id": "deepseek-v4-flash-openrouter",
            "name": "DeepSeek V4 Flash (via OpenRouter)",
            "canonical_model_id": "deepseek/deepseek-v4-flash",
            "modalities": { "input": ["text"], "output": ["text"] },
            "limit": { "context": 64000, "output": 8192 }
          },
          "gpt-5.4": {
            "id": "gpt-5.4",
            "name": "GPT-5.4 (via OpenRouter)",
            "canonical_model_id": "openai/gpt-5.4",
            "modalities": { "input": ["text", "image"], "output": ["text"] },
            "limit": { "context": 400000, "output": 32000 }
          }
        }
      }
    }
    """;

    /// <summary>Catalog whose only date-suffixed id appears under TWO distinct names → ambiguous.</summary>
    private const string AmbiguousCatalog = """
    {
      "vendor-a": {
        "id": "vendor-a",
        "name": "Vendor A",
        "models": {
          "search-2026": { "id": "search-2026", "name": "Search 2026" },
          "search-1026": { "id": "search-1026", "name": "Search Oct 2026" }
        }
      }
    }
    """;

    private string CacheDir => Path.Combine(_tempDir, "cache");

    private string DataPath => Path.Combine(CacheDir, ModelsDevCatalog.CacheFileName);

    private string MetaPath => Path.Combine(CacheDir, ModelsDevCatalog.MetaFileName);

    // ── Parsing & field extraction ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task EnsureFresh_parses_sample_catalog_and_extracts_metadata_fields()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.OK, SampleCatalog, etag: "\"v1\"");
        var catalog = CreateCatalog(handler);

        var result = await catalog.EnsureFreshAsync(forceRefresh: true);

        Assert.True(result.Success);
        Assert.False(result.FromCache);
        Assert.Equal(4, result.ProviderCount);
        Assert.Equal(6, result.ModelCount);
        Assert.Equal(FixedNow, result.FetchedAtUtc);

        var flash = catalog.Resolve("deepseek-v4-flash", "https://api.deepseek.com", "DeepSeek");
        Assert.NotNull(flash);
        Assert.Equal("deepseek", flash!.ProviderSlug);
        Assert.Equal("DeepSeek V4 Flash", flash.DisplayName);
        Assert.Equal(1_048_576, flash.ContextWindow);
        Assert.Equal(393_216, flash.MaxOutputTokens);
        Assert.True(flash.SupportsVision);
        Assert.True(flash.SupportsPdf);
        Assert.False(flash.SupportsAudio);
        Assert.False(flash.SupportsVideo);
        Assert.True(flash.SupportsToolCall);
        Assert.True(flash.SupportsJsonSchemaOutput);
        Assert.True(flash.SupportsReasoning);
        Assert.NotNull(flash.ReasoningLevels);
        Assert.Contains("low", flash.ReasoningLevels!);
        Assert.Contains("high", flash.ReasoningLevels!);
        Assert.Contains("max", flash.ReasoningLevels!);

        var gpt = catalog.Resolve("gpt-5.4", "https://api.openai.com/v1", null);
        Assert.NotNull(gpt);
        Assert.True(gpt!.SupportsVision);
        Assert.True(gpt.SupportsPdf);
        Assert.True(gpt.SupportsAudio);
        Assert.Equal(1_050_000, gpt.ContextWindow);
    }

    [Fact]
    public void ToConfigJsonObject_emits_clean_model_config_without_reasoning_wire_map()
    {
        var entry = new ModelsDevModelEntry(
            "deepseek-v4-flash", "DeepSeek V4 Flash", "deepseek", 1_048_576, 393_216,
            SupportsVision: true, SupportsPdf: true, SupportsAudio: false, SupportsVideo: false,
            SupportsToolCall: true, SupportsJsonSchemaOutput: true, SupportsReasoning: true,
            ReasoningLevels: ["low", "high", "max"]);

        var config = entry.ToConfigJsonObject();

        // Official modelConfigDataSchema.strict() forbids displayName inside provider_config.json.
        Assert.Null(config["displayName"]);
        Assert.Equal(1_048_576, config["properties"]?["contextWindow"]?.GetValue<long>());
        Assert.True(config["properties"]?["inputFormat"]?["supportsText"]?.GetValue<bool>());
        Assert.True(config["properties"]?["inputFormat"]?["supportsImage"]?.GetValue<bool>());
        Assert.True(config["properties"]?["inputFormat"]?["supportsPdf"]?.GetValue<bool>());
        Assert.True(config["properties"]?["supportsToolCall"]?.GetValue<bool>());
        Assert.True(config["properties"]?["supportsJsonSchemaOutput"]?.GetValue<bool>());
        Assert.Equal(393_216, config["optionSpecs"]?["maxOutputTokens"]?["max"]?.GetValue<long>());

        // The agent wire map is owned by zcode-builtin.json only.
        Assert.Null(config["optionSpecs"]?["reasoningLevel"]);
    }

    [Fact]
    public void Resolve_before_any_refresh_or_cache_returns_null_without_network()
    {
        // No cache on disk and nothing warmed: Resolve must stay a pure, non-blocking miss.
        var catalog = CreateCatalog(new ScriptedHandler());

        Assert.Null(catalog.Resolve("deepseek-v4-flash", "https://api.deepseek.com", "DeepSeek"));
        Assert.Equal(0, catalog.ProviderCount);
        Assert.Equal(0, catalog.ModelCount);
    }

    // ── Resolution precedence ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Resolve_prefers_provider_hint_over_canonical_and_aggregator()
    {
        var catalog = await LoadSampleAsync();

        // openrouter also ships a bare "deepseek-v4-flash", but the api.deepseek.com hint wins.
        var hinted = catalog.Resolve("deepseek-v4-flash", "https://api.deepseek.com", null);
        Assert.NotNull(hinted);
        Assert.Equal("deepseek", hinted!.ProviderSlug);
        Assert.Equal(1_048_576, hinted.ContextWindow);

        // No hint → exact bare id, direct provider ranked ahead of the openrouter aggregator.
        var bare = catalog.Resolve("deepseek-v4-flash", null, null);
        Assert.NotNull(bare);
        Assert.Equal("deepseek", bare!.ProviderSlug);
    }

    [Fact]
    public async Task Resolve_matches_exact_canonical_model_id()
    {
        var catalog = await LoadSampleAsync();

        var byCanonical = catalog.Resolve("openai/gpt-5.4", null, null);
        Assert.NotNull(byCanonical);
        Assert.Equal("openai", byCanonical!.ProviderSlug);
        Assert.Equal("gpt-5.4", byCanonical.ModelId);

        var byDeepseekCanonical = catalog.Resolve("deepseek/deepseek-v4.1-flash-1214");
        Assert.NotNull(byDeepseekCanonical);
        Assert.Equal("deepseek-v4.1-flash-1214", byDeepseekCanonical!.ModelId);

        // Canonical resolution is case-insensitive.
        var upper = catalog.Resolve("ANTHROPIC/Claude-Sonnet-4-6");
        Assert.NotNull(upper);
        Assert.Equal("claude-sonnet-4-6", upper!.ModelId);
        Assert.Equal("anthropic", upper.ProviderSlug);
    }

    [Fact]
    public async Task Resolve_strips_gateway_prefixes()
    {
        var catalog = await LoadSampleAsync();

        // "auto/deepseek-v4.1-flash" → strip unknown first segment → rest resolves exactly.
        var auto = catalog.Resolve("auto/deepseek-v4.1-flash");
        Assert.NotNull(auto);
        Assert.Equal("deepseek-v4.1-flash-1214", auto!.ModelId);

        // "deepseek/deepseek-v4.1-flash" → first segment IS a known provider slug → (slug, rest).
        var qualified = catalog.Resolve("deepseek/deepseek-v4.1-flash");
        Assert.NotNull(qualified);
        Assert.Equal("deepseek-v4.1-flash-1214", qualified!.ModelId);

        // "openai/gpt-5.4" → exact canonical.
        var gpt = catalog.Resolve("router/openai/gpt-5.4");
        Assert.NotNull(gpt);
        Assert.Equal("gpt-5.4", gpt!.ModelId);
    }

    [Fact]
    public async Task Resolve_date_suffix_fallback_is_unambiguous_only()
    {
        var catalog = await LoadSampleAsync();

        // "deepseek-v4.1-flash" → unique "deepseek-v4.1-flash-1214".
        var flash = catalog.Resolve("deepseek-v4.1-flash");
        Assert.NotNull(flash);
        Assert.Equal("deepseek-v4.1-flash-1214", flash!.ModelId);

        // Already-date-suffixed queries still resolve (stripping the suffix then matching the full id).
        var dated = catalog.Resolve("deepseek-v4.1-flash-1214");
        Assert.NotNull(dated);
        Assert.Equal("deepseek-v4.1-flash-1214", dated!.ModelId);

        // No false matches on unknown IDs: never a wildcard/substring lookup.
        Assert.Null(catalog.Resolve("deepseek-v4"));
        Assert.Null(catalog.Resolve("v4-flash"));
        Assert.Null(catalog.Resolve("totally-unknown-model-9000"));
        Assert.Null(catalog.Resolve(null));
        Assert.Null(catalog.Resolve("   "));
    }

    [Fact]
    public async Task Resolve_date_suffix_refuses_ambiguous_matches()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.OK, AmbiguousCatalog);
        var catalog = CreateCatalog(handler);
        var result = await catalog.EnsureFreshAsync(forceRefresh: true);
        Assert.True(result.Success);

        // "search" + suffix could be -2026 or -1026 → ambiguous → null.
        Assert.Null(catalog.Resolve("search"));
        // Exact still resolves.
        Assert.NotNull(catalog.Resolve("search-2026"));
    }

    [Fact]
    public async Task Resolve_ignores_corrupt_cache_cleanly()
    {
        Directory.CreateDirectory(CacheDir);
        File.WriteAllText(DataPath, "{ this is not json");
        File.WriteAllText(MetaPath, "not json either");

        var catalog = CreateCatalog(new ScriptedHandler());

        Assert.Null(catalog.Resolve("gpt-5.4"));
        var result = await catalog.EnsureFreshAsync(forceRefresh: false);
        // Corrupt cache + offline endpoint → graceful failure, never a throw.
        Assert.False(result.Success);
        Assert.NotNull(result.Message);
    }

    // ── Cache lifecycle ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task EnsureFresh_reuses_disk_cache_within_ttl_without_http()
    {
        var writer = new ScriptedHandler();
        writer.Enqueue(HttpStatusCode.OK, SampleCatalog, etag: "\"v1\"");
        var first = CreateCatalog(writer);
        Assert.True((await first.EnsureFreshAsync(forceRefresh: true)).Success);
        Assert.Equal(1, writer.CallCount);

        // New instance, one hour later, same cache dir: must NOT hit the network.
        var readerHandler = new ScriptedHandler();
        var reader = CreateCatalog(readerHandler, now: FixedNow.AddHours(1));
        var result = await reader.EnsureFreshAsync(forceRefresh: false);

        Assert.True(result.Success);
        Assert.True(result.FromCache);
        Assert.Equal(0, readerHandler.CallCount);
        Assert.Equal(4, result.ProviderCount);
        Assert.Equal(6, result.ModelCount);

        // The meta file exposes the fetched timestamp for the UI.
        var meta = JsonNode.Parse(File.ReadAllText(MetaPath))!;
        Assert.Equal(FixedNow, DateTimeOffset.Parse(meta["fetchedAtUtc"]!.GetValue<string>()));
        Assert.Equal("\"v1\"", meta["etag"]!.GetValue<string>());
    }

    [Fact]
    public async Task EnsureFresh_does_not_revalidate_after_ttl_expiry_when_cached_fresh()
    {
        // Sanity for the TTL boundary: 23h59m is still fresh; 25h is not.
        var writer = new ScriptedHandler();
        writer.Enqueue(HttpStatusCode.OK, SampleCatalog);
        await CreateCatalog(writer).EnsureFreshAsync(forceRefresh: true);

        var stillFresh = CreateCatalog(new ScriptedHandler(), now: FixedNow.AddHours(23).AddMinutes(59));
        Assert.True((await stillFresh.EnsureFreshAsync(forceRefresh: false)).FromCache);

        var expiredHandler = new ScriptedHandler();
        expiredHandler.Enqueue(HttpStatusCode.OK, SampleCatalog);
        var expired = CreateCatalog(expiredHandler, now: FixedNow.AddHours(25));
        var result = await expired.EnsureFreshAsync(forceRefresh: false);
        Assert.True(result.Success);
        Assert.False(result.FromCache);
        Assert.Equal(1, expiredHandler.CallCount);
    }

    [Fact]
    public async Task EnsureFresh_sends_if_none_match_and_handles_304_as_cache_hit()
    {
        var writer = new ScriptedHandler();
        writer.Enqueue(HttpStatusCode.OK, SampleCatalog, etag: "W/\"etag-abc\"");
        await CreateCatalog(writer).EnsureFreshAsync(forceRefresh: true);

        const string correctBody = "correct";
        var revalidate = new ScriptedHandler();
        revalidate.Enqueue(HttpStatusCode.NotModified, correctBody);
        var later = FixedNow.AddHours(30);
        var catalog = CreateCatalog(revalidate, now: later);

        var result = await catalog.EnsureFreshAsync(forceRefresh: true);

        Assert.True(result.Success);
        Assert.True(result.FromCache);
        Assert.Equal(1, revalidate.CallCount);
        Assert.Equal("W/\"etag-abc\"", revalidate.LastIfNoneMatch);
        // A 304 must not rewrite the cached payload.
        Assert.Contains("deepseek-v4.1-flash-1214", File.ReadAllText(DataPath));

        // fetchedAt is refreshed on 304 so the TTL window restarts.
        var meta = JsonNode.Parse(File.ReadAllText(MetaPath))!;
        Assert.Equal(later, DateTimeOffset.Parse(meta["fetchedAtUtc"]!.GetValue<string>()));

        // And the in-memory snapshot is re-loaded from disk.
        Assert.NotNull(catalog.Resolve("gpt-5.4", "https://api.openai.com/v1"));
    }

    [Fact]
    public async Task EnsureFresh_200_ok_updates_cache_atomically()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.OK, SampleCatalog, etag: "\"old\"");
        var catalog = CreateCatalog(handler);
        await catalog.EnsureFreshAsync(forceRefresh: true);
        Assert.Equal("\"old\"", JsonNode.Parse(File.ReadAllText(MetaPath))!["etag"]!.GetValue<string>());

        var updatedCatalog = SampleCatalog.Replace("\"DeepSeek V4 Flash\"", "\"DeepSeek V4 Flash (2026)\"");
        var handler2 = new ScriptedHandler();
        handler2.Enqueue(HttpStatusCode.OK, updatedCatalog, etag: "\"new\"");
        var catalog2 = CreateCatalog(handler2, now: FixedNow.AddDays(2));
        var result = await catalog2.EnsureFreshAsync(forceRefresh: true);

        Assert.True(result.Success);
        Assert.False(result.FromCache);
        // Revalidation still advertised the previous ETag.
        Assert.Equal("\"old\"", handler2.LastIfNoneMatch);
        Assert.Equal("\"new\"", JsonNode.Parse(File.ReadAllText(MetaPath))!["etag"]!.GetValue<string>());
        Assert.Contains("DeepSeek V4 Flash (2026)", File.ReadAllText(DataPath));
        // No leftover *.tmp files from the atomic write.
        Assert.Empty(Directory.EnumerateFiles(CacheDir, "*.tmp"));
    }

    [Fact]
    public async Task EnsureFresh_offline_failure_preserves_stale_disk_cache()
    {
        var writer = new ScriptedHandler();
        writer.Enqueue(HttpStatusCode.OK, SampleCatalog);
        await CreateCatalog(writer).EnsureFreshAsync(forceRefresh: true);

        // 3 days later: cache is stale, network is down.
        var offline = new ScriptedHandler(throwOnSend: new HttpRequestException("no DNS"));
        var catalog = CreateCatalog(offline, now: FixedNow.AddDays(3));
        var result = await catalog.EnsureFreshAsync(forceRefresh: true);

        Assert.False(result.Success);
        Assert.Contains("no DNS", result.Message!);
        // Existing snapshot still usable.
        Assert.NotNull(catalog.Resolve("gpt-5.4", "https://api.openai.com/v1"));
        // And the disk cache survived intact.
        Assert.True(File.Exists(DataPath));
        Assert.Contains("deepseek-v4-flash", File.ReadAllText(DataPath));
    }

    [Fact]
    public async Task EnsureFresh_http_error_and_invalid_json_never_throw_or_clobber_cache()
    {
        var writer = new ScriptedHandler();
        writer.Enqueue(HttpStatusCode.OK, SampleCatalog);
        await CreateCatalog(writer).EnsureFreshAsync(forceRefresh: true);
        var original = File.ReadAllText(DataPath);

        var errorHandler = new ScriptedHandler();
        errorHandler.Enqueue(HttpStatusCode.InternalServerError, "boom");
        var afterError = CreateCatalog(errorHandler);
        var errorResult = await afterError.EnsureFreshAsync(forceRefresh: true);
        Assert.False(errorResult.Success);
        Assert.Contains("500", errorResult.Message!);

        var badJsonHandler = new ScriptedHandler();
        badJsonHandler.Enqueue(HttpStatusCode.OK, "<html>not a catalog</html>");
        var afterBadJson = CreateCatalog(badJsonHandler);
        var badResult = await afterBadJson.EnsureFreshAsync(forceRefresh: true);
        Assert.False(badResult.Success);
        Assert.NotNull(badResult.Message);

        // No valid 200 payload reached disk, so the last good snapshot is untouched.
        Assert.Equal(original, File.ReadAllText(DataPath));
        Assert.NotNull(afterBadJson.Resolve("deepseek-v4-flash", "https://api.deepseek.com"));
    }

    [Fact]
    public async Task EnsureFresh_coalesces_concurrent_refreshes_into_one_request()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.OK, SampleCatalog);
        handler.Enqueue(HttpStatusCode.OK, SampleCatalog);
        var catalog = CreateCatalog(handler);

        var tasks = Enumerable.Range(0, 5).Select(_ => catalog.EnsureFreshAsync(forceRefresh: true)).ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r.Success));
        Assert.Equal(1, handler.CallCount);
    }

    // ── ProviderConfigStore merge priority ─────────────────────────────────────────────────────

    [Fact]
    public async Task ProviderConfigStore_builtin_wins_over_models_dev_and_preserves_wire_map()
    {
        var builtinPath = WriteBuiltin();
        await SeedModelsDevAsync();

        var modelsDev = new ModelsDevCatalog(() => CacheDir);
        var store = CreateStore(builtinPath, modelsDev);

        // glm-5 has a builtin rule (fake context 200_000 + reasoningLevel.map). models.dev has no
        // glm-5, so the builtin match must stand on its own with its wire map intact.
        var builtin = store.ResolveModelConfig("glm-5", "openai-chat-completions");
        Assert.True(builtin.Matched);
        Assert.Equal("builtin", builtin.ConfigSource);
        Assert.Equal(200_000, builtin.ContextWindow);
        Assert.Equal(
            "{\"reasoning_effort\": reasoningLevel}",
            builtin.MergedConfig?["optionSpecs"]?["reasoningLevel"]?["map"]?.GetValue<string>());

        // gpt-5.4 has a SPECIFIC builtin rule: it must win over the models.dev 1.05M/405B values,
        // yet still pick up the models.dev display name it lacks.
        var builtinGpt = store.ResolveModelConfig("gpt-5.4", "openai-chat-completions");
        Assert.True(builtinGpt.Matched);
        Assert.Equal("builtin", builtinGpt.ConfigSource);

        // A model absent from zcode-builtin.json falls through to models.dev.
        var devOnly = store.ResolveModelConfig("deepseek-v4-flash", "openai-chat-completions",
            "https://api.deepseek.com", "DeepSeek");
        Assert.True(devOnly.Matched);
        Assert.Equal("models.dev", devOnly.ConfigSource);
        Assert.Equal("models.dev:deepseek/deepseek-v4-flash", devOnly.MatchedPattern);
        Assert.Equal(1_048_576, devOnly.ContextWindow);
        Assert.Equal(393_216, devOnly.MaxOutputTokens);
        Assert.True(devOnly.SupportsVision);
        Assert.Equal("DeepSeek V4 Flash", devOnly.DisplayName);
        // models.dev never fabricates a reasoning wire map.
        Assert.Null(devOnly.MergedConfig?["optionSpecs"]?["reasoningLevel"]);

        // Unknown everywhere → unmatched.
        var unknown = store.ResolveModelConfig("my-local-llama-8b");
        Assert.False(unknown.Matched);
        Assert.Null(unknown.ConfigSource);
    }

    [Fact]
    public async Task ProviderConfigStore_builtin_borrows_missing_models_dev_fields()
    {
        var builtinPath = WriteBuiltin(contextWindow: null, maxOutput: null);
        await SeedModelsDevAsync();

        // gpt-5.4 matches the builtin specific rule, but that rule omits context/max output;
        // models.dev fills both without changing ConfigSource.
        var borrowStore = CreateStore(builtinPath, new ModelsDevCatalog(() => CacheDir));
        var resolved = borrowStore.ResolveModelConfig("gpt-5.4", "openai-chat-completions",
            "https://api.openai.com/v1", "OpenAI");
        Assert.True(resolved.Matched);
        Assert.Equal("builtin", resolved.ConfigSource);
        Assert.Equal(1_050_000, resolved.ContextWindow);
        Assert.Equal(128_000, resolved.MaxOutputTokens);
        Assert.Equal("GPT-5.4", resolved.DisplayName);
    }

    [Fact]
    public async Task SaveProvider_persists_models_dev_context_vision_and_max_output()
    {
        await SeedModelsDevAsync();
        var store = CreateStore(WriteBuiltin(), new ModelsDevCatalog(() => CacheDir));
        var paths = new ZCodePaths(homeDir: _tempDir);

        var saved = store.SaveProvider(JsonDocument.Parse("""
        {
          "providerName": "DeepSeek",
          "baseUrl": "https://api.deepseek.com",
          "apiType": "openai-chat-completions",
          "models": [ { "modelId": "deepseek-v4-flash", "enabled": true } ]
        }
        """).RootElement.Clone());

        var model = Assert.Single(saved.Models);
        Assert.Equal(1_048_576, model.ContextWindow);
        Assert.True(model.SupportsVision);
        Assert.Equal("models.dev", model.ConfigSource);

        var raw = JsonNode.Parse(File.ReadAllText(paths.ProviderConfigPath))!;
        var cfg = raw["config"]!["modelConfigRules"]!["providerModelRules"]![0]!["config"]!;
        Assert.Equal(1_048_576, cfg["properties"]!["contextWindow"]!.GetValue<long>());
        Assert.True(cfg["properties"]!["inputFormat"]!["supportsImage"]!.GetValue<bool>());
        Assert.True(cfg["properties"]!["inputFormat"]!["supportsPdf"]!.GetValue<bool>());
        Assert.Equal(393_216, cfg["optionSpecs"]!["maxOutputTokens"]!["max"]!.GetValue<long>());
        // Official modelConfigDataSchema.strict() forbids displayName inside provider_config.json.
        Assert.Null(cfg["displayName"]);

        // Listing providers with a saved rule reports ConfigSource and displayName through the summary too.
        var (providers, _) = store.ListProviders();
        var listed = Assert.Single(Assert.Single(providers).Models);
        Assert.Equal("models.dev", listed.ConfigSource);
        Assert.Equal("DeepSeek V4 Flash", listed.DisplayName);
    }

    [Fact]
    public async Task ListRemoteModels_prefers_builtin_then_models_dev_then_upstream()
    {
        await SeedModelsDevAsync();
        var store = CreateStore(WriteBuiltin(), new ModelsDevCatalog(() => CacheDir));

        const string remoteBody = """
        {
          "data": [
            { "id": "gpt-5.4", "context_length": 128000 },
            { "id": "deepseek-v4-flash", "context_length": 64000 },
            { "id": "custom-upstream", "context_length": 65536, "supports_vision": true }
          ]
        }
        """;
        using var http = new HttpClient(new StubHandler(remoteBody));
        var remotePaths = new ZCodePaths(homeDir: _tempDir);
        var storeWithHttp = new ProviderConfigStore(
            remotePaths,
            CredentialStore.Resolve(remotePaths),
            http,
            new BuiltinModelRuleCatalog(() => WriteBuiltin()),
            new ModelsDevCatalog(() => CacheDir));

        var (_, _, ids, details) = await storeWithHttp.ListRemoteModelsAsync(
            providerId: null,
            explicitBaseUrl: "https://api.deepseek.com",
            explicitApiType: "openai-chat-completions",
            explicitApiKey: "sk-test");

        Assert.Equal(["custom-upstream", "deepseek-v4-flash", "gpt-5.4"], ids);

        var gpt = details.Single(d => d.ModelId == "gpt-5.4");
        Assert.True(gpt.MatchedSmartConfig);
        Assert.Equal("builtin", gpt.ConfigSource);

        var flash = details.Single(d => d.ModelId == "deepseek-v4-flash");
        Assert.True(flash.MatchedSmartConfig);
        Assert.Equal("models.dev", flash.ConfigSource);
        Assert.Equal(1_048_576, flash.ContextWindow);
        Assert.Equal(393_216, flash.MaxOutputTokens);

        var upstream = details.Single(d => d.ModelId == "custom-upstream");
        Assert.False(upstream.MatchedSmartConfig);
        Assert.Equal("upstream", upstream.ConfigSource);
        Assert.Equal(65536, upstream.ContextWindow);
    }

    // ── BuildModelsUrl ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://open.bigmodel.cn/api/paas/v4", "https://open.bigmodel.cn/api/paas/v4/models")]
    [InlineData("https://ark.cn-beijing.volces.com/api/v3", "https://ark.cn-beijing.volces.com/api/v3/models")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/openai", "https://generativelanguage.googleapis.com/v1beta/openai/models")]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com/v1/models")]
    [InlineData("https://api.deepseek.com", "https://api.deepseek.com/v1/models")]
    [InlineData("https://api.openai.com/v1/chat/completions", "https://api.openai.com/v1/models")]
    [InlineData("https://example.com/v1/models", "https://example.com/v1/models")]
    [InlineData("https://api.anthropic.com/v1/responses", "https://api.anthropic.com/v1/models")]
    [InlineData("https://api.moonshot.cn/v1", "https://api.moonshot.cn/v1/models")]
    [InlineData("https://api.deepseek.com/", "https://api.deepseek.com/v1/models")]
    [InlineData("https://api.minimax.cn/anthropic/v1", "https://api.minimax.cn/anthropic/v1/models")]
    [InlineData("http://localhost:11434/v1", "http://localhost:11434/v1/models")]
    public void BuildModelsUrl_handles_versioned_and_legacy_endpoints(string baseUrl, string expected) =>
        Assert.Equal(expected, ProviderConfigStore.BuildModelsUrl(baseUrl));

    [Fact]
    public void BuildModelsUrl_rejects_non_http_and_blank_urls()
    {
        Assert.Throws<HostRpcException>(() => ProviderConfigStore.BuildModelsUrl(" "));
        Assert.Throws<HostRpcException>(() => ProviderConfigStore.BuildModelsUrl("ftp://example.com/v1"));
    }

    // ── RPC round-trip ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Provider_refreshModelsCatalog_rpc_round_trip()
    {
        var writer = new ScriptedHandler();
        writer.Enqueue(HttpStatusCode.OK, SampleCatalog, etag: "\"rpc\"");
        var modelsDev = new ModelsDevCatalog(() => CacheDir, new HttpClient(writer), null, () => FixedNow);
        var store = CreateStore(WriteBuiltin(), modelsDev);

        var bus = new HostEventBus();
        var dispatcher = new InProcessHostDispatcher(bus);
        new ProviderHandlers(store).RegisterAll(dispatcher);
        await using var rpc = new RpcClient(new InProcessHostTransport(dispatcher, bus));
        await rpc.StartAsync();

        var doc = (await rpc.RequestAsync(
            DomainProtocol.Methods.ProviderRefreshModelsCatalog,
            JsonDocument.Parse("""{"force":true}""").RootElement.Clone(),
            ZCode.Domain.Json.ZCodeJson.Info<ProviderRefreshModelsCatalogResult>(),
            TimeSpan.FromSeconds(10)))!;

        Assert.True(doc.Success);
        Assert.Equal(4, doc.ProviderCount);
        Assert.Equal(6, doc.ModelCount);
        Assert.False(doc.FromCache);
        Assert.Equal(FixedNow.ToUnixTimeMilliseconds(), doc.FetchedAtUtc);

        // resolveModelConfig now surfaces configSource + displayName + baseUrl/providerName hints.
        var raw = (await rpc.RequestRawAsync(
            DomainProtocol.Methods.ProviderResolveModelConfig,
            JsonDocument.Parse("""{"modelId":"deepseek-v4-flash","apiType":"openai-chat-completions","baseUrl":"https://api.deepseek.com","providerName":"DeepSeek"}""").RootElement.Clone()))!.Value;
        Assert.True(raw.GetProperty("matchedSmartConfig").GetBoolean());
        Assert.Equal("models.dev", raw.GetProperty("configSource").GetString());
        Assert.Equal("DeepSeek V4 Flash", raw.GetProperty("displayName").GetString());
        Assert.Equal(1_048_576, raw.GetProperty("contextWindow").GetInt64());
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────────────────

    private ModelsDevCatalog CreateCatalog(
        HttpMessageHandler handler,
        DateTimeOffset? now = null,
        Uri? endpoint = null) =>
        new(() => CacheDir, new HttpClient(handler, disposeHandler: false), endpoint, () => now ?? FixedNow);

    private async Task<ModelsDevCatalog> LoadSampleAsync()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.OK, SampleCatalog, etag: "\"sample\"");
        var catalog = CreateCatalog(handler);
        var result = await catalog.EnsureFreshAsync(forceRefresh: true);
        Assert.True(result.Success);
        return catalog;
    }

    private async Task SeedModelsDevAsync()
    {
        Directory.CreateDirectory(CacheDir);
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.OK, SampleCatalog, etag: "\"seed\"");
        var catalog = CreateCatalog(handler);
        var result = await catalog.EnsureFreshAsync(forceRefresh: true);
        Assert.True(result.Success);
    }

    private ProviderConfigStore CreateStore(string builtinPath, ModelsDevCatalog modelsDev)
    {
        // Pin the builtin catalog to the test fixture: a real host install on this machine must never
        // leak rules into the assertions below.
        var paths = new ZCodePaths(homeDir: _tempDir);
        return new ProviderConfigStore(
            paths,
            CredentialStore.Resolve(paths),
            httpClient: new HttpClient(new ScriptedHandler()),
            builtinCatalog: new BuiltinModelRuleCatalog(() => builtinPath),
            modelsDevCatalog: modelsDev);
    }

    private string WriteBuiltin(long? contextWindow = 200_000, long? maxOutput = 64_000)
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, "zcode-builtin-merge.json");

        var glmProps = contextWindow is null
            ? "\"inputFormat\": { \"supportsText\": true, \"supportsImage\": false }"
            : $"\"contextWindow\": {contextWindow}, \"inputFormat\": {{ \"supportsText\": true, \"supportsImage\": false }}";
        var glmMax = maxOutput is null ? string.Empty : $", \"maxOutputTokens\": {{ \"max\": {maxOutput} }}";

        var gptBody = "\"supportsToolCall\": true";
        if (contextWindow is not null)
            gptBody = $"\"contextWindow\": {contextWindow}, \"inputFormat\": {{ \"supportsImage\": true }}, {gptBody}";

        var json = $$"""
        {
          "schemaVersion": 1,
          "config": {
            "modelConfigRules": {
              "modelRules": [
                {
                  "modelMatch": ".*glm-5.*",
                  "config": {
                    "properties": { {{glmProps}} },
                    "optionSpecs": {
                      "reasoningLevel": { "values": ["low", "high", "max"], "map": "{\"reasoning_effort\": reasoningLevel}" }{{glmMax}}
                    }
                  }
                },
                {
                  "modelMatch": ".*gpt-5\\.4.*",
                  "config": {
                    "properties": { {{gptBody}} },
                    "optionSpecs": {
                      "maxOutputTokens": { "max": {{maxOutput ?? 128_000}} }
                    }
                  }
                },
                {
                  "modelMatch": ".*sonnet-4\\.6.*",
                  "config": {
                    "properties": { {{gptBody}} },
                    "optionSpecs": {
                      "maxOutputTokens": { "max": {{maxOutput ?? 128_000}} }
                    }
                  }
                }
              ]
            }
          }
        }
        """;
        File.WriteAllText(path, json, Encoding.UTF8);
        // A typo here would silently produce an empty rule set, so fail fast in the fixture itself.
        _ = JsonNode.Parse(json);
        return path;
    }

    [Fact]
    public async Task ForceRefresh_after_disk_cache_hit_still_hits_network_and_304_coalesces()
    {
        var cacheDir = Path.Combine(_tempDir, "cache-force-after-disk");
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.OK, SampleCatalog, etag: "\"v1\"");
        handler.Enqueue(HttpStatusCode.NotModified, string.Empty, etag: "\"v1\"");
        using var http = new HttpClient(handler);

        // Seed disk cache via first catalog instance.
        using (var seeder = new ModelsDevCatalog(() => cacheDir, http, utcNow: () => now))
        {
            var seeded = await seeder.EnsureFreshAsync(forceRefresh: false);
            Assert.True(seeded.Success);
            Assert.False(seeded.FromCache);
            Assert.Equal(1, handler.CallCount);
        }

        // Fresh instance reads valid 24h disk cache (forceRefresh=false), then immediate manual
        // forceRefresh=true must still contact HTTP (not be swallowed by the disk hit).
        using var catalog = new ModelsDevCatalog(() => cacheDir, http, utcNow: () => now.AddMinutes(5));
        var warm = await catalog.EnsureFreshAsync(forceRefresh: false);
        Assert.True(warm.Success);
        Assert.True(warm.FromCache);
        Assert.Equal(1, handler.CallCount);

        var forced = await catalog.EnsureFreshAsync(forceRefresh: true);
        Assert.True(forced.Success);
        Assert.True(forced.FromCache); // 304 Not Modified
        Assert.Equal(2, handler.CallCount);

        // Immediately following call within coalesce window reuses the 304 result without a 3rd HTTP call.
        var coalesced = await catalog.EnsureFreshAsync(forceRefresh: true);
        Assert.True(coalesced.Success);
        Assert.True(coalesced.FromCache);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public void StripDateSuffix_does_not_strip_non_calendar_4digit_suffixes_and_handles_huge_float()
    {
        var cacheDir = Path.Combine(_tempDir, "cache-date-guard");
        Directory.CreateDirectory(cacheDir);
        const string json = """
        {
          "openai": {
            "id": "openai",
            "name": "OpenAI",
            "models": {
              "embed-base": {
                "id": "embed-base",
                "name": "Embed Base",
                "limit": { "context": 1e30, "output": 4096 },
                "modalities": { "input": ["text"], "output": ["text"] }
              }
            }
          }
        }
        """;
        File.WriteAllText(Path.Combine(cacheDir, ModelsDevCatalog.CacheFileName), json, Encoding.UTF8);

        using var catalog = new ModelsDevCatalog(() => cacheDir);
        // -4096, -2048, -1536 are NOT valid MMDD calendar dates, so must NOT false-match "embed-base".
        Assert.Null(catalog.Resolve("embed-base-4096"));
        Assert.Null(catalog.Resolve("embed-base-2048"));
        Assert.Null(catalog.Resolve("embed-base-1536"));
        // Valid MMDD calendar date (-1214 = Dec 14) still resolves cleanly.
        Assert.NotNull(catalog.Resolve("embed-base-1214"));

        // Huge float (1e30) must safely resolve to null ContextWindow rather than overflowing Int64.
        var entry = catalog.Resolve("embed-base");
        Assert.NotNull(entry);
        Assert.Null(entry!.ContextWindow);
        Assert.Equal(4096, entry.MaxOutputTokens);
    }

    [Theory]
    [InlineData("https://example.com/v1?api-version=2024-02-01", "https://example.com/v1/models?api-version=2024-02-01")]
    [InlineData("https://example.com/openai/deployments?api-version=2024-06-01", "https://example.com/openai/deployments/v1/models?api-version=2024-06-01")]
    [InlineData("https://example.com/v1/models?foo=bar#top", "https://example.com/v1/models?foo=bar#top")]
    public void BuildModelsUrl_preserves_query_strings_and_fragments(string input, string expected)
    {
        Assert.Equal(expected, ProviderConfigStore.BuildModelsUrl(input));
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

    /// <summary>Records requests and replays queued responses; never touches the network.</summary>
    private sealed class ScriptedHandler(Exception? throwOnSend = null) : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _queue = new();
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public string? LastIfNoneMatch { get; private set; }

        public void Enqueue(HttpStatusCode status, string body, string? etag = null)
        {
            _queue.Enqueue(() =>
            {
                var resp = new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                if (etag is not null) resp.Headers.ETag = EntityTagHeaderValue.Parse(etag);
                return resp;
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            var tags = request.Headers.IfNoneMatch;
            LastIfNoneMatch = tags.Count > 0 ? tags.First().ToString() : (request.Headers.TryGetValues("If-None-Match", out var raw) ? raw.FirstOrDefault() : null);

            if (throwOnSend is not null) return Task.FromException<HttpResponseMessage>(throwOnSend);
            if (_queue.Count == 0) return Task.FromException<HttpResponseMessage>(new InvalidOperationException("no scripted response"));
            return Task.FromResult(_queue.Dequeue()());
        }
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
