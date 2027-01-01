using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ZCode.Domain.Localization;
using ZCode.Domain.Preview;

namespace ZCode.Controls.Preview;

/// <summary>
/// Zero-dependency fallback backend that launches the loopback preview URL in the user's system
/// browser. Used automatically when no embedded system WebView is available (e.g. Linux without
/// WebKitGTK or headless test hosts) or when the user explicitly selects external mode.
/// </summary>
public sealed class ExternalBrowserPreviewBackend : IHtmlPreviewBackend
{
    public const string Id = "external-browser";

    private static readonly HtmlPreviewCapabilities BackendCapabilities = new(
        SupportsJavaScript: true,
        SupportsModernCss: true,
        IsInProcess: true,
        SupportsDevTools: true,
        SupportsEmbeddedView: false);

    private readonly HtmlPreviewBackendContext _context;
    private Border? _card;
    private TextBlock? _titleText;
    private TextBlock? _descText;
    private Button? _openButton;
    private Uri? _currentUri;
    private bool _disposed;

    public ExternalBrowserPreviewBackend(HtmlPreviewBackendContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public string EngineId => Id;
    public string DisplayName => "External Browser";
    public HtmlPreviewCapabilities Capabilities => BackendCapabilities;
    public bool CaptureConsoleErrors { get; set; }
    public event Action<Uri?, bool>? NavigationCompleted;
    public event Action<HtmlPreviewConsoleError>? ConsoleErrorCaptured { add { } remove { } }

    public Control GetOrCreateHostControl()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_card is not null) return _card;

        _titleText = new TextBlock
        {
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Text = AppStrings.Pick("使用系统浏览器预览 HTML", "Preview HTML in System Browser"),
        };

        _descText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 360,
            Opacity = 0.78,
            HorizontalAlignment = HorizontalAlignment.Center,
            Text = AppStrings.Pick(
                "当前环境未启用内嵌 WebView，可通过本地回环预览服务在默认浏览器中安全打开。",
                "Embedded WebView is unavailable in this environment. Open the loopback preview safely in your default browser."),
        };

        _openButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(14, 6),
            Content = AppStrings.Pick("在浏览器中打开", "Open in Browser"),
        };
        _openButton.Click += OnOpenClicked;

        var stack = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _titleText, _descText, _openButton },
        };

        _card = new Border
        {
            Padding = new Thickness(24),
            Child = stack,
        };
        return _card;
    }

    public Task LoadAsync(Uri? previewUri, HtmlPreviewDocument document, CancellationToken ct = default)
    {
        if (_disposed) return Task.CompletedTask;
        _ = GetOrCreateHostControl();
        _currentUri = previewUri;
        if (_titleText is not null)
        {
            _titleText.Text = document.RelativePath;
        }
        if (_openButton is not null)
        {
            _openButton.IsEnabled = previewUri is not null;
        }
        NavigationCompleted?.Invoke(previewUri, true);
        return Task.CompletedTask;
    }

    public void SetTheme(bool isDark) => _ = isDark;

    public void Unload()
    {
        _currentUri = null;
        if (_openButton is not null)
        {
            _openButton.IsEnabled = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_openButton is not null)
        {
            _openButton.Click -= OnOpenClicked;
        }
        _currentUri = null;
        _card = null;
        _titleText = null;
        _descText = null;
        _openButton = null;
    }

    private void OnOpenClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var uri = _currentUri;
        if (uri is not null)
        {
            _ = _context.OpenExternalUrl(uri.AbsoluteUri);
        }
    }
}

/// <summary>Always-available zero-dependency fallback factory.</summary>
public sealed class ExternalBrowserPreviewBackendFactory : IHtmlPreviewBackendFactory
{
    public string EngineId => ExternalBrowserPreviewBackend.Id;
    public HtmlPreviewEnginePreference Preference => HtmlPreviewEnginePreference.ExternalBrowser;
    public int Priority => 10;

    public bool IsAvailable() => true;

    public IHtmlPreviewBackend Create(HtmlPreviewBackendContext context) =>
        new ExternalBrowserPreviewBackend(context);
}
