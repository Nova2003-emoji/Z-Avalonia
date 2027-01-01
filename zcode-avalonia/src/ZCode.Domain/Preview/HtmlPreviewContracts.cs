using System.Text.Json.Serialization;

namespace ZCode.Domain.Preview;

/// <summary>Built-in right-drawer preview kind supported for an opened workspace file.</summary>
public enum FilePreviewKind
{
    None = 0,
    Markdown = 1,
    Html = 2,
}

/// <summary>User-selectable HTML preview engine preference.</summary>
public enum HtmlPreviewEnginePreference
{
    Auto = 0,
    NativeWebView = 1,
    LiteHtml = 2,
    ExternalBrowser = 3,
}

/// <summary>Declared capability matrix of an <c>IHtmlPreviewBackend</c> implementation.</summary>
public sealed record HtmlPreviewCapabilities(
    bool SupportsJavaScript,
    bool SupportsModernCss,
    bool IsInProcess,
    bool SupportsDevTools,
    bool SupportsEmbeddedView);

/// <summary>Immutable snapshot describing an HTML document (or local dev server URL) to render in a preview backend.</summary>
public sealed record HtmlPreviewDocument(
    string? WorkspaceRoot,
    string RelativePath,
    string? InMemoryHtml,
    bool AllowJavaScript,
    bool IsDarkTheme,
    long Revision,
    bool PreferInMemory = false,
    Uri? DirectUrl = null);

/// <summary>Single runtime / console error captured from the active HTML preview.</summary>
public sealed record HtmlPreviewConsoleError(
    string Kind,
    string Message,
    string? Source,
    int? Line,
    DateTimeOffset TimestampUtc);

/// <summary>AOT-safe wire payload posted from the injected WebView error hook.</summary>
public sealed record HtmlPreviewErrorMessageDto
{
    [JsonPropertyName("__zcode_preview_err")] public bool IsPreviewError { get; init; }
    [JsonPropertyName("kind")] public string? Kind { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
    [JsonPropertyName("source")] public string? Source { get; init; }
    [JsonPropertyName("line")] public int? Line { get; init; }
}

/// <summary>
/// Loopback static file server used by HTML preview backends so relative CSS/JS/images resolve
/// consistently across WebView2, WebKitGTK, external browsers, and future pluggable engines.
/// </summary>
public interface IHtmlPreviewServer : IAsyncDisposable
{
    bool IsRunning { get; }

    /// <summary>
    /// When true (only when Web Preview Studio is active and configured), interactive HTML CSP
    /// permits <c>https:</c> in <c>script-src</c> and <c>connect-src</c>. Defaults to false
    /// (strict local-only CSP).
    /// </summary>
    bool AllowCdnScripts { get; set; }

    /// <summary>
    /// Ensures the loopback server is listening, publishes <paramref name="document"/> as the active
    /// preview target, and returns its tokenized loopback URL.
    /// </summary>
    Uri Publish(HtmlPreviewDocument document);

    /// <summary>Returns true when <paramref name="uri"/> belongs to the active loopback preview session.</summary>
    bool IsPreviewOrigin(Uri? uri);

    /// <summary>Stops the loopback listener and clears active state to release ports and memory.</summary>
    Task StopAsync();
}
