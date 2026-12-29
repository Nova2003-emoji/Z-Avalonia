using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;

namespace ZCode.Host.Security;

/// <summary>
/// Official Coding Plan quota for the already-signed-in OAuth account (BigModel / Z.AI).
/// Port of the Apache-2.0 <c>zai-org/ZCode</c> <c>bigmodelUsageQuotaProvider.ts</c> +
/// <c>codingPlanQuotaPresentation.ts</c>: reads the user's own access token from
/// <see cref="CredentialStore"/> and queries <c>/api/monitor/usage/quota/limit</c>.
/// <para>
/// Hard guarantees: zero outbound HTTP when the user is not signed in, no token found, or the
/// active provider has no Coding Plan endpoint. Every failure maps to a status, never an exception.
/// </para>
/// </summary>
public sealed class CodingPlanQuotaClient : IDisposable
{
    public const string StatusOk = "ok";
    public const string StatusUnauthenticated = "unauthenticated";
    public const string StatusNotConfigured = "not_configured";
    public const string StatusNoPlan = "no_plan";
    public const string StatusUnavailable = "unavailable";

    /// <summary>Hard cap for the quota body (same control-plane budget as other small JSON reads).</summary>
    public const int MaxQuotaResponseBytes = 256 * 1024;

    private const string QuotaPath = "/api/monitor/usage/quota/limit";
    private const string BigModelAccountKey = "account:bigmodel-individual-coding-plan";
    private const string ZaiAccountKey = "account:zai-individual-coding-plan";

    private readonly CredentialStore _credentials;
    private readonly OAuthClient _oauth;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<string, string?> _env;
    private readonly Func<DateTimeOffset> _utcNow;
    private int _disposed;

    public CodingPlanQuotaClient(
        CredentialStore credentials,
        OAuthClient oauth,
        HttpClient? httpClient = null,
        Func<string, string?>? envReader = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _oauth = oauth ?? throw new ArgumentNullException(nameof(oauth));
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(BoundedHttp.CreateDefaultHandler())
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        _env = envReader ?? Environment.GetEnvironmentVariable;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<CodingPlanQuotaResult> GetQuotaAsync(CancellationToken ct = default)
    {
        var fetchedAtMs = _utcNow().ToUnixTimeMilliseconds();
        try
        {
            // Step 1: signed in? Anything else is a zero-HTTP "unauthenticated".
            var activeProvider = _oauth.GetActiveProvider();
            var user = _oauth.GetSessionUser();
            if (activeProvider is null || user is null)
            {
                return new CodingPlanQuotaResult
                {
                    Status = StatusUnauthenticated,
                    FetchedAtMs = fetchedAtMs,
                };
            }

            // Step 2: provider family & endpoint.
            if (ResolveEndpoint(activeProvider) is not { } endpoint)
            {
                return new CodingPlanQuotaResult
                {
                    Status = StatusNotConfigured,
                    Provider = activeProvider,
                    FetchedAtMs = fetchedAtMs,
                };
            }

            // Step 3: token from the user's own credential store (no Bearer prefix is sent).
            var token = ResolveToken(activeProvider, user);
            if (string.IsNullOrWhiteSpace(token))
            {
                return new CodingPlanQuotaResult
                {
                    Status = StatusNotConfigured,
                    Provider = activeProvider,
                    FetchedAtMs = fetchedAtMs,
                };
            }

            // Step 4: bounded GET with the raw token in `authorization`.
            using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
            req.Headers.TryAddWithoutValidation("authorization", token);
            req.Headers.TryAddWithoutValidation("accept", "application/json");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            var statusCode = (int)resp.StatusCode;
            var body = string.Empty;
            if (statusCode is not (401 or 403))
            {
                body = await BoundedHttp.ReadBodyAsync(resp, MaxQuotaResponseBytes, ct).ConfigureAwait(false);
            }

            // Step 5: parse the official envelope.
            return ParseEnvelope(activeProvider, statusCode, body, fetchedAtMs);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Network failure, timeout, malformed body: a status, never an exception.
            return new CodingPlanQuotaResult
            {
                Status = StatusUnavailable,
                Message = "无法连接额度服务，请稍后重试",
                FetchedAtMs = fetchedAtMs,
            };
        }
    }

    private string? ResolveEndpoint(string provider)
    {
        switch (provider)
        {
            case "bigmodel":
                return Env("ZCODE_BIGMODEL_USAGE_QUOTA_URL")
                    ?? Env("BIGMODEL_USAGE_QUOTA_URL")
                    ?? TrimEnd(Env("BIGMODEL_API_BASE_URL") ?? "https://bigmodel.cn") + QuotaPath;
            case "zai":
            case "zai_cn":
                return TrimEnd(Env("ZAI_BUSINESS_BASE_URL") ?? "https://api.z.ai") + QuotaPath;
            default:
                return null;
        }
    }

    /// <summary>
    /// Order: the provider's coding-plan account key, the OAuth access token, then (BigModel only)
    /// the documented usage API key env. A leading <c>Bearer </c> is stripped because the quota
    /// endpoint wants the raw token.
    /// </summary>
    private string? ResolveToken(string provider, JsonObject user)
    {
        var rawId = user["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var id) ? id : null;
        var userId = string.IsNullOrWhiteSpace(rawId) ? null : rawId.Trim();
        var accountKey = provider switch
        {
            "bigmodel" => BigModelAccountKey,
            "zai" or "zai_cn" => ZaiAccountKey,
            _ => null,
        };

        if (accountKey is not null && userId is not null)
        {
            var scoped = $"account-provider:coding-plan:account:{accountKey}:account:{Uri.EscapeDataString(userId)}:api-key";
            if (NormalizeToken(ReadCredential(scoped)) is { } scopedToken) return scopedToken;
        }

        if (NormalizeToken(ReadCredential($"oauth:{provider}:access_token")) is { } oauthToken) return oauthToken;

        if (provider == "bigmodel")
        {
            var envKey = Env("ZCODE_BIGMODEL_USAGE_API_KEY") ?? Env("BIGMODEL_USAGE_API_KEY");
            if (NormalizeToken(envKey) is { } envToken) return envToken;
        }

        return null;
    }

    private string? ReadCredential(string key)
    {
        try
        {
            return _credentials.Get(key);
        }
        catch (CredentialStoreException)
        {
            return null;
        }
    }

    private static string? NormalizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        const string bearer = "Bearer ";
        if (trimmed.StartsWith(bearer, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[bearer.Length..].Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private CodingPlanQuotaResult ParseEnvelope(string provider, int statusCode, string body, long fetchedAtMs)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(body) ? "{}" : body);
        var root = doc.RootElement;

        var success = !root.TryGetProperty("success", out var successEl) ||
                      successEl.ValueKind != JsonValueKind.False;
        var code = TryGetLong(root, "code");
        var codeOk = code is null or 0 or 200;
        var msg = root.TryGetProperty("msg", out var msgEl) && msgEl.ValueKind == JsonValueKind.String
            ? msgEl.GetString()
            : root.TryGetProperty("message", out var messageEl) && messageEl.ValueKind == JsonValueKind.String
                ? messageEl.GetString()
                : null;

        var failed = statusCode is 401 or 403 || !success || !codeOk;
        if (failed)
        {
            if (msg is not null &&
                (msg.Contains("不存在coding plan", StringComparison.OrdinalIgnoreCase) ||
                 msg.Contains("没有资格", StringComparison.OrdinalIgnoreCase)))
            {
                return new CodingPlanQuotaResult
                {
                    Status = StatusNoPlan,
                    Provider = provider,
                    Message = SanitizeMessage(msg, statusCode),
                    FetchedAtMs = fetchedAtMs,
                };
            }

            return new CodingPlanQuotaResult
            {
                Status = StatusUnavailable,
                Provider = provider,
                Message = statusCode is 401 or 403 ? "登录状态已失效，请重新登录" : SanitizeMessage(msg, statusCode),
                FetchedAtMs = fetchedAtMs,
            };
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return new CodingPlanQuotaResult
            {
                Status = StatusUnavailable,
                Provider = provider,
                Message = "额度服务返回了无法识别的数据",
                FetchedAtMs = fetchedAtMs,
            };
        }

        var planName = FormatPlanName(GetString(data, "level"));
        var windows = new List<CodingPlanQuotaWindowDto>(3);
        if (data.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array)
        {
            foreach (var limit in limits.EnumerateArray())
            {
                if (limit.ValueKind != JsonValueKind.Object) continue;
                if (MapWindow(limit) is { } window) windows.Add(window);
            }
        }

        // Stable presentation order: 5-hour, weekly, monthly tools (official order).
        windows.Sort(static (a, b) => OrderOf(a.Kind).CompareTo(OrderOf(b.Kind)));

        return new CodingPlanQuotaResult
        {
            Status = StatusOk,
            Provider = provider,
            PlanName = planName,
            Windows = windows.ToArray(),
            FetchedAtMs = fetchedAtMs,
        };
    }

    private static int OrderOf(string kind) => kind switch
    {
        "five_hour" => 0,
        "weekly" => 1,
        "tool_monthly" => 2,
        _ => 3,
    };

    private static CodingPlanQuotaWindowDto? MapWindow(JsonElement limit)
    {
        var type = GetString(limit, "type") ?? string.Empty;
        string kind;
        string label;
        switch (type)
        {
            case "TOKENS_LIMIT":
            case "CREDIT_LIMIT":
            {
                var unit = TryGetLong(limit, "unit");
                var number = TryGetLong(limit, "number");
                if (unit == 3 && number == 5) (kind, label) = ("five_hour", "5 小时额度");
                else if (unit == 6) (kind, label) = ("weekly", "每周额度");
                else return null;
                break;
            }
            case "TIME_LIMIT":
                (kind, label) = ("tool_monthly", "月度工具额度");
                break;
            default:
                return null;
        }

        var rawPct = TryGetDouble(limit, "percentage");
        var usedPercent = rawPct is { } pct && double.IsFinite(pct) ? Math.Clamp(pct, 0, 100) : 0;
        return new CodingPlanQuotaWindowDto
        {
            Kind = kind,
            Label = label,
            UsedPercent = usedPercent,
            RemainingPercent = Math.Clamp(100 - usedPercent, 0, 100),
            CurrentValue = TryGetDouble(limit, "currentValue"),
            Usage = TryGetDouble(limit, "usage"),
            Remaining = TryGetDouble(limit, "remaining"),
            NextResetTimeMs = TryGetLong(limit, "nextResetTime"),
        };
    }

    public static string FormatPlanName(string? level)
    {
        if (string.IsNullOrWhiteSpace(level)) return "GLM Coding Plan";
        return level.Trim().ToLowerInvariant() switch
        {
            "pro" => "GLM Coding Pro",
            "max" => "GLM Coding Max",
            "lite" => "GLM Coding Lite",
            var other => $"GLM Coding {CultureInfo.InvariantCulture.TextInfo.ToTitleCase(other)}",
        };
    }

    private static string? SanitizeMessage(string? msg, int statusCode)
    {
        if (string.IsNullOrWhiteSpace(msg))
            return $"额度服务返回错误（HTTP {statusCode}）";
        var trimmed = msg.Trim();
        // Concise, no raw upstream payloads: cap at a single short line.
        var newline = trimmed.IndexOfAny(['\r', '\n']);
        if (newline >= 0) trimmed = trimmed[..newline];
        return trimmed.Length > 120 ? trimmed[..120] + "…" : trimmed;
    }

    private string? Env(string name)
    {
        var value = _env(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string TrimEnd(string value) => value.TrimEnd('/');

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long? TryGetLong(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetInt64(out var l) => l,
            JsonValueKind.Number when el.TryGetDouble(out var d)
                && double.IsFinite(d)
                && d >= long.MinValue
                && d <= long.MaxValue => (long)d,
            JsonValueKind.String when long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) => p,
            _ => null,
        };
    }

    private static double? TryGetDouble(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetDouble(out var d) && double.IsFinite(d) => d,
            JsonValueKind.String when double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) && double.IsFinite(p) => p,
            _ => null,
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_ownsHttp) _http.Dispose();
    }
}
