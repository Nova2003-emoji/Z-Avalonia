namespace ZCode.Services.DeepLinks;

public enum DeepLinkKind
{
    WorkspaceOpen,
    OAuthCallback,
}

/// <summary>Validated <c>zcode://</c> deep link.</summary>
public sealed record DeepLink(
    DeepLinkKind Kind,
    string Raw,
    string? Path,
    IReadOnlyDictionary<string, string> Parameters);

/// <summary>
/// <c>zcode://</c> deep-link validation. Rules mirror the audited Rust <c>deeplink.rs</c>:
/// <list type="bullet">
/// <item>only the <c>zcode</c> scheme;</item>
/// <item><c>workspace/open</c> requires an absolute local path — relative paths, UNC/network
/// paths (<c>\\server\share</c>, <c>//server/share</c>) and NUL bytes are rejected;</item>
/// <item><c>oauth/callback</c> requires at least a <c>code</c> or <c>state</c> parameter.</item>
/// </list>
/// </summary>
public static class DeepLinkParser
{
    public const string Scheme = "zcode";

    public static bool TryParse(string? raw, out DeepLink? link, out string? error)
    {
        link = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "空链接";
            return false;
        }

        var text = raw.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            error = "不是绝对 URI";
            return false;
        }

        if (!string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase))
        {
            error = $"不支持的 scheme：{uri.Scheme}";
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.Trim('/').ToLowerInvariant();
        var parameters = ParseQuery(uri.Query);

        if (host == "workspace" && path is "open" or "")
        {
            if (!parameters.TryGetValue("path", out var target) || string.IsNullOrWhiteSpace(target))
            {
                error = "workspace/open 需要 path 参数";
                return false;
            }

            target = target.Trim();
            if (!IsSafeWorkspacePath(target, out var reason))
            {
                error = reason;
                return false;
            }

            link = new DeepLink(DeepLinkKind.WorkspaceOpen, text, target, parameters);
            return true;
        }

        if (host == "oauth" && path is "callback" or "")
        {
            if (!parameters.ContainsKey("code") && !parameters.ContainsKey("state"))
            {
                error = "oauth/callback 需要 code 或 state";
                return false;
            }

            link = new DeepLink(DeepLinkKind.OAuthCallback, text, null, parameters);
            return true;
        }

        error = $"不支持的深链：{host}/{path}";
        return false;
    }

    /// <summary>Absolute, local, non-UNC path check shared by validation and the open dialog.</summary>
    public static bool IsSafeWorkspacePath(string path, out string? error)
    {
        error = null;
        if (path.Length == 0)
        {
            error = "路径为空";
            return false;
        }

        if (path.IndexOf('\0') >= 0)
        {
            error = "路径包含 NUL 字符";
            return false;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal))
        {
            error = "拒绝 UNC/网络路径";
            return false;
        }

        if (path.StartsWith(@"\??\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            error = "拒绝设备路径";
            return false;
        }

        // A drive-qualified path (`C:\...` / `C:/...`) is absolute everywhere: a link minted on
        // Windows can be validated on any host (the workspace open itself still resolves locally).
        var driveAbsolute = path.Length >= 3 &&
                            char.IsAsciiLetter(path[0]) &&
                            path[1] == ':' &&
                            (path[2] == '\\' || path[2] == '/');
        if (!System.IO.Path.IsPathRooted(path) && !driveAbsolute)
        {
            error = "必须是绝对路径";
            return false;
        }

        // `..` segments would let a link address a parent of the intended workspace.
        var segments = path.Split('/', '\\');
        if (segments.Any(segment => segment == ".."))
        {
            error = "路径不能包含 .. 片段";
            return false;
        }

        return true;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return values;

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=');
            var key = index < 0 ? pair : pair[..index];
            var value = index < 0 ? string.Empty : pair[(index + 1)..];
            key = Decode(key);
            if (key.Length == 0) continue;
            values[key] = Decode(value);
        }

        return values;
    }

    private static string Decode(string value) =>
        Uri.UnescapeDataString(value.Replace('+', ' '));
}
