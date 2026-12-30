using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Host;

namespace ZCode.Host.Storage;

/// <summary>Outcome of a <see cref="ModelsDevCatalog"/> refresh attempt.</summary>
public sealed record ModelsDevRefreshResult(
    bool Success,
    int ProviderCount,
    int ModelCount,
    bool FromCache,
    DateTimeOffset? FetchedAtUtc,
    string? Message)
{
    public static ModelsDevRefreshResult Failed(string message) =>
        new(false, 0, 0, false, null, message);
}

/// <summary>
/// One resolved model from the <see href="https://models.dev/api.json">models.dev</see> catalog.
/// <para>
/// <see cref="ReasoningLevels"/> is intentionally informational: wire-level reasoning option maps
/// stay owned by <c>zcode-builtin.json</c>, so a models.dev entry never fabricates an agent
/// <c>optionSpecs.reasoningLevel.map</c>.
/// </para>
/// </summary>
public sealed record ModelsDevModelEntry(
    string ModelId,
    string? DisplayName,
    string ProviderSlug,
    long? ContextWindow,
    long? MaxOutputTokens,
    bool SupportsVision,
    bool SupportsPdf,
    bool SupportsAudio,
    bool SupportsVideo,
    bool? SupportsToolCall,
    bool? SupportsJsonSchemaOutput,
    bool SupportsReasoning,
    string[]? ReasoningLevels)
{
    /// <summary>models.dev <c>canonical_model_id</c> (e.g. <c>deepseek/deepseek-v4.1-flash-1214</c>).</summary>
    public string? CanonicalModelId { get; init; }

    /// <summary>Additional <c>canonical_model_ids</c> rows (date-pinned variants) for this model.</summary>
    internal string[] AdditionalCanonicalIds { get; init; } = [];

    internal IEnumerable<string> AllCanonicalIds()
    {
        if (!string.IsNullOrWhiteSpace(CanonicalModelId))
            yield return CanonicalModelId!;
        foreach (var id in AdditionalCanonicalIds)
        {
            if (!string.IsNullOrWhiteSpace(id))
                yield return id;
        }
    }

    /// <summary>
    /// Build a clean <c>provider_config.json</c>-compatible model config object. Never emits
    /// <c>optionSpecs.reasoningLevel.map</c> (owned by <c>zcode-builtin.json</c>).
    /// </summary>
    public JsonObject ToConfigJsonObject()
    {
        var properties = new JsonObject
        {
            ["inputFormat"] = new JsonObject
            {
                ["supportsText"] = true,
                ["supportsImage"] = SupportsVision,
                ["supportsPdf"] = SupportsPdf,
                ["supportsAudio"] = SupportsAudio,
                ["supportsVideo"] = SupportsVideo,
            },
        };

        if (ContextWindow is > 0)
            properties["contextWindow"] = ContextWindow.Value;

        if (SupportsToolCall.HasValue)
            properties["supportsToolCall"] = SupportsToolCall.Value;

        if (SupportsJsonSchemaOutput.HasValue)
            properties["supportsJsonSchemaOutput"] = SupportsJsonSchemaOutput.Value;

        // Official @zcode/shared/model-config `modelConfigDataSchema` is `.strict()` and ONLY
        // permits `enabled`, `properties`, and `optionSpecs`. Never emit `displayName` here;
        // `DisplayName` stays on the ModelsDevModelEntry / ProviderModelSummary sidecar surface.
        var config = new JsonObject
        {
            ["properties"] = properties,
        };

        if (MaxOutputTokens is > 0)
        {
            config["optionSpecs"] = new JsonObject
            {
                ["maxOutputTokens"] = new JsonObject { ["max"] = MaxOutputTokens.Value },
            };
        }

        return config;
    }
}

/// <summary>
/// Loads, caches (24h TTL + ETag revalidation), refreshes, and queries model metadata from the
/// MIT-licensed <see href="https://models.dev/api.json">models.dev</see> catalog.
/// <para>
/// The network path is never allowed to break the app: <see cref="EnsureFreshAsync"/> swallows
/// every non-cancellation error and keeps the previous disk/in-memory snapshot, while
/// <see cref="Resolve"/> only ever reads the local disk cache and therefore never blocks on HTTP.
/// </para>
/// </summary>
public sealed class ModelsDevCatalog : IDisposable
{
    public const string CacheFileName = "models-dev-api.json";
    public const string MetaFileName = "models-dev-api.meta.json";
    public const int MaxCatalogBytes = 16 * 1024 * 1024;
    public static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);

    /// <summary>
    /// Window during which a refresh queued behind an in-flight one reuses its result instead of
    /// issuing a second request.
    /// </summary>
    private static readonly TimeSpan CoalesceWindow = TimeSpan.FromSeconds(5);

    private const long MaxPlausibleContextWindow = 1_000_000_000L;
    private const long MaxPlausibleOutputTokens = 100_000_000L;

    /// <summary>Direct first-party providers; ranked ahead of gateways/aggregators on bare-ID ties.</summary>
    private static readonly HashSet<string> DirectProviderSlugs = new(StringComparer.OrdinalIgnoreCase)
    {
        "openai", "anthropic", "google", "deepseek", "zhipuai", "zai",
        "moonshotai-cn", "moonshotai", "minimax-cn", "minimax", "alibaba-cn", "alibaba",
        "volcengine", "xai", "mistral", "groq",
    };

    private static readonly (string HostOrName, string Slug)[] ProviderHints =
    [
        ("api.openai.com", "openai"),
        ("openai", "openai"),
        ("api.anthropic.com", "anthropic"),
        ("anthropic", "anthropic"),
        ("api.deepseek.com", "deepseek"),
        ("deepseek", "deepseek"),
        ("generativelanguage.googleapis.com", "google"),
        ("generativelanguage", "google"),
        ("openrouter.ai", "openrouter"),
        ("openrouter", "openrouter"),
        ("open.bigmodel.cn", "zhipuai"),
        ("bigmodel", "zhipuai"),
        ("zhipu", "zhipuai"),
        ("api.z.ai", "zai"),
        ("siliconflow.cn", "siliconflow-cn"),
        ("siliconflow.com", "siliconflow"),
        ("siliconflow", "siliconflow-cn"),
        ("dashscope.aliyuncs.com", "alibaba-cn"),
        ("dashscope-intl.aliyuncs.com", "alibaba"),
        ("dashscope", "alibaba-cn"),
        ("ark.cn-beijing.volces.com", "volcengine"),
        ("volces.com", "volcengine"),
        ("volcengine", "volcengine"),
        ("api.moonshot.cn", "moonshotai-cn"),
        ("api.moonshot.ai", "moonshotai"),
        ("moonshot.host", "moonshotai"),
        ("moonshotai-cn", "moonshotai-cn"),
        ("moonshotai", "moonshotai"),
        ("moonshot", "moonshotai-cn"),
        ("api.minimax.cn", "minimax-cn"),
        ("api.minimax.io", "minimax"),
        ("minimax-cn", "minimax-cn"),
        ("minimax", "minimax-cn"),
        ("api.x.ai", "xai"),
        ("x.ai", "xai"),
        ("ollama.com", "ollama-cloud"),
        ("ollama", "ollama-cloud"),
        ("integrate.api.nvidia.com", "nvidia"),
        ("nvidia", "nvidia"),
        ("api.groq.com", "groq"),
        ("groq", "groq"),
        ("api.mistral.ai", "mistral"),
        ("mistral", "mistral"),
    ];

    private readonly Func<string?> _cacheDirProvider;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly HttpClient? _ownedHttp;
    private readonly HttpClient? _http;
    private readonly Uri _endpoint;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _gate = new();

    private Snapshot _snapshot = Snapshot.Empty;
    private string? _cachedDataPath;
    private DateTime _cachedWriteUtc;
    private long _cachedLength;
    private long _lastNetworkRefreshTicks;
    private DateTimeOffset? _lastNetworkRefreshUtc;
    private int _disposed;

    public ModelsDevCatalog(
        Func<string?> cacheDirProvider,
        HttpClient? httpClient = null,
        Uri? endpoint = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _cacheDirProvider = cacheDirProvider ?? throw new ArgumentNullException(nameof(cacheDirProvider));
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _endpoint = endpoint ?? new Uri("https://models.dev/api.json");

        // Only the default client gets the hardened handler; an injected client (tests) keeps full
        // control over its own transport.
        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression =
                    DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            _ownedHttp = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(15),
            };
            _http = _ownedHttp;
        }
        else
        {
            _http = httpClient;
        }
    }

    /// <summary>Current in-memory snapshot (may be empty until a load/refresh happens).</summary>
    public int ProviderCount => _snapshot.Providers.Count;

    /// <summary>Current in-memory snapshot (may be empty until a load/refresh happens).</summary>
    public int ModelCount => _snapshot.Providers.Sum(static p => p.Models.Count);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _ownedHttp?.Dispose();
        _refreshGate.Dispose();
    }

    /// <summary>
    /// Refresh the catalog. Coalesces concurrent calls, reuses a disk cache younger than 24h when
    /// <paramref name="forceRefresh"/> is <c>false</c>, revalidates with <c>If-None-Match</c>+
    /// <c>ETag</c>, and never throws for network/parse failures (returns <c>Success = false</c>).
    /// </summary>
    public async Task<ModelsDevRefreshResult> EnsureFreshAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return BuildFailure("models.dev catalog disposed");

        try
        {
            await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ModelsDevRefreshResult.Failed("models.dev refresh cancelled");
        }
        catch (ObjectDisposedException)
        {
            return BuildFailure("models.dev catalog disposed");
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return BuildFailure("models.dev catalog disposed");
            return await RefreshUnderGateAsync(forceRefresh, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ModelsDevRefreshResult.Failed("models.dev refresh cancelled");
        }
        catch (Exception ex)
        {
            return BuildFailure(ex.Message);
        }
        finally
        {
            try
            {
                _refreshGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if disposed concurrently while exiting.
            }
        }
    }

    private async Task<ModelsDevRefreshResult> RefreshUnderGateAsync(bool forceRefresh, CancellationToken ct)
    {
        var dir = TryGetCacheDir();
        if (dir is null)
            return BuildFailure("models.dev cache directory unavailable from local cache");

        var dataPath = Path.Combine(dir, CacheFileName);
        var metaPath = Path.Combine(dir, MetaFileName);
        var now = _utcNow();

        // Coalescing: a concurrent caller that queued behind an actual network refresh reuses
        // the snapshot that refresh just produced instead of firing a second HTTP request.
        // A disk-cache hit (forceRefresh: false) never suppresses a manual forceRefresh: true.
        var netTicks = Volatile.Read(ref _lastNetworkRefreshTicks);
        if (netTicks != 0
            && _snapshot.Providers.Count > 0
            && Stopwatch.GetElapsedTime(netTicks, Stopwatch.GetTimestamp()) < CoalesceWindow)
        {
            DateTimeOffset? fetchedAt;
            lock (_gate)
            {
                fetchedAt = _lastNetworkRefreshUtc;
            }
            return BuildFromSnapshot(_snapshot, FromCache: true, fetchedAt ?? now);
        }

        if (!forceRefresh)
        {
            var meta = ReadMeta(metaPath);
            var validCache = meta?.FetchedAtUtc is { } fetchedAt
                && now - fetchedAt < CacheTtl
                && File.Exists(dataPath);

            if (validCache)
            {
                var snapshot = LoadSnapshotFromPath(dataPath);
                if (snapshot is not null)
                {
                    lock (_gate)
                    {
                        _snapshot = snapshot;
                        TryRecordCachedFileMetaLocked(dataPath);
                    }
                    return new ModelsDevRefreshResult(
                        true, snapshot.Providers.Count, snapshot.Providers.Sum(static p => p.Models.Count),
                        FromCache: true, meta!.FetchedAtUtc, Message: null);
                }
            }
        }

        var etag = ReadMeta(metaPath)?.Etag;
        var http = _http;

        using var req = new HttpRequestMessage(HttpMethod.Get, _endpoint);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(etag))
        {
            if (etag.StartsWith("W/", StringComparison.Ordinal))
                req.Headers.TryAddWithoutValidation("If-None-Match", etag);
            else if (EntityTagHeaderValue.TryParse(etag, out var tag))
                req.Headers.IfNoneMatch.Add(tag);
            else
                req.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        HttpResponseMessage resp;
        try
        {
            resp = await http!.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return BuildFailure($"models.dev request failed: {ex.Message}");
        }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.NotModified)
            {
                // Refresh the fetchedAt timestamp so the TTL window restarts, keep the data file.
                var existingMeta = ReadMeta(metaPath) ?? new ModelsDevMeta(null, null);
                var refreshedMeta = existingMeta with
                {
                    Etag = resp.Headers.ETag?.ToString() ?? existingMeta.Etag,
                    FetchedAtUtc = now,
                };
                TryWriteAtomic(metaPath, SerializeMeta(refreshedMeta));

                var snapshot = File.Exists(dataPath)
                    ? LoadSnapshotFromPath(dataPath)
                    : null;
                snapshot ??= _snapshot;
                lock (_gate)
                {
                    _snapshot = snapshot ?? Snapshot.Empty;
                    TryRecordCachedFileMetaLocked(dataPath);
                    _lastNetworkRefreshUtc = now;
                    Volatile.Write(ref _lastNetworkRefreshTicks, Stopwatch.GetTimestamp());
                }

                var providers = _snapshot.Providers.Count;
                return new ModelsDevRefreshResult(
                    true, providers, _snapshot.Providers.Sum(static p => p.Models.Count),
                    FromCache: true, now, Message: null);
            }

            if (!resp.IsSuccessStatusCode)
                return BuildFailure($"models.dev returned HTTP {(int)resp.StatusCode}");

            string body;
            try
            {
                body = await BoundedHttp.ReadBodyAsync(resp, MaxCatalogBytes, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return BuildFailure($"models.dev body: {ex.Message}");
            }

            // Parse & validate BEFORE touching the disk cache: a bad payload must never clobber
            // the last good snapshot.
            var parsed = ParseSnapshot(body);
            if (parsed is null)
                return BuildFailure("models.dev payload was not a valid catalog");

            try
            {
                Directory.CreateDirectory(dir);
                var tmp = dataPath + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, body);
                File.Move(tmp, dataPath, overwrite: true);

                var newEtag = resp.Headers.ETag?.ToString();
                TryWriteAtomic(metaPath, SerializeMeta(new ModelsDevMeta(newEtag, now)));
            }
            catch (Exception ex)
            {
                return BuildFailure($"models.dev cache write failed: {ex.Message}");
            }

            lock (_gate)
            {
                _snapshot = parsed;
                TryRecordCachedFileMetaLocked(dataPath);
                _lastNetworkRefreshUtc = now;
                Volatile.Write(ref _lastNetworkRefreshTicks, Stopwatch.GetTimestamp());
            }

            return new ModelsDevRefreshResult(
                true, parsed.Providers.Count, parsed.Providers.Sum(static p => p.Models.Count),
                FromCache: false, now, Message: null);
        }
    }

    private void TryRecordCachedFileMetaLocked(string dataPath)
    {
        try
        {
            var info = new FileInfo(dataPath);
            if (info.Exists)
            {
                _cachedDataPath = dataPath;
                _cachedWriteUtc = info.LastWriteTimeUtc;
                _cachedLength = info.Length;
                return;
            }
        }
        catch
        {
            // Ignore transient filesystem inspection failures.
        }
        _cachedDataPath = null;
    }

    private ModelsDevRefreshResult BuildFailure(string message)
    {
        // Preserve whatever we already have (memory first, then stale disk cache) so lookups keep
        // working after an offline/timeout/parse failure.
        var snapshot = GetSnapshot();
        return new ModelsDevRefreshResult(
            false,
            snapshot.Providers.Count,
            snapshot.Providers.Sum(static p => p.Models.Count),
            FromCache: snapshot.Providers.Count > 0,
            FetchedAtUtc: ReadMeta(TryGetCacheDir() is { } dir ? Path.Combine(dir, MetaFileName) : null)?.FetchedAtUtc,
            Message: message);
    }

    private static ModelsDevRefreshResult BuildFromSnapshot(Snapshot snapshot, bool FromCache, DateTimeOffset now) =>
        new(
            true,
            snapshot.Providers.Count,
            snapshot.Providers.Sum(static p => p.Models.Count),
            FromCache,
            now,
            Message: null);

    /// <summary>
    /// Resolve a model entry by ID, optionally guided by <paramref name="baseUrl"/> /
    /// <paramref name="providerName"/>. Never blocks on the network: it only reads the local disk
    /// cache (lazily, re-checking file write time/length) and ignores corrupt caches cleanly.
    /// </summary>
    public ModelsDevModelEntry? Resolve(string? modelId, string? baseUrl = null, string? providerName = null)
    {
        var query = modelId?.Trim();
        if (string.IsNullOrEmpty(query))
            return null;

        var snapshot = GetSnapshot();
        if (snapshot.Providers.Count == 0)
            return null;

        var providerSlug = InferProviderSlug(baseUrl, providerName);
        return ResolveInSnapshot(snapshot, query, providerSlug);
    }

    // ── Lookup engine ───────────────────────────────────────────────────────────────────────────

    private static ModelsDevModelEntry? ResolveInSnapshot(Snapshot snapshot, string query, string? providerSlug)
    {
        // 1. Exact (providerSlug, modelId) when a hint is available.
        if (providerSlug is not null
            && snapshot.TryGetProvider(providerSlug, out var hintedProvider)
            && hintedProvider!.TryGetModel(query, out var hinted))
        {
            return hinted;
        }

        // 2. Exact canonical_model_id (e.g. "deepseek/deepseek-v4.1-flash").
        if (snapshot.FindCanonical(query) is { } canonical)
            return canonical;

        // 3. Exact bare model.id across all providers, direct providers ranked first.
        if (snapshot.FindBare(query) is { } bare)
            return bare;

        // 4. Slash-qualified IDs ("auto/deepseek-v4.1-flash", "openai/gpt-5.4").
        var slash = query.LastIndexOf('/');
        if (slash > 0 && slash < query.Length - 1)
        {
            var first = query[..slash];
            var rest = query[(slash + 1)..];

            if (snapshot.TryGetProvider(first, out var firstProvider)
                && firstProvider!.TryGetModel(rest, out var qualified))
            {
                return qualified;
            }

            var restEntry = ResolveInSnapshot(snapshot, rest, providerSlug: null);
            if (restEntry is not null)
                return restEntry;
        }

        // 5. Date-suffix fallback, only when the exact lookups above failed.
        return ResolveByDateSuffix(snapshot, query);
    }

    private static ModelsDevModelEntry? ResolveByDateSuffix(Snapshot snapshot, string query)
    {
        // Strip a trailing -YYYYMMDD / -YYYY-MM-DD / -MMDD date suffix from the QUERY.
        var stripped = StripDateSuffix(query);
        if (stripped is not null)
        {
            if (snapshot.FindCanonical(stripped) is { } strippedCanonical)
                return strippedCanonical;
            if (snapshot.FindBare(stripped) is { } strippedBare)
                return strippedBare;
        }

        // Match an entry whose bare id (or canonical bare id) equals "<query>-<digits>".
        var prefix = query + "-";
        ModelsDevModelEntry? found = null;
        foreach (var provider in snapshot.Providers)
        {
            foreach (var model in provider.Models)
            {
                if (!model.ModelId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                var suffix = model.ModelId[prefix.Length..];
                if (!IsAllDigits(suffix))
                    continue;
                if (found is not null && !string.Equals(found.ModelId, model.ModelId, StringComparison.OrdinalIgnoreCase))
                    return null; // ambiguous across distinct ids → refuse to guess
                if (found is null || (!IsDirectProvider(found.ProviderSlug) && IsDirectProvider(model.ProviderSlug)))
                    found = model;
            }
        }

        if (found is not null)
            return found;

        foreach (var (canonicalId, owners) in snapshot.Canonical)
        {
            var bare = BareCanonicalId(canonicalId);
            if (bare is null || !bare.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            var suffix = bare[prefix.Length..];
            if (!IsAllDigits(suffix))
                continue;
            foreach (var model in owners)
            {
                if (found is not null && !string.Equals(found.ModelId, model.ModelId, StringComparison.OrdinalIgnoreCase))
                    return null;
                if (found is null || (!IsDirectProvider(found.ProviderSlug) && IsDirectProvider(model.ProviderSlug)))
                    found = model;
            }
        }

        return found;
    }

    private static bool IsDirectProvider(string providerSlug) =>
        DirectProviderSlugs.Contains(providerSlug);

    private static string? BareCanonicalId(string canonicalId)
    {
        var slash = canonicalId.LastIndexOf('/');
        return slash >= 0 && slash < canonicalId.Length - 1 ? canonicalId[(slash + 1)..] : canonicalId;
    }

    private static string? StripDateSuffix(string value)
    {
        // -YYYY-MM-DD
        if (value.Length >= 11)
        {
            var tail = value[^11..];
            if (tail[0] == '-'
                && tail[1..5].All(char.IsAsciiDigit)
                && tail[5] == '-'
                && tail[6..8].All(char.IsAsciiDigit)
                && tail[8] == '-'
                && tail[9..11].All(char.IsAsciiDigit)
                && IsValidMonthDay(tail[6..8], tail[9..11]))
            {
                return value[..^11];
            }
        }

        // -YYYYMMDD
        if (value.Length >= 9
            && value[^9] == '-'
            && value[^8..].All(char.IsAsciiDigit)
            && IsValidMonthDay(value[^4..^2], value[^2..]))
        {
            return value[..^9];
        }

        // -MMDD (validate calendar month 01..12 and day 01..31 so -1024 / -4096 are never stripped)
        if (value.Length >= 5
            && value[^5] == '-'
            && value[^4..].All(char.IsAsciiDigit)
            && IsValidMonthDay(value[^4..^2], value[^2..]))
        {
            return value[..^5];
        }

        return null;
    }

    private static bool IsValidMonthDay(string monthStr, string dayStr) =>
        int.TryParse(monthStr, out var m) && m is >= 1 and <= 12
        && int.TryParse(dayStr, out var d) && d is >= 1 and <= 31;

    private static bool IsAllDigits(string value) =>
        value.Length > 0 && value.All(char.IsAsciiDigit);

    /// <summary>Map a base URL host / provider name to a models.dev provider slug hint.</summary>
    public static string? InferProviderSlug(string? baseUrl, string? providerName)
    {
        if (!string.IsNullOrWhiteSpace(baseUrl)
            && Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
            && !string.IsNullOrEmpty(uri.Host))
        {
            var host = uri.Host.ToLowerInvariant();
            foreach (var (needle, slug) in ProviderHints)
            {
                if (host == needle || host.EndsWith("." + needle, StringComparison.Ordinal))
                    return slug;
            }
        }

        if (!string.IsNullOrWhiteSpace(providerName))
        {
            var name = providerName.Trim().ToLowerInvariant();
            foreach (var (needle, slug) in ProviderHints)
            {
                if (name.Contains(needle, StringComparison.Ordinal))
                    return slug;
            }
        }

        // Only trust an explicit slug as a "known provider" prefix when a catalog provider matches it.
        return null;
    }

    // ── Snapshot loading ────────────────────────────────────────────────────────────────────────

    private Snapshot GetSnapshot()
    {
        string? dir;
        try
        {
            dir = TryGetCacheDir();
        }
        catch
        {
            return _snapshot;
        }

        if (dir is null)
            return _snapshot;

        var dataPath = Path.Combine(dir, CacheFileName);

        DateTime writeUtc;
        long length;
        try
        {
            var info = new FileInfo(dataPath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxCatalogBytes)
                return _snapshot;
            writeUtc = info.LastWriteTimeUtc;
            length = info.Length;
        }
        catch
        {
            return _snapshot;
        }

        lock (_gate)
        {
            if (_cachedDataPath is not null
                && string.Equals(_cachedDataPath, dataPath, StringComparison.Ordinal)
                && _cachedWriteUtc == writeUtc
                && _cachedLength == length)
            {
                return _snapshot;
            }

            var loaded = LoadSnapshotFromPath(dataPath);
            if (loaded is not null)
            {
                _snapshot = loaded;
                _cachedDataPath = dataPath;
                _cachedWriteUtc = writeUtc;
                _cachedLength = length;
            }
            return _snapshot;
        }
    }

    private static Snapshot? LoadSnapshotFromPath(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxCatalogBytes)
                return null;
            return ParseSnapshot(File.ReadAllText(path));
        }
        catch
        {
            // Corrupt / unreadable / racing cache is treated as "no cache": lookups simply miss.
            return null;
        }
    }

    private static Snapshot? ParseSnapshot(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var providers = new List<ProviderModels>();
            foreach (var providerProp in doc.RootElement.EnumerateObject())
            {
                if (providerProp.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var slug = providerProp.Name.Trim();
                if (slug.Length == 0)
                    continue;

                if (!providerProp.Value.TryGetProperty("models", out var modelsEl)
                    || modelsEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var models = new List<ModelsDevModelEntry>();
                foreach (var modelProp in modelsEl.EnumerateObject())
                {
                    if (modelProp.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    var entry = ParseModel(slug, modelProp.Name, modelProp.Value);
                    if (entry is not null)
                        models.Add(entry);
                }

                providers.Add(new ProviderModels(slug, models));
            }

            if (providers.Count == 0
                || providers.Sum(static p => p.Models.Count) == 0)
            {
                return null;
            }

            var canonical = new Dictionary<string, List<ModelsDevModelEntry>>(StringComparer.OrdinalIgnoreCase);
            var bare = new Dictionary<string, List<ModelsDevModelEntry>>(StringComparer.OrdinalIgnoreCase);

            foreach (var provider in providers)
            {
                foreach (var model in provider.Models)
                {
                    if (!bare.TryGetValue(model.ModelId, out var list))
                    {
                        list = [];
                        bare[model.ModelId] = list;
                    }
                    list.Add(model);

                    foreach (var cid in model.AllCanonicalIds())
                    {
                        if (!canonical.TryGetValue(cid, out var owners))
                        {
                            owners = [];
                            canonical[cid] = owners;
                        }
                        owners.Add(model);
                    }
                }
            }

            // Ties on a shared id: direct first-party providers rank ahead of gateways/aggregators.
            foreach (var list in bare.Values)
                list.Sort(static (a, b) => RankProvider(a.ProviderSlug).CompareTo(RankProvider(b.ProviderSlug)));
            foreach (var list in canonical.Values)
                list.Sort(static (a, b) => RankProvider(a.ProviderSlug).CompareTo(RankProvider(b.ProviderSlug)));

            return new Snapshot(providers, canonical, bare);
        }
    }

    private static ModelsDevModelEntry? ParseModel(string providerSlug, string key, JsonElement el)
    {
        var modelId = ReadString(el, "id")?.Trim();
        if (string.IsNullOrEmpty(modelId)) modelId = key.Trim();
        if (string.IsNullOrEmpty(modelId)) return null;

        var displayName = ReadString(el, "name")?.Trim();
        var canonical = ReadString(el, "canonical_model_id")?.Trim();

        long? context = null;
        long? output = null;
        if (el.TryGetProperty("limit", out var limit) && limit.ValueKind == JsonValueKind.Object)
        {
            context = ClampPositive(ReadInt64(limit, "context"), MaxPlausibleContextWindow);
            output = ClampPositive(ReadInt64(limit, "output"), MaxPlausibleOutputTokens);
        }

        bool vision = false, pdf = false, audio = false, video = false;
        if (el.TryGetProperty("modalities", out var mods) && mods.ValueKind == JsonValueKind.Object
            && mods.TryGetProperty("input", out var inputMods) && inputMods.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in inputMods.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.String) continue;
                var value = m.GetString();
                if (string.Equals(value, "image", StringComparison.OrdinalIgnoreCase)) vision = true;
                else if (string.Equals(value, "pdf", StringComparison.OrdinalIgnoreCase)) pdf = true;
                else if (string.Equals(value, "audio", StringComparison.OrdinalIgnoreCase)) audio = true;
                else if (string.Equals(value, "video", StringComparison.OrdinalIgnoreCase)) video = true;
            }
        }

        var toolCall = ReadBool(el, "tool_call");
        var structured = ReadBool(el, "structured_output");
        var reasoning = ReadBool(el, "reasoning") ?? false;

        string[]? reasoningLevels = null;
        if (reasoning
            && el.TryGetProperty("reasoning_options", out var opts)
            && opts.ValueKind == JsonValueKind.Array)
        {
            var levels = new List<string>();
            foreach (var opt in opts.EnumerateArray())
            {
                if (opt.ValueKind != JsonValueKind.Object) continue;
                if (!opt.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
                    continue;
                if (typeEl.GetString() is not { Length: > 0 } type) continue;
                if (string.Equals(type, "toggle", StringComparison.OrdinalIgnoreCase))
                {
                    levels.Add("on");
                    levels.Add("off");
                }
                else if (opt.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array)
                {
                    foreach (var v in values.EnumerateArray())
                    {
                        if (v.ValueKind != JsonValueKind.String) continue;
                        var level = v.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(level)
                            && !levels.Contains(level, StringComparer.OrdinalIgnoreCase))
                        {
                            levels.Add(level);
                        }
                    }
                }
            }
            if (levels.Count > 0) reasoningLevels = [.. levels];
        }

        return new ModelsDevModelEntry(
            modelId,
            string.IsNullOrWhiteSpace(displayName) ? null : displayName,
            providerSlug,
            context,
            output,
            vision,
            pdf,
            audio,
            video,
            toolCall,
            structured,
            reasoning,
            reasoningLevels)
        {
            CanonicalModelId = string.IsNullOrWhiteSpace(canonical) ? null : canonical,
        };
    }

    private static int RankProvider(string slug) =>
        DirectProviderSlugs.Contains(slug) ? 0 : 1;

    private static string? ReadString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? ReadBool(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    private static long? ReadInt64(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number) return null;
        if (v.TryGetInt64(out var l)) return l;
        if (v.TryGetDouble(out var d)
            && !double.IsNaN(d)
            && !double.IsInfinity(d)
            && d >= 1.0
            && d <= long.MaxValue)
        {
            return (long)Math.Round(d);
        }
        return null;
    }

    private static long? ClampPositive(long? value, long max) =>
        value is >= 1 and var v && v <= max ? value : null;

    // ── Meta / cache helpers ────────────────────────────────────────────────────────────────────

    private string? TryGetCacheDir()
    {
        var dir = _cacheDirProvider();
        return string.IsNullOrWhiteSpace(dir) ? null : dir;
    }

    private static ModelsDevMeta? ReadMeta(string? metaPath)
    {
        if (metaPath is null || !File.Exists(metaPath)) return null;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(metaPath)) as JsonObject;
            if (node is null) return null;
            var etag = node["etag"] is JsonValue ev && ev.TryGetValue<string>(out var s) ? s : null;
            DateTimeOffset? fetchedAt = null;
            if (node["fetchedAtUtc"] is JsonValue fv)
            {
                if (fv.TryGetValue<string>(out var iso) && DateTimeOffset.TryParse(iso, out var parsed))
                    fetchedAt = parsed;
                else if (fv.TryGetValue<long>(out var ms))
                    fetchedAt = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }
            return new ModelsDevMeta(etag, fetchedAt);
        }
        catch
        {
            return null;
        }
    }

    private static string SerializeMeta(ModelsDevMeta meta)
    {
        var obj = new JsonObject();
        if (!string.IsNullOrWhiteSpace(meta.Etag)) obj["etag"] = meta.Etag;
        if (meta.FetchedAtUtc is { } fetched) obj["fetchedAtUtc"] = fetched.ToString("o");
        return obj.ToJsonString();
    }

    private static void TryWriteAtomic(string path, string content)
    {
        try
        {
            var tmp = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, content);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Meta is best-effort bookkeeping; never fail the refresh on a cache-dir hiccup.
        }
    }

    private sealed record ModelsDevMeta(string? Etag, DateTimeOffset? FetchedAtUtc);

    /// <summary>Provider slug → its models, indexed by bare model ID (case-insensitive).</summary>
    private sealed class ProviderModels(string slug, List<ModelsDevModelEntry> models)
    {
        private readonly Dictionary<string, ModelsDevModelEntry> _byId = BuildIndex(models);

        public string Slug { get; } = slug;

        public List<ModelsDevModelEntry> Models { get; } = models;

        public bool TryGetModel(string modelId, out ModelsDevModelEntry? entry) =>
            _byId.TryGetValue(modelId, out entry);

        private static Dictionary<string, ModelsDevModelEntry> BuildIndex(List<ModelsDevModelEntry> models)
        {
            var byId = new Dictionary<string, ModelsDevModelEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var model in models)
                byId.TryAdd(model.ModelId, model);
            return byId;
        }
    }

    private sealed record Snapshot(
        List<ProviderModels> Providers,
        Dictionary<string, List<ModelsDevModelEntry>> Canonical,
        Dictionary<string, List<ModelsDevModelEntry>> Bare)
    {
        public static readonly Snapshot Empty = new(
            [], new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));

        public ModelsDevModelEntry? FindCanonical(string id) =>
            Canonical.TryGetValue(id, out var owners) && owners.Count > 0 ? owners[0] : null;

        public ModelsDevModelEntry? FindBare(string id) =>
            Bare.TryGetValue(id, out var owners) && owners.Count > 0 ? owners[0] : null;

        public bool TryGetProvider(string slug, out ProviderModels? provider)
        {
            foreach (var p in Providers)
            {
                if (string.Equals(p.Slug, slug, StringComparison.OrdinalIgnoreCase))
                {
                    provider = p;
                    return true;
                }
            }
            provider = null;
            return false;
        }
    }
}
