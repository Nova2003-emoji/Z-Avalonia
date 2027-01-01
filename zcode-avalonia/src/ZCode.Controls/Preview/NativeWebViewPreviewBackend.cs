using Avalonia.Controls;
using Avalonia.Platform;
using ZCode.Domain.Preview;

namespace ZCode.Controls.Preview;

/// <summary>
/// Default system WebView backend backed by <see cref="NativeWebView"/>
/// (WebView2 on Windows, WebKitGTK/WPE on Linux, WKWebView on macOS).
/// <para>
/// Configured for minimal footprint: in-private/ephemeral storage, DevTools off by default,
/// background networking disabled on WebView2, and shared process model on WebKitGTK.
/// Detaching the control tears down the underlying native adapter so idle memory returns to zero.
/// </para>
/// </summary>
public sealed class NativeWebViewPreviewBackend : IHtmlPreviewBackend
{
    public const string Id = "native-webview";

    private static readonly Uri BlankUri = new("about:blank");

    /// <summary>
    /// Tiny idempotent JS hook injected ONLY when Web Preview Studio is active and
    /// <see cref="CaptureConsoleErrors"/> is enabled. Zero injection in vanilla mode.
    /// </summary>
    internal const string ConsoleCaptureHookScript = """
        (() => {
          if (window.__zcodeErrHooked) return;
          window.__zcodeErrHooked = true;
          const post = (p) => {
            try {
              const s = JSON.stringify(p);
              if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) window.chrome.webview.postMessage(s);
              else if (window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.avalonia) window.webkit.messageHandlers.avalonia.postMessage(s);
            } catch {}
          };
          const fmt = (a) => typeof a === 'string' ? a : (a && a.stack ? a.stack : (() => { try { return JSON.stringify(a); } catch { return String(a); } })());
          window.addEventListener('error', (e) => post({ __zcode_preview_err: true, kind: 'error', message: String(e.message || e.error || 'Error'), source: e.filename || '', line: e.lineno || 0 }));
          window.addEventListener('unhandledrejection', (e) => post({ __zcode_preview_err: true, kind: 'unhandledrejection', message: fmt(e.reason) }));
          const orig = console.error;
          console.error = function(...args) { post({ __zcode_preview_err: true, kind: 'console.error', message: args.map(fmt).join(' ') }); return orig ? orig.apply(this, args) : undefined; };
        })();
        """;

    private static readonly HtmlPreviewCapabilities BackendCapabilities = new(
        SupportsJavaScript: true,
        SupportsModernCss: true,
        IsInProcess: false,
        SupportsDevTools: true,
        SupportsEmbeddedView: true);

    private readonly HtmlPreviewBackendContext _context;
    private NativeWebView? _webView;
    private int _captureConsoleErrors;
    private bool _disposed;

    public NativeWebViewPreviewBackend(HtmlPreviewBackendContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public string EngineId => Id;
    public string DisplayName => "System WebView";
    public HtmlPreviewCapabilities Capabilities => BackendCapabilities;

    public bool CaptureConsoleErrors
    {
        get => Volatile.Read(ref _captureConsoleErrors) != 0;
        set => Volatile.Write(ref _captureConsoleErrors, value ? 1 : 0);
    }

    public event Action<Uri?, bool>? NavigationCompleted;
    public event Action<HtmlPreviewConsoleError>? ConsoleErrorCaptured;

    public Control GetOrCreateHostControl()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_webView is not null) return _webView;

        var view = new NativeWebView
        {
            Focusable = true,
            IsTabStop = true,
        };
        view.EnvironmentRequested += OnEnvironmentRequested;
        view.NavigationStarted += OnNavigationStarted;
        view.NavigationCompleted += OnNavigationCompleted;
        view.NewWindowRequested += OnNewWindowRequested;
        view.WebMessageReceived += OnWebMessageReceived;
        _webView = view;
        return view;
    }

    public Task LoadAsync(Uri? previewUri, HtmlPreviewDocument document, CancellationToken ct = default)
    {
        if (_disposed) return Task.CompletedTask;
        var view = (NativeWebView)GetOrCreateHostControl();

        if (previewUri is not null)
        {
            view.Navigate(previewUri);
        }
        else if (!string.IsNullOrEmpty(document.InMemoryHtml))
        {
            view.NavigateToString(document.InMemoryHtml, BlankUri);
        }
        else
        {
            view.Navigate(BlankUri);
        }

        return Task.CompletedTask;
    }

    public void SetTheme(bool isDark)
    {
        // System WebView follows host color-scheme automatically via OS/CSS prefers-color-scheme.
        _ = isDark;
    }

    public void Unload()
    {
        if (_disposed || _webView is null) return;
        try
        {
            _webView.Navigate(BlankUri);
        }
        catch
        {
            // Ignore errors if the native adapter was not yet initialized or already detached.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var view = _webView;
        _webView = null;
        if (view is null) return;

        view.EnvironmentRequested -= OnEnvironmentRequested;
        view.NavigationStarted -= OnNavigationStarted;
        view.NavigationCompleted -= OnNavigationCompleted;
        view.NewWindowRequested -= OnNewWindowRequested;
        view.WebMessageReceived -= OnWebMessageReceived;

        try
        {
            view.Navigate(BlankUri);
        }
        catch
        {
            // Best-effort cleanup; detaching from visual tree destroys the native adapter.
        }
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        e.EnableDevTools = false;

        switch (e)
        {
            case WindowsWebView2EnvironmentRequestedEventArgs webView2:
                webView2.IsInPrivateModeEnabled = true;
                webView2.AllowSingleSignOnUsingOSPrimaryAccount = false;
                webView2.AdditionalBrowserArguments =
                    "--disable-background-networking --disable-extensions --disable-sync";
                var cacheDir = _context.ResolveCacheDirectory();
                if (!string.IsNullOrWhiteSpace(cacheDir))
                {
                    webView2.UserDataFolder = cacheDir;
                }
                break;

            case GtkWebViewEnvironmentRequestedEventArgs gtk:
                gtk.EphemeralDataManager = true;
                gtk.DisableCache = true;
                gtk.SharedProcessModel = true;
                break;

            case AppleWKWebViewEnvironmentRequestedEventArgs apple:
                apple.NonPersistentDataStore = true;
                break;
        }
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        var uri = e.Request;
        if (uri is null) return;
        if (string.Equals(uri.AbsoluteUri, "about:blank", StringComparison.OrdinalIgnoreCase)) return;
        if (_context.IsAllowedNavigation(uri)) return;

        // Keep the embedded preview locked to the local loopback preview origin; forward regular
        // external HTTP(S) clicks to the OS browser so untrusted pages cannot hijack the pane.
        e.Cancel = true;
        if (uri.Scheme is "http" or "https")
        {
            _ = _context.OpenExternalUrl(uri.AbsoluteUri);
        }
    }

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (CaptureConsoleErrors
            && e.IsSuccess
            && e.Request is not null
            && !string.Equals(e.Request.AbsoluteUri, "about:blank", StringComparison.OrdinalIgnoreCase)
            && _webView is { } view
            && !_disposed)
        {
            _ = InjectErrorCaptureHookAsync(view);
        }

        NavigationCompleted?.Invoke(e.Request, e.IsSuccess);
    }

    private async Task InjectErrorCaptureHookAsync(NativeWebView view)
    {
        try
        {
            await view.InvokeScript(ConsoleCaptureHookScript).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort injection; ignore if page unloaded or adapter torn down mid-navigation.
        }
    }

    private void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        if (!CaptureConsoleErrors || _disposed) return;
        if (HtmlPreviewConsoleErrorBuffer.TryParseWebMessage(e.Body, out var captured) && captured is not null)
        {
            ConsoleErrorCaptured?.Invoke(captured);
        }
    }

    private void OnNewWindowRequested(object? sender, WebViewNewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        var uri = e.Request;
        if (uri is not null && uri.Scheme is "http" or "https")
        {
            _ = _context.OpenExternalUrl(uri.AbsoluteUri);
        }
    }
}

/// <summary>Factory that probes platform WebView adapter availability without spawning processes.</summary>
public sealed class NativeWebViewPreviewBackendFactory : IHtmlPreviewBackendFactory
{
    public string EngineId => NativeWebViewPreviewBackend.Id;
    public HtmlPreviewEnginePreference Preference => HtmlPreviewEnginePreference.NativeWebView;
    public int Priority => 100;

    public bool IsAvailable()
    {
        // Headless test runners have no real desktop window handle for NativeControlHost.
        if (Avalonia.Application.Current?.ApplicationLifetime is null)
        {
            return false;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return IsEmbeddable(WebViewAdapterType.WebView2);
            }

            if (OperatingSystem.IsMacOS())
            {
                return IsEmbeddable(WebViewAdapterType.WkWebView);
            }

            if (OperatingSystem.IsLinux())
            {
                return IsEmbeddable(WebViewAdapterType.WpeWebKit)
                    || IsEmbeddable(WebViewAdapterType.WebKitGtk);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public IHtmlPreviewBackend Create(HtmlPreviewBackendContext context) =>
        new NativeWebViewPreviewBackend(context);

    private static bool IsEmbeddable(WebViewAdapterType adapterType)
    {
        var info = WebViewAdapterInfo.GetAdapterInfo(adapterType);
        return info.IsSupported
            && info.IsInstalled
            && (info.SupportedScenarios & (WebViewEmbeddingScenario.NativeControlHost | WebViewEmbeddingScenario.OffscreenRenderer)) != 0;
    }
}
