using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ZCode.ViewModels.Settings;

public enum AppUpdateStatus
{
    UpToDate,
    UpdateAvailable,
    Failed,
}

public sealed record AppUpdateCheckResult(
    AppUpdateStatus Status,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseUrl,
    string Message)
{
    public bool HasUpdate => Status == AppUpdateStatus.UpdateAvailable && !string.IsNullOrWhiteSpace(ReleaseUrl);
}

/// <summary>
/// Opt-in manual GitHub Releases update check for Z-Avalonia. Never runs automatically in the
/// background; enforces strict origin allowlist, no redirects, and a 64 KiB response cap.
/// </summary>
public static class AppUpdateChecker
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/Nova2003-emoji/Z-Avalonia/releases/latest";
    public const string AllowedReleaseUrlPrefix = "https://github.com/Nova2003-emoji/Z-Avalonia/";
    public const int MaxResponseBytes = 64 * 1024;

    public static string GetCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppUpdateChecker).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return (plus > 0 ? info[..plus] : info).Trim();
        }

        var ver = asm.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "0.1.5";
    }

    /// <summary>
    /// Compares two semantic version strings (with optional leading <c>v</c> and pre-release suffix).
    /// Returns &lt; 0 if <paramref name="current"/> is older than <paramref name="latest"/>,
    /// 0 if equal, &gt; 0 if newer.
    /// </summary>
    public static int CompareVersions(string? current, string? latest)
    {
        var a = ParseSemVer(current);
        var b = ParseSemVer(latest);
        var cmp = a.Major.CompareTo(b.Major);
        if (cmp != 0) return cmp;
        cmp = a.Minor.CompareTo(b.Minor);
        if (cmp != 0) return cmp;
        cmp = a.Patch.CompareTo(b.Patch);
        if (cmp != 0) return cmp;

        // Release beats pre-release of the same major.minor.patch.
        if (string.IsNullOrEmpty(a.PreRelease) && !string.IsNullOrEmpty(b.PreRelease)) return 1;
        if (!string.IsNullOrEmpty(a.PreRelease) && string.IsNullOrEmpty(b.PreRelease)) return -1;
        return string.Compare(a.PreRelease, b.PreRelease, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<AppUpdateCheckResult> CheckLatestReleaseAsync(
        HttpClient? httpClient = null,
        string? currentVersionOverride = null,
        CancellationToken ct = default)
    {
        var current = string.IsNullOrWhiteSpace(currentVersionOverride)
            ? GetCurrentVersion()
            : currentVersionOverride.Trim();

        HttpClient? ownedClient = null;
        try
        {
            var client = httpClient;
            if (client is null)
            {
                ownedClient = new HttpClient(new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                })
                {
                    Timeout = TimeSpan.FromSeconds(10),
                };
                client = ownedClient;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("ZCode-Avalonia", NormalizeUserAgentVersion(current)));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new AppUpdateCheckResult(
                    AppUpdateStatus.Failed,
                    current,
                    null,
                    null,
                    $"检查更新失败：HTTP {(int)resp.StatusCode}");
            }

            var body = await ReadBoundedStringAsync(resp, MaxResponseBytes, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var tagName = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? tagEl.GetString()?.Trim()
                : null;
            var htmlUrl = root.TryGetProperty("html_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                ? urlEl.GetString()?.Trim()
                : null;

            if (string.IsNullOrWhiteSpace(tagName))
            {
                return new AppUpdateCheckResult(
                    AppUpdateStatus.Failed,
                    current,
                    null,
                    null,
                    "检查更新失败：发布元数据缺少版本号");
            }

            var safeUrl = IsTrustedReleaseUrl(htmlUrl)
                ? htmlUrl!
                : AllowedReleaseUrlPrefix + "releases";

            var normalizedLatest = tagName.TrimStart('v', 'V');
            if (CompareVersions(current, normalizedLatest) < 0)
            {
                return new AppUpdateCheckResult(
                    AppUpdateStatus.UpdateAvailable,
                    current,
                    normalizedLatest,
                    safeUrl,
                    $"发现新版本 v{normalizedLatest}（当前 v{current.TrimStart('v', 'V')}）");
            }

            return new AppUpdateCheckResult(
                AppUpdateStatus.UpToDate,
                current,
                normalizedLatest,
                safeUrl,
                $"已是最新版本（v{current.TrimStart('v', 'V')}）");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AppUpdateCheckResult(
                AppUpdateStatus.Failed,
                current,
                null,
                null,
                "检查更新失败：" + ex.Message);
        }
        finally
        {
            ownedClient?.Dispose();
        }
    }

    private static async Task<string> ReadBoundedStringAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is { } len && len > maxBytes)
            throw new InvalidOperationException($"响应体超过 {maxBytes} 字节限制");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException($"响应体超过 {maxBytes} 字节限制");
            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static (int Major, int Minor, int Patch, string PreRelease) ParseSemVer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (0, 0, 0, string.Empty);
        var s = raw.Trim().TrimStart('v', 'V');
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];

        var pre = string.Empty;
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = s[(dash + 1)..];
            s = s[..dash];
        }

        var parts = s.Split('.');
        var major = parts.Length > 0 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 0;
        var minor = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var patch = parts.Length > 2 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 0;
        return (major, minor, patch, pre);
    }

    public static bool IsTrustedReleaseUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return false;
        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(uri.UserInfo)
            && uri.AbsolutePath.StartsWith("/Nova2003-emoji/Z-Avalonia/", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeUserAgentVersion(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_') sb.Append(ch);
        }
        return sb.Length > 0 ? sb.ToString() : "0.1.5";
    }
}
