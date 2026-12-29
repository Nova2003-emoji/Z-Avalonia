using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ZCode.Host.Storage;

/// <summary>
/// Result of matching a model ID against the official agent's <c>zcode-builtin.json</c>
/// <c>modelConfigRules</c> (<c>modelRules</c> + <c>modelApiRules</c>) and/or the
/// <see cref="ModelsDevCatalog"/> (models.dev).
/// </summary>
public sealed record ResolvedModelSmartConfig(
    string ModelId,
    bool Matched,
    string? MatchedPattern,
    long? ContextWindow,
    bool SupportsVision,
    long? MaxOutputTokens,
    JsonObject? MergedConfig,
    string? ConfigSource = null,
    string? DisplayName = null,
    string[]? ReasoningLevels = null,
    bool SupportsPdf = false,
    bool SupportsAudio = false,
    bool SupportsVideo = false,
    bool SupportsToolCall = false,
    bool SupportsJsonSchemaOutput = false,
    bool SupportsNativeWebSearch = false,
    bool SupportsMidConversationSystem = false)
{
    public static ResolvedModelSmartConfig Unmatched(string modelId) =>
        new(modelId, Matched: false, MatchedPattern: null, ContextWindow: null,
            SupportsVision: false, MaxOutputTokens: null, MergedConfig: null);
}

/// <summary>
/// Loads, caches, and evaluates <c>zcode-builtin.json</c> <c>modelConfigRules</c> so newly
/// fetched or manually entered provider models automatically inherit accurate context windows,
/// vision flags, output limits, and API-specific reasoning option specs.
/// <para>
/// Regex evaluation prefers <see cref="RegexOptions.NonBacktracking"/> (guaranteed linear time,
/// zero ReDoS, NativeAOT-friendly) and falls back to a bounded 50ms timeout only when a rule
/// uses features unsupported by the non-backtracking engine.
/// </para>
/// </summary>
public sealed class BuiltinModelRuleCatalog
{
    private static readonly TimeSpan FallbackRegexTimeout = TimeSpan.FromMilliseconds(50);
    private const long MaxCatalogFileBytes = 16L * 1024 * 1024;
    private const long MaxPlausibleContextWindow = 1_000_000_000L;

    private readonly Func<string?> _configPathProvider;
    private readonly object _gate = new();
    private string? _cachedPath;
    private DateTime _cachedWriteUtc;
    private long _cachedLength;
    private RuleSnapshot _snapshot = RuleSnapshot.Empty;

    public BuiltinModelRuleCatalog(Func<string?> configPathProvider)
    {
        _configPathProvider = configPathProvider ?? throw new ArgumentNullException(nameof(configPathProvider));
    }

    /// <summary>
    /// Resolve smart configuration for <paramref name="modelId"/> and optional <paramref name="apiType"/>.
    /// Returns <see cref="ResolvedModelSmartConfig.Matched"/> = <c>true</c> only when a specific
    /// (non-wildcard) rule in <c>zcode-builtin.json</c> matches the model ID.
    /// </summary>
    public ResolvedModelSmartConfig Resolve(string? modelId, string? apiType = null)
    {
        var trimmed = modelId?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return ResolvedModelSmartConfig.Unmatched(string.Empty);

        var snapshot = GetSnapshot();
        if (snapshot.ModelRules.Count == 0 && snapshot.ModelApiRules.Count == 0)
            return ResolvedModelSmartConfig.Unmatched(trimmed);

        var normalizedApi = string.IsNullOrWhiteSpace(apiType)
            ? null
            : ProviderConfigStore.NormalizeApiType(apiType);

        var merged = new JsonObject();
        bool matchedSpecific = false;
        string? matchedPattern = null;

        foreach (var rule in snapshot.ModelRules)
        {
            if (!IsMatchSafe(rule.Regex, trimmed)) continue;
            MergeJsonObject(merged, rule.Config);
            if (!rule.IsCatchAll)
            {
                matchedSpecific = true;
                matchedPattern = rule.Pattern;
            }
        }

        if (normalizedApi is not null)
        {
            foreach (var apiRule in snapshot.ModelApiRules)
            {
                if (!string.Equals(apiRule.ApiTypeMatch, normalizedApi, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!IsMatchSafe(apiRule.Regex, trimmed)) continue;
                MergeJsonObject(merged, apiRule.Config);
                if (!apiRule.IsCatchAll)
                {
                    matchedSpecific = true;
                    matchedPattern ??= apiRule.Pattern;
                }
            }
        }

        if (!matchedSpecific)
            return ResolvedModelSmartConfig.Unmatched(trimmed);

        long? contextWindow = TryReadPositiveLong(merged["properties"]?["contextWindow"]);
        bool supportsVision = TryReadBool(merged["properties"]?["inputFormat"]?["supportsImage"]) ?? false;
        long? maxOutputTokens = TryReadPositiveLong(merged["optionSpecs"]?["maxOutputTokens"]?["max"]);
        var properties = merged["properties"];
        var inputFormat = properties?["inputFormat"];

        return new ResolvedModelSmartConfig(
            trimmed,
            Matched: true,
            MatchedPattern: matchedPattern,
            ContextWindow: contextWindow,
            SupportsVision: supportsVision,
            MaxOutputTokens: maxOutputTokens,
            MergedConfig: merged,
            DisplayName: merged["displayName"] is JsonValue dn && dn.TryGetValue<string>(out var dnText)
                && !string.IsNullOrWhiteSpace(dnText) ? dnText.Trim() : null,
            ReasoningLevels: ProviderConfigStore.ExtractReasoningLevels(merged),
            SupportsPdf: TryReadBool(inputFormat?["supportsPdf"]) ?? false,
            SupportsAudio: TryReadBool(inputFormat?["supportsAudio"]) ?? false,
            SupportsVideo: TryReadBool(inputFormat?["supportsVideo"]) ?? false,
            SupportsToolCall: TryReadBool(properties?["supportsToolCall"]) ?? false,
            SupportsJsonSchemaOutput: TryReadBool(properties?["supportsJsonSchemaOutput"]) ?? false,
            SupportsNativeWebSearch: TryReadBool(properties?["supportsNativeWebSearch"]) ?? false,
            SupportsMidConversationSystem: TryReadBool(properties?["supportsMidConversationSystem"]) ?? false);
    }

    private RuleSnapshot GetSnapshot()
    {
        string? path;
        try
        {
            path = _configPathProvider();
        }
        catch
        {
            return RuleSnapshot.Empty;
        }

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return RuleSnapshot.Empty;

        DateTime writeUtc;
        long length;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxCatalogFileBytes)
                return RuleSnapshot.Empty;
            writeUtc = info.LastWriteTimeUtc;
            length = info.Length;
        }
        catch
        {
            return RuleSnapshot.Empty;
        }

        lock (_gate)
        {
            if (string.Equals(_cachedPath, path, StringComparison.Ordinal)
                && _cachedWriteUtc == writeUtc
                && _cachedLength == length)
            {
                return _snapshot;
            }

            var loaded = LoadFromFile(path);
            _cachedPath = path;
            _cachedWriteUtc = writeUtc;
            _cachedLength = length;
            _snapshot = loaded;
            return loaded;
        }
    }

    private static RuleSnapshot LoadFromFile(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            var root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            }) as JsonObject;

            var mcr = root?["config"]?["modelConfigRules"] as JsonObject;
            if (mcr is null) return RuleSnapshot.Empty;

            var modelRules = new List<CompiledModelRule>();
            if (mcr["modelRules"] is JsonArray rawModelRules)
            {
                foreach (var item in rawModelRules)
                {
                    if (item is not JsonObject obj) continue;
                    var pattern = obj["modelMatch"]?.GetValue<string>()?.Trim();
                    if (string.IsNullOrEmpty(pattern)) continue;
                    if (obj["config"] is not JsonObject cfg) continue;
                    var regex = TryCompilePattern(pattern);
                    if (regex is null) continue;
                    modelRules.Add(new CompiledModelRule(pattern, regex, IsCatchAllPattern(pattern), cfg));
                }
            }

            var modelApiRules = new List<CompiledModelApiRule>();
            if (mcr["modelApiRules"] is JsonArray rawApiRules)
            {
                foreach (var item in rawApiRules)
                {
                    if (item is not JsonObject obj) continue;
                    var pattern = obj["modelMatch"]?.GetValue<string>()?.Trim();
                    var apiMatch = obj["apiTypeMatch"]?.GetValue<string>()?.Trim();
                    if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(apiMatch)) continue;
                    if (obj["config"] is not JsonObject cfg) continue;
                    var regex = TryCompilePattern(pattern);
                    if (regex is null) continue;
                    modelApiRules.Add(new CompiledModelApiRule(pattern, apiMatch, regex, IsCatchAllPattern(pattern), cfg));
                }
            }

            return new RuleSnapshot(modelRules, modelApiRules);
        }
        catch
        {
            return RuleSnapshot.Empty;
        }
    }

    private static bool IsCatchAllPattern(string pattern)
    {
        var s = pattern.Trim();
        while (s.StartsWith('^') && s.EndsWith('$') && s.Length >= 2)
            s = s[1..^1].Trim();
        while (s.StartsWith("(?:") && s.EndsWith(')') && s.Length >= 4)
            s = s[3..^1].Trim();
        while (s.StartsWith('(') && s.EndsWith(')') && s.Length >= 2)
            s = s[1..^1].Trim();
        return s is ".*" or ".*?" or ".+" or ".+?" or @"[\s\S]*" or @"[\s\S]+" or @"[\s\S]*?" or @"[\s\S]+?";
    }

    private static Regex? TryCompilePattern(string pattern)
    {
        try
        {
            return new Regex(
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }
        catch (NotSupportedException)
        {
            // Fallback for any future rule using lookarounds or backreferences.
            try
            {
                return new Regex(
                    pattern,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    FallbackRegexTimeout);
            }
            catch
            {
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static bool IsMatchSafe(Regex regex, string input)
    {
        try
        {
            return regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static void MergeJsonObject(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is JsonObject patchObj)
            {
                if (target[key] is JsonObject existingObj)
                {
                    MergeJsonObject(existingObj, patchObj);
                }
                else
                {
                    target[key] = patchObj.DeepClone();
                }
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }

    private static long? TryReadPositiveLong(JsonNode? node)
    {
        if (node is not JsonValue val) return null;
        if (val.TryGetValue<long>(out var l) && l is > 0 and <= MaxPlausibleContextWindow) return l;
        if (val.TryGetValue<double>(out var d)
            && !double.IsNaN(d)
            && !double.IsInfinity(d)
            && d >= 1.0
            && d <= MaxPlausibleContextWindow)
        {
            return (long)Math.Round(d);
        }
        return null;
    }

    private static bool? TryReadBool(JsonNode? node) =>
        node is JsonValue val && val.TryGetValue<bool>(out var b) ? b : null;

    private sealed record CompiledModelRule(string Pattern, Regex Regex, bool IsCatchAll, JsonObject Config);

    private sealed record CompiledModelApiRule(string Pattern, string ApiTypeMatch, Regex Regex, bool IsCatchAll, JsonObject Config);

    private sealed record RuleSnapshot(List<CompiledModelRule> ModelRules, List<CompiledModelApiRule> ModelApiRules)
    {
        public static readonly RuleSnapshot Empty = new([], []);
    }
}
