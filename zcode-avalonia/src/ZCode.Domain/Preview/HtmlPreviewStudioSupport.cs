using System.Text;
using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Localization;

namespace ZCode.Domain.Preview;

/// <summary>
/// Security guardrails for the Web Preview Studio local Dev Server live preview mode.
/// Strictly restricts Dev Server navigation to loopback hosts so the panel never becomes an
/// unconstrained web browser.
/// </summary>
public static class HtmlPreviewSecurity
{
    /// <summary>
    /// Validates <paramref name="rawUrl"/> and accepts ONLY loopback URLs:
    /// <c>http://localhost[:port]/...</c>, <c>http://127.0.0.1[:port]/...</c>,
    /// <c>http://[::1][:port]/...</c>, or <c>https://localhost[:port]/...</c>.
    /// Rejects external domains, LAN IPs, credentials in URL, <c>file://</c>, <c>javascript:</c>, etc.
    /// </summary>
    public static bool TryValidateLoopbackDevServerUrl(
        string? rawUrl,
        out Uri? normalizedUri,
        out string? errorMessage)
    {
        normalizedUri = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            errorMessage = AppStrings.Pick(
                "请输入本地开发服务器地址（例如 http://localhost:5173）。",
                "Enter a local dev server URL (e.g. http://localhost:5173).");
            return false;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            errorMessage = AppStrings.Pick(
                "无效的 URL：仅支持 http://localhost、http://127.0.0.1、http://[::1] 或 https://localhost。",
                "Invalid URL: only http://localhost, http://127.0.0.1, http://[::1], or https://localhost are allowed.");
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            errorMessage = AppStrings.Pick(
                "出于安全限制，不允许在预览 URL 中包含用户名或密码。",
                "Credentials in the preview URL are not allowed.");
            return false;
        }

        var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        if (!isHttp && !isHttps)
        {
            errorMessage = AppStrings.Pick(
                $"不支持协议 {uri.Scheme}://，仅允许本地回环 HTTP/HTTPS 地址。",
                $"Scheme {uri.Scheme}:// is blocked; only loopback HTTP/HTTPS URLs are allowed.");
            return false;
        }

        var host = uri.Host;
        var isLocalhost = string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
        var isLoopbackIp = string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(host, "[::1]", StringComparison.Ordinal)
            || string.Equals(host, "::1", StringComparison.Ordinal);

        var allowed = isHttp
            ? (isLocalhost || isLoopbackIp)
            : isLocalhost;

        if (!allowed)
        {
            errorMessage = AppStrings.Pick(
                $"出于安全限制，仅允许本地回环地址（localhost / 127.0.0.1 / [::1]），已拦截：{host}",
                $"Blocked non-loopback host '{host}'. Only localhost, 127.0.0.1, and [::1] are permitted.");
            return false;
        }

        normalizedUri = uri;
        return true;
    }

    /// <summary>
    /// Returns true when <paramref name="candidate"/> is a valid loopback URL sharing the same
    /// scheme, host, and port as <paramref name="allowedOrigin"/>.
    /// </summary>
    public static bool IsSameLoopbackOrigin(Uri? allowedOrigin, Uri? candidate)
    {
        if (allowedOrigin is null || candidate is null || !candidate.IsAbsoluteUri) return false;
        if (!TryValidateLoopbackDevServerUrl(candidate.AbsoluteUri, out var validated, out _) || validated is null)
        {
            return false;
        }

        return string.Equals(allowedOrigin.Scheme, validated.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(allowedOrigin.Host, validated.Host, StringComparison.OrdinalIgnoreCase)
            && allowedOrigin.Port == validated.Port;
    }
}

/// <summary>
/// Thread-safe bounded ring buffer for runtime/console errors captured from the active HTML preview,
/// plus AOT-safe parsing and Agent Composer prompt formatting.
/// </summary>
public sealed class HtmlPreviewConsoleErrorBuffer
{
    public const int DefaultMaxEntries = 50;
    private const int MaxMessageChars = 1024;
    private const int MaxSourceChars = 256;

    private readonly Lock _gate = new();
    private readonly Queue<HtmlPreviewConsoleError> _entries;
    private readonly int _maxEntries;

    public HtmlPreviewConsoleErrorBuffer(int maxEntries = DefaultMaxEntries)
    {
        _maxEntries = Math.Max(1, maxEntries);
        _entries = new Queue<HtmlPreviewConsoleError>(_maxEntries);
    }

    public int MaxEntries => _maxEntries;

    public int Count
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    public void Add(HtmlPreviewConsoleError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        lock (_gate)
        {
            while (_entries.Count >= _maxEntries)
            {
                _entries.Dequeue();
            }
            _entries.Enqueue(error);
        }
    }

    public bool TryParseAndAdd(string? rawWebMessage, out HtmlPreviewConsoleError? parsed)
    {
        if (!TryParseWebMessage(rawWebMessage, out parsed) || parsed is null)
        {
            return false;
        }

        Add(parsed);
        return true;
    }

    public bool Clear()
    {
        lock (_gate)
        {
            if (_entries.Count == 0) return false;
            _entries.Clear();
            return true;
        }
    }

    public IReadOnlyList<HtmlPreviewConsoleError> Snapshot()
    {
        lock (_gate)
        {
            return _entries.Count == 0 ? [] : _entries.ToArray();
        }
    }

    /// <summary>
    /// Parses a raw WebView message JSON string into a normalized <see cref="HtmlPreviewConsoleError"/>
    /// using AOT-safe <see cref="ZCodeJsonContext"/> (zero reflection).
    /// </summary>
    public static bool TryParseWebMessage(string? rawMessage, out HtmlPreviewConsoleError? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawMessage)) return false;

        var trimmed = rawMessage.Trim();
        try
        {
            // Some WebView adapters pass stringified JSON wrapped as a JSON string literal ("{...}").
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            {
                var unwrapped = JsonSerializer.Deserialize(trimmed, ZCodeJsonContext.Default.String);
                if (string.IsNullOrWhiteSpace(unwrapped)) return false;
                trimmed = unwrapped.Trim();
            }

            if (trimmed.Length == 0 || trimmed[0] != '{') return false;

            var dto = JsonSerializer.Deserialize(trimmed, ZCodeJsonContext.Default.HtmlPreviewErrorMessageDto);
            if (dto is null || !dto.IsPreviewError) return false;

            var kind = string.IsNullOrWhiteSpace(dto.Kind) ? "error" : dto.Kind.Trim();
            var message = string.IsNullOrWhiteSpace(dto.Message) ? "(empty error)" : dto.Message.Trim();
            if (message.Length > MaxMessageChars)
            {
                message = message[..MaxMessageChars] + "…";
            }

            string? source = null;
            if (!string.IsNullOrWhiteSpace(dto.Source))
            {
                source = dto.Source.Trim();
                if (source.Length > MaxSourceChars)
                {
                    source = source[..MaxSourceChars] + "…";
                }
            }

            int? line = dto.Line is > 0 ? dto.Line : null;

            error = new HtmlPreviewConsoleError(
                Kind: kind,
                Message: message,
                Source: source,
                Line: line,
                TimestampUtc: DateTimeOffset.UtcNow);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Formats captured errors into a clean prompt snippet ready for the Agent Composer.</summary>
    public static string FormatForAgentPrompt(
        IReadOnlyList<HtmlPreviewConsoleError> errors,
        string? targetLabel = null)
    {
        if (errors is null || errors.Count == 0) return string.Empty;

        var target = string.IsNullOrWhiteSpace(targetLabel)
            ? AppStrings.Pick("当前 Web 预览页面", "the active Web Preview page")
            : targetLabel.Trim();

        var sb = new StringBuilder();
        sb.AppendLine(AppStrings.Pick(
            $"请帮我修复 `{target}` 预览中捕获到的 {errors.Count} 条运行时/控制台错误：",
            $"Please fix the {errors.Count} runtime/console error(s) captured in `{target}`:"));
        sb.AppendLine();

        for (var i = 0; i < errors.Count; i++)
        {
            var err = errors[i];
            var location = string.IsNullOrWhiteSpace(err.Source)
                ? string.Empty
                : err.Line is > 0
                    ? $" ({err.Source}:{err.Line.Value})"
                    : $" ({err.Source})";
            sb.Append(i + 1)
              .Append(". [")
              .Append(err.Kind)
              .Append(']')
              .Append(location)
              .Append(' ')
              .AppendLine(err.Message);
        }

        return sb.ToString().TrimEnd();
    }
}
