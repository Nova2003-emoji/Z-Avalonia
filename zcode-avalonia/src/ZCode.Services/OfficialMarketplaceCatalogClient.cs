using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;

namespace ZCode.Services;

/// <summary>Result returned when syncing a remote official plugin marketplace catalog JSON.</summary>
public sealed record OfficialMarketplaceCatalogResult(
    bool Succeeded,
    string MarketplaceId,
    string? MarketplaceName,
    string? Description,
    PluginStoreEntryDto[] Plugins,
    string? ErrorMessage);

/// <summary>
/// Fetches the public official ZCode plugin marketplace catalog JSON
/// (<c>https://cdn-zcode.z.ai/zcode/official-plugin/marketplace.json</c>) cleanly without
/// leaking authentication headers or buffering unbounded response bodies.
/// </summary>
public interface IOfficialMarketplaceCatalogClient
{
    Task<OfficialMarketplaceCatalogResult> FetchAsync(
        string? catalogUrl = null,
        CancellationToken ct = default);
}

/// <summary>
/// NativeAOT-safe HTTP client for fetching the public official CDN <c>marketplace.json</c>.
/// Uses <see cref="HttpCompletionOption.ResponseHeadersRead"/>, enforces a hard byte limit,
/// sends zero credential/auth headers, disables cookies and redirects, and disposes all HTTP resources.
/// </summary>
public sealed class HttpOfficialMarketplaceCatalogClient : IOfficialMarketplaceCatalogClient, IDisposable
{
    /// <summary>Hard upper bound for a marketplace catalog payload (2 MiB).</summary>
    public const int MaxCatalogBytes = 2 * 1024 * 1024;

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly int _maxBytes;
    private readonly TimeSpan _timeout;
    private int _disposed;

    public HttpOfficialMarketplaceCatalogClient(
        HttpClient? httpClient = null,
        int maxBytes = MaxCatalogBytes,
        TimeSpan? timeout = null)
    {
        _maxBytes = Math.Max(1024, maxBytes);
        _timeout = timeout is { } t && t > TimeSpan.Zero ? t : DefaultTimeout;

        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
    }

    public async Task<OfficialMarketplaceCatalogResult> FetchAsync(
        string? catalogUrl = null,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Fail("目录客户端已释放");
        }

        var url = string.IsNullOrWhiteSpace(catalogUrl)
            ? OfficialMarketplaceConstants.ZcodeOfficialCdnUrl
            : catalogUrl.Trim();
        var fallbackId = ResolveFallbackMarketplaceId(url);

        if (!TryValidateCatalogUri(url, out var uri))
        {
            return Fail("不支持的市场目录地址（仅允许 HTTPS 或本机回环地址）", fallbackId);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.UserAgent.ParseAdd("ZCode-Avalonia/1.0");
            // Explicitly ensure no Authorization / Cookie headers are ever attached to public catalog requests.
            req.Headers.Authorization = null;
            req.Headers.Remove("Cookie");

            using var resp = await _http
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            var payload = await ReadBoundedAsync(resp, _maxBytes, timeoutCts.Token).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                return Fail($"市场目录请求失败（HTTP {(int)resp.StatusCode}）", fallbackId);
            }

            var catalog = JsonSerializer.Deserialize(payload, ZCodeJson.Info<OfficialMarketplaceCatalogDto>());
            if (catalog is null)
            {
                return Fail("市场目录 JSON 为空", fallbackId);
            }

            var marketplaceId = string.IsNullOrWhiteSpace(catalog.Name)
                ? fallbackId
                : catalog.Name.Trim();

            var plugins = MapEntries(catalog, marketplaceId);
            return new OfficialMarketplaceCatalogResult(
                Succeeded: true,
                MarketplaceId: marketplaceId,
                MarketplaceName: catalog.Name ?? marketplaceId,
                Description: catalog.Description ?? catalog.Metadata?.Description,
                Plugins: plugins,
                ErrorMessage: null);
        }
        catch (CatalogTooLargeException)
        {
            return Fail($"市场目录超过 {_maxBytes} 字节安全上限", fallbackId);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail("市场目录同步超时", fallbackId);
        }
        catch (JsonException ex)
        {
            return Fail("市场目录解析失败：" + ex.Message, fallbackId);
        }
        catch (Exception ex)
        {
            return Fail("市场目录同步失败：" + ex.Message, fallbackId);
        }
    }

    public static bool TryValidateCatalogUri(string url, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme == Uri.UriSchemeHttps)
        {
            uri = parsed;
            return true;
        }

        if (parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback)
        {
            uri = parsed;
            return true;
        }

        return false;
    }

    private static PluginStoreEntryDto[] MapEntries(
        OfficialMarketplaceCatalogDto catalog,
        string marketplaceId)
    {
        if (catalog.Plugins is not { Length: > 0 }) return [];

        var list = new List<PluginStoreEntryDto>(catalog.Plugins.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in catalog.Plugins)
        {
            if (string.IsNullOrWhiteSpace(item.Name)) continue;
            var name = item.Name.Trim();
            var resolvedId = !string.IsNullOrWhiteSpace(item.Id)
                ? item.Id.Trim()
                : $"{name}@{marketplaceId}";
            if (!seen.Add(resolvedId)) continue;

            var mergedTags = MergeTags(item.Tags, item.Keywords, item.Listing?.Tags);
            var author = ExtractAuthor(item.Author) ?? item.Listing?.Author;

            var hasTopLevelUi = (item.UiPages is { Length: > 0 })
                || (item.UiSurfaces is { Length: > 0 })
                || IsTruthyWebview(item.Webview);

            var componentTypes = item.ComponentTypes;
            if (hasTopLevelUi && (componentTypes is null || !componentTypes.Contains("ui", StringComparer.OrdinalIgnoreCase)))
            {
                componentTypes = componentTypes is null ? ["ui"] : [.. componentTypes, "ui"];
            }

            var listing = item.Listing;
            if (listing is null && hasTopLevelUi)
            {
                listing = new PluginStoreListingDto
                {
                    UiPages = item.UiPages,
                    UiSurfaces = item.UiSurfaces,
                    Webview = item.Webview,
                };
            }
            else if (listing is not null && hasTopLevelUi)
            {
                listing = listing with
                {
                    UiPages = listing.UiPages ?? item.UiPages,
                    UiSurfaces = listing.UiSurfaces ?? item.UiSurfaces,
                    Webview = listing.Webview ?? item.Webview,
                };
            }

            list.Add(new PluginStoreEntryDto
            {
                Id = resolvedId,
                PluginId = resolvedId,
                Name = name,
                Marketplace = marketplaceId,
                DisplayName = item.DisplayName ?? listing?.DisplayName,
                Description = item.Description,
                Version = item.Version,
                Category = item.Category ?? listing?.Category,
                Author = author,
                Homepage = item.Homepage ?? listing?.Homepage,
                Tags = mergedTags,
                ComponentTypes = componentTypes,
                Installed = false,
                Listing = listing,
            });
        }

        return list.ToArray();
    }

    private static string[]? MergeTags(string[]? tags, string[]? keywords, string[]? listingTags)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddAll(string[]? arr)
        {
            if (arr is null) return;
            foreach (var t in arr)
            {
                if (!string.IsNullOrWhiteSpace(t)) set.Add(t.Trim());
            }
        }
        AddAll(tags);
        AddAll(keywords);
        AddAll(listingTags);
        return set.Count == 0 ? null : set.ToArray();
    }

    private static string? ExtractAuthor(JsonElement? author)
    {
        if (!author.HasValue) return null;
        var el = author.Value;
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }
        if (el.ValueKind == JsonValueKind.Object &&
            el.TryGetProperty("name", out var nameProp) &&
            nameProp.ValueKind == JsonValueKind.String)
        {
            var s = nameProp.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }
        return null;
    }

    private static bool IsTruthyWebview(JsonElement? webview)
    {
        if (!webview.HasValue) return false;
        var el = webview.Value;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(el.GetString()),
            JsonValueKind.Array => el.GetArrayLength() > 0,
            JsonValueKind.Object => el.EnumerateObject().MoveNext(),
            _ => false,
        };
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            throw new CatalogTooLargeException();
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream(Math.Min(maxBytes, 64 * 1024));
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0) break;
            if (buffer.Length + read > maxBytes)
            {
                throw new CatalogTooLargeException();
            }
            buffer.Write(chunk, 0, read);
        }

        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(resp.Content.Headers.ContentType?.CharSet))
        {
            try
            {
                encoding = Encoding.GetEncoding(resp.Content.Headers.ContentType.CharSet.Trim('"', ' '));
            }
            catch
            {
                encoding = Encoding.UTF8;
            }
        }

        return encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static string ResolveFallbackMarketplaceId(string url) =>
        url.Contains("Z-Avalonia-Plugins", StringComparison.OrdinalIgnoreCase)
            ? OfficialMarketplaceConstants.ZAvaloniaPluginsId
            : OfficialMarketplaceConstants.ZcodeOfficialId;

    private static OfficialMarketplaceCatalogResult Fail(
        string message,
        string marketplaceId = OfficialMarketplaceConstants.ZcodeOfficialId) =>
        new(
            Succeeded: false,
            MarketplaceId: marketplaceId,
            MarketplaceName: marketplaceId,
            Description: null,
            Plugins: [],
            ErrorMessage: message);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    public sealed class CatalogTooLargeException : Exception
    {
        public CatalogTooLargeException()
            : base("Official marketplace catalog response exceeded configured byte limit.")
        {
        }
    }
}
