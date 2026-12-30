using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Host;

namespace ZCode.Host.Security;

public sealed record OAuthProviderMeta(string Id, string DisplayName, int Order);

public sealed record OAuthStartInfo(string Provider, string AuthorizeUrl, string State);

public sealed record OAuthUserInfo(string Id, string Username, string DisplayName, string? AvatarUrl);

/// <summary>
/// Pure .NET 10 NativeAOT port of <c>zcode-core/src/oauth.rs</c>.
/// Manages <c>bigmodel</c>, <c>zai</c>, and <c>zai_cn</c> OAuth polling flows,
/// <c>zai</c> business-login token exchange, JWT expiry checks, and encrypted persistence
/// in <see cref="CredentialStore"/>.
/// </summary>
public sealed class OAuthClient : IDisposable
{
    public const int OAuthTimeoutMs = 300_000;
    public const int HttpTimeoutMs = 20_000;
    public const string DefaultApiBase = "https://zcode.z.ai/api/v1";
    public const string DefaultTokenUrl = "https://zcode.z.ai/api/v1/oauth/token";
    public const string DefaultBusinessLoginUrl = "https://api.z.ai/api/auth/z/login";
    public const string DefaultWebsiteOrigin = "https://zcode.z.ai";
    public const string DefaultAppVersion = "4.0.0";

    /// <summary>Hard cap on any OAuth response body parsed by this client.</summary>
    public const int MaxOAuthResponseBytes = 256 * 1024;

    public static readonly OAuthProviderMeta[] SupportedProviders =
    [
        new("bigmodel", "BigModel", 0),
        new("zai", "Z.ai", 1),
        new("zai_cn", "Z.ai (CN)", 2),
    ];

    private sealed class PendingFlow
    {
        public required string Provider { get; init; }
        public required string FlowId { get; init; }
        public required string State { get; init; }
        public required string PollToken { get; init; }
        public required string AuthorizeUrl { get; init; }
        public required DateTimeOffset Deadline { get; init; }
        public required TimeSpan PollInterval { get; init; }
        public DateTimeOffset NextPollAt { get; set; }
    }

    private readonly CredentialStore _store;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly Lock _flowGate = new();
    private PendingFlow? _pending;

    public OAuthClient(CredentialStore store, HttpClient? httpClient = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _ownsHttpClient = httpClient is null;
        // Only the default client gets the hardened handler (no redirects, bounded reads); an
        // injected client is respected verbatim.
        _http = httpClient ?? new HttpClient(BoundedHttp.CreateDefaultHandler())
        {
            Timeout = TimeSpan.FromMilliseconds(HttpTimeoutMs),
        };
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }

    public string ApiBase =>
        NonEmptyEnv("ZCODE_GUI_OAUTH_API_BASE")
        ?? NonEmptyEnv("ZCODE_API_BASE")
        ?? DefaultApiBase;

    public string AppVersion => NonEmptyEnv("ZCODE_GUI_OAUTH_APP_VERSION") ?? DefaultAppVersion;
    public string WebsiteOrigin => NonEmptyEnv("ZCODE_GUI_OAUTH_WEBSITE_ORIGIN") ?? DefaultWebsiteOrigin;
    public string BusinessLoginUrl => NonEmptyEnv("ZAI_BUSINESS_LOGIN_URL") ?? DefaultBusinessLoginUrl;

    public IReadOnlyList<OAuthProviderMeta> GetProviders() => SupportedProviders;

    public string? GetActiveProvider()
    {
        try
        {
            var active = _store.Get("oauth:active_provider")?.Trim();
            return IsSupportedProvider(active) ? active : null;
        }
        catch
        {
            return null;
        }
    }

    public JsonObject? GetSessionUser()
    {
        var active = GetActiveProvider();
        if (active is null) return null;

        var jwt = _store.Get("zcodejwttoken");
        if (string.IsNullOrWhiteSpace(jwt) || IsJwtExpired(jwt))
            return null;

        var userJson = _store.Get($"oauth:{active}:user_info");
        if (string.IsNullOrWhiteSpace(userJson))
            return null;

        try
        {
            return JsonNode.Parse(userJson) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    public static string? ExtractAccountLabel(JsonObject? user)
    {
        if (user is null) return null;
        foreach (var key in new[] { "displayName", "username", "name", "email", "id" })
        {
            if (user[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                return s.Trim();
        }
        return null;
    }

    public async Task<OAuthStartInfo> StartOAuthWithPollingAsync(string provider, CancellationToken ct = default)
    {
        var normalized = provider?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!IsSupportedProvider(normalized))
            throw new InvalidOperationException($"unsupported oauth provider: {provider}");

        var pollToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var initUrl = $"{ApiBase.TrimEnd('/')}/oauth/cli/init";

        using var req = new HttpRequestMessage(HttpMethod.Post, initUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pollToken);
        req.Headers.TryAddWithoutValidation("X-ZCode-App-Version", AppVersion);
        req.Content = new StringContent(
            new JsonObject { ["provider"] = normalized }.ToJsonString(),
            Encoding.UTF8,
            "application/json");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var body = await BoundedHttp.ReadBodyAsync(resp, MaxOAuthResponseBytes, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"oauth init failed: HTTP {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("code", out var codeEl) || codeEl.GetInt32() != 0)
            throw new InvalidOperationException($"oauth init rejected: code={codeEl}");

        var data = root.GetProperty("data");
        var flowId = data.GetProperty("flow_id").GetString()
            ?? throw new InvalidOperationException("oauth init missing flow_id");
        var rawAuthUrl = data.GetProperty("authorize_url").GetString()
            ?? throw new InvalidOperationException("oauth init missing authorize_url");

        if (!rawAuthUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("oauth authorize_url must be https");

        var authorizeUrl = SetDesktopRedirect(rawAuthUrl, normalized);
        var state = ExtractQueryParam(authorizeUrl, "state")
            ?? throw new InvalidOperationException("oauth authorize_url missing state");

        double intervalSec = data.TryGetProperty("poll_interval_sec", out var pi) && pi.TryGetDouble(out var d) && d >= 1.0
            ? d : 2.0;

        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddMilliseconds(OAuthTimeoutMs);
        if (data.TryGetProperty("expires_at", out var expEl) && expEl.TryGetInt64(out var expSec))
        {
            deadline = DateTimeOffset.FromUnixTimeSeconds(expSec);
        }

        lock (_flowGate)
        {
            _pending = new PendingFlow
            {
                Provider = normalized,
                FlowId = flowId,
                State = state,
                PollToken = pollToken,
                AuthorizeUrl = authorizeUrl,
                Deadline = deadline,
                PollInterval = TimeSpan.FromSeconds(intervalSec),
                NextPollAt = DateTimeOffset.UtcNow,
            };
        }

        return new OAuthStartInfo(normalized, authorizeUrl, state);
    }

    public async Task<JsonObject?> PollPendingAsync(CancellationToken ct = default)
    {
        PendingFlow? flow;
        lock (_flowGate)
        {
            flow = _pending;
            if (flow is null) return null;
            if (DateTimeOffset.UtcNow >= flow.Deadline)
            {
                _pending = null;
                throw new InvalidOperationException("oauth flow expired");
            }
            if (DateTimeOffset.UtcNow < flow.NextPollAt)
                return null;
            flow.NextPollAt = DateTimeOffset.UtcNow + flow.PollInterval;
        }

        var pollUrl = $"{ApiBase.TrimEnd('/')}/oauth/cli/poll/{Uri.EscapeDataString(flow.FlowId)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, pollUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", flow.PollToken);
        req.Headers.TryAddWithoutValidation("X-ZCode-App-Version", AppVersion);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return null; // Transient network error; keep polling
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        using (resp)
        {
            var codeInt = (int)resp.StatusCode;
            if (codeInt is >= 500 or 408 or 429)
                return null;

            var body = await BoundedHttp.ReadBodyAsync(resp, MaxOAuthResponseBytes, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                ClearPending(flow.FlowId);
                throw new InvalidOperationException($"oauth poll failed: HTTP {codeInt}");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            int apiCode = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
            if (apiCode != 0)
            {
                ClearPending(flow.FlowId);
                throw new InvalidOperationException(apiCode == 3004 ? "oauth flow expired" : $"oauth poll error: code={apiCode}");
            }

            var data = root.GetProperty("data");
            var status = data.TryGetProperty("status", out var s) ? s.GetString() : null;
            if (string.Equals(status, "pending", StringComparison.OrdinalIgnoreCase))
                return null;

            if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
            {
                ClearPending(flow.FlowId);
                var msg = data.TryGetProperty("error", out var e) ? e.GetString() : "oauth failed";
                throw new InvalidOperationException(msg ?? "oauth failed");
            }

            if (string.Equals(status, "ready", StringComparison.OrdinalIgnoreCase))
            {
                var session = await CompleteSessionAsync(flow.Provider, data, ct).ConfigureAwait(false);
                ClearPending(flow.FlowId);
                return session;
            }

            return null;
        }
    }

    public void CancelPending()
    {
        lock (_flowGate)
        {
            _pending = null;
        }
    }

    public void Logout(string? provider = null)
    {
        var updates = new List<(string, string?)>();
        if (!string.IsNullOrWhiteSpace(provider))
        {
            var norm = provider.Trim().ToLowerInvariant();
            updates.Add(($"oauth:{norm}:access_token", null));
            updates.Add(($"oauth:{norm}:refresh_token", null));
            updates.Add(($"oauth:{norm}:user_info", null));
            if (string.Equals(GetActiveProvider(), norm, StringComparison.Ordinal))
            {
                updates.Add(("oauth:active_provider", null));
                updates.Add(("zcodejwttoken", null));
                updates.Add(("oauth:linked_bigmodel", null));
            }
        }
        else
        {
            updates.Add(("oauth:active_provider", null));
            updates.Add(("zcodejwttoken", null));
            updates.Add(("oauth:linked_bigmodel", null));
            updates.Add(("oauth:session_revision", null));
            foreach (var p in SupportedProviders)
            {
                updates.Add(($"oauth:{p.Id}:access_token", null));
                updates.Add(($"oauth:{p.Id}:refresh_token", null));
                updates.Add(($"oauth:{p.Id}:user_info", null));
            }
        }

        _store.UpdateMany(updates);
    }

    /// <summary>
    /// Fail-closed JWT expiry check: anything that is not a well-formed JWT carrying a numeric
    /// <c>exp</c> claim is reported as expired, so a malformed or hostile token never keeps a session
    /// "signed in".
    /// </summary>
    public static bool IsJwtExpired(string jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt))
            return true;

        var parts = jwt.Split('.');
        if (parts.Length != 3)
            return true;

        try
        {
            var payloadBytes = Base64Url.DecodeFromChars(parts[1]);
            using var doc = JsonDocument.Parse(payloadBytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return true;
            if (!doc.RootElement.TryGetProperty("exp", out var expEl))
                return true;

            // exp may legally be an integer or a (numeric) JSON number. Compare the whole raw number
            // in double space first so an out-of-long-range value can never wrap into the past.
            const long FarFutureSec = 253_402_300_800L; // year 10000
            long expSec;
            if (expEl.ValueKind == JsonValueKind.Number)
            {
                if (!expEl.TryGetDouble(out var expDouble) || !double.IsFinite(expDouble))
                    return true;
                // Anything at/after year 10000 is effectively "never expires"; anything below 0 is past.
                if (expDouble >= FarFutureSec)
                    return false;
                if (expDouble < 0)
                    return true;
                expSec = (long)expDouble;
            }
            else if (expEl.ValueKind == JsonValueKind.String && long.TryParse(
                         expEl.GetString(), System.Globalization.NumberStyles.Integer,
                         System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                if (parsed >= FarFutureSec)
                    return false;
                expSec = parsed;
            }
            else
            {
                return true;
            }

            // Compare in seconds (30 s skew); expSec is already bounded to [0, FarFutureSec) above,
            // so `now + 30` can never overflow.
            var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return nowSec + 30 >= expSec;
        }
        catch
        {
            return true;
        }
    }

    // ── Internals ───────────────────────────────────────────────────────────────────────────────

    private async Task<JsonObject> CompleteSessionAsync(string provider, JsonElement data, CancellationToken ct)
    {
        string? accessToken = ExtractTokenFromNested(data, provider) ?? GetStr(data, "access_token");
        string? zcodeJwt = GetStr(data, "token");
        if (string.IsNullOrEmpty(accessToken))
            throw new InvalidOperationException("oauth completion missing access_token");

        if (provider == "zai")
        {
            accessToken = await ExchangeZaiBusinessTokenAsync(accessToken, ct).ConfigureAwait(false);
        }

        var updates = new List<(string, string?)>
        {
            ("oauth:active_provider", provider),
            ($"oauth:{provider}:access_token", accessToken),
            ("oauth:session_revision", Guid.NewGuid().ToString("D")),
        };

        if (!string.IsNullOrEmpty(zcodeJwt))
            updates.Add(("zcodejwttoken", zcodeJwt));

        if (provider == "bigmodel" && data.TryGetProperty("bigmodel", out var bm))
        {
            var refresh = GetStr(bm, "refresh_token") ?? GetStr(bm, "refreshToken");
            if (!string.IsNullOrEmpty(refresh))
                updates.Add(("oauth:bigmodel:refresh_token", refresh));
        }

        JsonObject userObj = new();
        if (data.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            if (provider == "bigmodel")
            {
                var id = GetStr(u, "user_id") ?? GetStr(u, "userId") ?? GetStr(u, "id") ?? string.Empty;
                var name = GetStr(u, "name") ?? GetStr(u, "email") ?? id;
                userObj["id"] = id;
                userObj["username"] = name;
                userObj["displayName"] = name;
                var avatar = GetStr(u, "avatar");
                if (!string.IsNullOrEmpty(avatar)) userObj["avatarUrl"] = avatar;
            }
            else
            {
                userObj = JsonNode.Parse(u.GetRawText()) as JsonObject ?? new JsonObject();
            }
            updates.Add(($"oauth:{provider}:user_info", userObj.ToJsonString()));
        }

        // Clear the other two providers' cached tokens
        foreach (var other in SupportedProviders)
        {
            if (other.Id == provider) continue;
            updates.Add(($"oauth:{other.Id}:access_token", null));
            updates.Add(($"oauth:{other.Id}:refresh_token", null));
            updates.Add(($"oauth:{other.Id}:user_info", null));
        }

        _store.UpdateMany(updates);
        return userObj;
    }

    private async Task<string> ExchangeZaiBusinessTokenAsync(string oauthToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, BusinessLoginUrl);
        req.Headers.TryAddWithoutValidation("X-ZCode-App-Version", AppVersion);
        req.Content = new StringContent(
            new JsonObject { ["token"] = oauthToken }.ToJsonString(),
            Encoding.UTF8,
            "application/json");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException("zai_oauth_required");

        var body = await BoundedHttp.ReadBodyAsync(resp, MaxOAuthResponseBytes, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("data", out var d))
        {
            var token = GetStr(d, "access_token") ?? GetStr(d, "accessToken");
            if (!string.IsNullOrEmpty(token)) return token;
        }
        throw new InvalidOperationException("zai_oauth_required");
    }

    internal string SetDesktopRedirect(string rawAuthUrl, string provider)
    {
        var desktopRedirect = $"{WebsiteOrigin.TrimEnd('/')}/app/oauth/login?redirect={Uri.EscapeDataString("zcode://oauth/callback")}&app_version={Uri.EscapeDataString(AppVersion)}";
        if (provider == "zai_cn")
            desktopRedirect += "&provider=zai_cn";

        var paramName = provider == "bigmodel" ? "redirect" : "redirect_uri";
        var encodedValue = Uri.EscapeDataString(desktopRedirect);

        var qIdx = rawAuthUrl.IndexOf('?');
        if (qIdx < 0)
            return $"{rawAuthUrl}?{paramName}={encodedValue}";

        var basePart = rawAuthUrl[..qIdx];
        var hashIdx = rawAuthUrl.IndexOf('#', qIdx + 1);
        var queryPart = hashIdx >= 0 ? rawAuthUrl[(qIdx + 1)..hashIdx] : rawAuthUrl[(qIdx + 1)..];
        var fragmentPart = hashIdx >= 0 ? rawAuthUrl[hashIdx..] : string.Empty;

        var pairs = queryPart.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var rebuilt = new List<string>(pairs.Length + 1);
        var replaced = false;
        foreach (var pair in pairs)
        {
            var eq = pair.IndexOf('=');
            var rawKey = eq >= 0 ? pair[..eq] : pair;
            var decodedKey = Uri.UnescapeDataString(rawKey);
            if (string.Equals(decodedKey, paramName, StringComparison.OrdinalIgnoreCase))
            {
                if (!replaced)
                {
                    rebuilt.Add($"{paramName}={encodedValue}");
                    replaced = true;
                }
                continue;
            }
            rebuilt.Add(pair);
        }

        if (!replaced)
            rebuilt.Add($"{paramName}={encodedValue}");

        return $"{basePart}?{string.Join('&', rebuilt)}{fragmentPart}";
    }

    private void ClearPending(string flowId)
    {
        lock (_flowGate)
        {
            if (_pending?.FlowId == flowId)
                _pending = null;
        }
    }

    private static string? ExtractTokenFromNested(JsonElement data, string provider)
    {
        var section = provider == "bigmodel" ? "bigmodel" : "zai";
        if (data.TryGetProperty(section, out var obj) && obj.ValueKind == JsonValueKind.Object)
            return GetStr(obj, "access_token") ?? GetStr(obj, "accessToken");
        return null;
    }

    private static string? ExtractQueryParam(string url, string key)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var q = uri.Query.TrimStart('?');
        foreach (var pair in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var k = Uri.UnescapeDataString(pair[..eq]);
            if (string.Equals(k, key, StringComparison.Ordinal))
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return null;
    }

    private static string? GetStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool IsSupportedProvider(string? id) =>
        id is "bigmodel" or "zai" or "zai_cn";

    private static string? NonEmptyEnv(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }
}
