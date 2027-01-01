using Avalonia.Controls;
using ZCode.Domain.Preview;

namespace ZCode.Controls.Preview;

/// <summary>Minimal mounting slot owned by <see cref="HtmlPreviewHost"/> (and fakeable in unit tests).</summary>
public interface IHtmlPreviewSlot
{
    object? SlotContent { get; set; }
}

/// <summary>Host callbacks provided to every pluggable <see cref="IHtmlPreviewBackend"/>.</summary>
public sealed record HtmlPreviewBackendContext(
    Func<Uri?, bool> IsAllowedNavigation,
    Func<string, Task> OpenExternalUrl,
    Func<string> ResolveCacheDirectory);

/// <summary>
/// Pluggable HTML preview engine contract. Concrete implementations (system <c>NativeWebView</c>,
/// external browser fallback, or future in-process engines like <c>litehtml</c> / <c>Blitz</c>)
/// sit behind this interface so the drawer host stays engine-agnostic.
/// </summary>
public interface IHtmlPreviewBackend : IDisposable
{
    string EngineId { get; }
    string DisplayName { get; }
    HtmlPreviewCapabilities Capabilities { get; }

    /// <summary>
    /// When true (only when Web Preview Studio is active and error capture is enabled), the backend
    /// hooks runtime/console errors after successful page loads. Defaults to false (zero injection).
    /// </summary>
    bool CaptureConsoleErrors { get; set; }

    /// <summary>Raised when the underlying engine finishes loading a preview navigation.</summary>
    event Action<Uri?, bool>? NavigationCompleted;

    /// <summary>Raised when a runtime/console error is captured from the active page.</summary>
    event Action<HtmlPreviewConsoleError>? ConsoleErrorCaptured;

    /// <summary>Creates or returns the Avalonia control mounted inside <see cref="HtmlPreviewHost"/>.</summary>
    Control GetOrCreateHostControl();

    /// <summary>Loads the active preview target into the engine.</summary>
    Task LoadAsync(Uri? previewUri, HtmlPreviewDocument document, CancellationToken ct = default);

    /// <summary>Notifies the engine when the application dark/light theme changes.</summary>
    void SetTheme(bool isDark);

    /// <summary>Unloads the active page (e.g. navigates to <c>about:blank</c>) during idle cooling.</summary>
    void Unload();
}

/// <summary>Factory registered with <see cref="HtmlPreviewLeaseManager"/> to support swappable engines.</summary>
public interface IHtmlPreviewBackendFactory
{
    string EngineId { get; }
    HtmlPreviewEnginePreference Preference { get; }
    int Priority { get; }

    /// <summary>Fast runtime probe (must not spawn browser processes).</summary>
    bool IsAvailable();

    IHtmlPreviewBackend Create(HtmlPreviewBackendContext context);
}
