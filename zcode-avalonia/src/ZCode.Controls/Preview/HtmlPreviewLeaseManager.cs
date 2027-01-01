using Avalonia.Controls;
using Avalonia.Threading;
using ZCode.Domain.Preview;

namespace ZCode.Controls.Preview;

/// <summary>
/// Manages pluggable <see cref="IHtmlPreviewBackendFactory"/> registrations and enforces the
/// low-footprint preview lifecycle:
/// <list type="bullet">
/// <item><b>Lazy init</b>: zero engines and zero loopback sockets until an HTML preview actually opens;</item>
/// <item><b>Singleton pooling</b>: at most one live preview backend across all open HTML tabs;</item>
/// <item><b>Idle TTL recycle</b>: unloads to <c>about:blank</c> on leave and disposes the engine + stops
/// the loopback server after <see cref="IdleRecycleDelay"/> so memory returns to zero.</item>
/// </list>
/// </summary>
public sealed class HtmlPreviewLeaseManager : IAsyncDisposable
{
    public static readonly TimeSpan DefaultIdleRecycleDelay = TimeSpan.FromSeconds(20);

    private readonly List<IHtmlPreviewBackendFactory> _factories = [];
    private readonly IHtmlPreviewServer _server;
    private readonly Func<string, Task> _openExternalUrl;
    private readonly Func<string> _resolveCacheDirectory;
    private readonly Action<Action> _postToUi;
    private readonly HtmlPreviewConsoleErrorBuffer _consoleErrors = new();
    private readonly Lock _gate = new();

    private TimeSpan _idleRecycleDelay;
    private IHtmlPreviewBackend? _activeBackend;
    private IHtmlPreviewSlot? _attachedHost;
    private HtmlPreviewEnginePreference _preference = HtmlPreviewEnginePreference.Auto;
    private Uri? _activeDevServerOrigin;
    private bool _captureConsoleErrors;
    private CancellationTokenSource? _coolCts;
    private int _disposed;

    public HtmlPreviewLeaseManager(
        IHtmlPreviewServer server,
        Func<string, Task>? openExternalUrl = null,
        Func<string>? resolveCacheDirectory = null,
        TimeSpan? idleRecycleDelay = null,
        Action<Action>? postToUi = null,
        IEnumerable<IHtmlPreviewBackendFactory>? factories = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _openExternalUrl = openExternalUrl ?? (_ => Task.CompletedTask);
        _resolveCacheDirectory = resolveCacheDirectory ?? DefaultCacheDirectory;
        _idleRecycleDelay = idleRecycleDelay ?? DefaultIdleRecycleDelay;
        _postToUi = postToUi ?? (action =>
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                action();
            }
            else
            {
                Dispatcher.UIThread.Post(action, DispatcherPriority.Background);
            }
        });

        if (factories is not null)
        {
            _factories.AddRange(factories);
        }
        else
        {
            _factories.Add(new NativeWebViewPreviewBackendFactory());
            _factories.Add(new ExternalBrowserPreviewBackendFactory());
        }
    }

    public event Action<Uri?, bool>? NavigationCompleted;

    /// <summary>Raised whenever the captured console/runtime error ring buffer changes.</summary>
    public event Action<IReadOnlyList<HtmlPreviewConsoleError>>? ConsoleErrorsChanged;

    public bool HasActiveBackend
    {
        get
        {
            lock (_gate) return _activeBackend is not null;
        }
    }

    public string? ActiveEngineId
    {
        get
        {
            lock (_gate) return _activeBackend?.EngineId;
        }
    }

    public TimeSpan IdleRecycleDelay
    {
        get
        {
            lock (_gate) return _idleRecycleDelay;
        }
        set
        {
            lock (_gate) _idleRecycleDelay = value < TimeSpan.Zero ? TimeSpan.Zero : value;
        }
    }

    public bool AllowCdnScripts
    {
        get => _server.AllowCdnScripts;
        set => _server.AllowCdnScripts = value;
    }

    public bool CaptureConsoleErrors
    {
        get
        {
            lock (_gate) return _captureConsoleErrors;
        }
        set
        {
            bool cleared = false;
            lock (_gate)
            {
                _captureConsoleErrors = value;
                if (_activeBackend is not null)
                {
                    _activeBackend.CaptureConsoleErrors = value;
                }
                if (!value)
                {
                    cleared = _consoleErrors.Clear();
                }
            }
            if (cleared)
            {
                ConsoleErrorsChanged?.Invoke([]);
            }
        }
    }

    public IReadOnlyList<HtmlPreviewConsoleError> CapturedConsoleErrors => _consoleErrors.Snapshot();

    public int CapturedConsoleErrorCount => _consoleErrors.Count;

    public void ClearConsoleErrors()
    {
        if (_consoleErrors.Clear())
        {
            ConsoleErrorsChanged?.Invoke([]);
        }
    }

    /// <summary>
    /// Applies live <c>zcode.client.web-preview-studio</c> plugin state and options.
    /// When <paramref name="isPluginActive"/> is false, reverts completely to vanilla behavior
    /// (auto engine, 20s TTL, strict local-only CSP, zero console script injection).
    /// </summary>
    public void ApplyStudioConfig(bool isPluginActive, ZCode.Domain.Models.WebPreviewStudioConfig? config)
    {
        if (!isPluginActive || config is null)
        {
            IdleRecycleDelay = DefaultIdleRecycleDelay;
            AllowCdnScripts = false;
            CaptureConsoleErrors = false;
            EnginePreference = HtmlPreviewEnginePreference.Auto;
            return;
        }

        IdleRecycleDelay = TimeSpan.FromSeconds(
            ZCode.Domain.Models.WebPreviewStudioConfig.ClampIdleRecycleSeconds(config.IdleRecycleSeconds));
        AllowCdnScripts = config.AllowCdnScripts;
        CaptureConsoleErrors = config.CaptureConsoleErrors;
        EnginePreference = ZCode.Domain.Models.WebPreviewStudioConfig.NormalizeEnginePreference(config.EnginePreference) switch
        {
            ZCode.Domain.Models.WebPreviewStudioConfig.EngineNativeWebView => HtmlPreviewEnginePreference.NativeWebView,
            ZCode.Domain.Models.WebPreviewStudioConfig.EngineExternalBrowser => HtmlPreviewEnginePreference.ExternalBrowser,
            _ => HtmlPreviewEnginePreference.Auto,
        };
    }

    public HtmlPreviewEnginePreference EnginePreference
    {
        get
        {
            lock (_gate) return _preference;
        }
        set
        {
            bool changed;
            lock (_gate)
            {
                changed = _preference != value;
                _preference = value;
            }
            if (changed)
            {
                // Recycle the current backend so the next activation creates the requested engine.
                _ = RecycleNowAsync();
            }
        }
    }

    /// <summary>Registers an additional preview engine factory (e.g. <c>litehtml</c> or a test mock).</summary>
    public void RegisterFactory(IHtmlPreviewBackendFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (_gate)
        {
            _factories.RemoveAll(existing => string.Equals(existing.EngineId, factory.EngineId, StringComparison.Ordinal));
            _factories.Add(factory);
        }
    }

    /// <summary>Publishes the document and opens it directly in the user's system browser.</summary>
    public Task OpenInExternalBrowserAsync(HtmlPreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;
        if (document.DirectUrl is not null)
        {
            return OpenDirectLoopbackInExternalBrowserAsync(document.DirectUrl.AbsoluteUri);
        }
        var uri = _server.Publish(document);
        return _openExternalUrl(uri.AbsoluteUri);
    }

    /// <summary>Opens a validated loopback Dev Server URL in the user's system browser.</summary>
    public Task OpenDirectLoopbackInExternalBrowserAsync(string? rawUrl)
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;
        if (!HtmlPreviewSecurity.TryValidateLoopbackDevServerUrl(rawUrl, out var validUri, out _) || validUri is null)
        {
            return Task.CompletedTask;
        }
        return _openExternalUrl(validUri.AbsoluteUri);
    }

    /// <summary>
    /// Activates the pooled preview backend on <paramref name="host"/> and loads <paramref name="document"/>.
    /// Must be called on the UI thread when mounting real Avalonia controls.
    /// </summary>
    public async Task ActivateAsync(IHtmlPreviewSlot host, HtmlPreviewDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(document);
        if (Volatile.Read(ref _disposed) != 0) return;

        Uri? validatedDirectUrl = null;
        if (document.DirectUrl is not null)
        {
            if (!HtmlPreviewSecurity.TryValidateLoopbackDevServerUrl(document.DirectUrl.AbsoluteUri, out validatedDirectUrl, out var err)
                || validatedDirectUrl is null)
            {
                throw new ArgumentException(err ?? "Only loopback URLs are allowed in Dev Server mode.", nameof(document));
            }
        }

        CancelCoolingTimer();
        ClearConsoleErrors();

        IHtmlPreviewBackend backend;
        IHtmlPreviewSlot? previousHost;
        lock (_gate)
        {
            if (_activeBackend is null)
            {
                _activeBackend = CreateSelectedBackendLocked();
                _activeBackend.CaptureConsoleErrors = _captureConsoleErrors;
                _activeBackend.NavigationCompleted += OnBackendNavigationCompleted;
                _activeBackend.ConsoleErrorCaptured += OnBackendConsoleErrorCaptured;
            }
            else
            {
                _activeBackend.CaptureConsoleErrors = _captureConsoleErrors;
            }
            backend = _activeBackend;
            previousHost = _attachedHost;
            _attachedHost = host;
            _activeDevServerOrigin = validatedDirectUrl;
        }

        var control = backend.GetOrCreateHostControl();
        if (!ReferenceEquals(previousHost, host))
        {
            if (previousHost is not null && ReferenceEquals(previousHost.SlotContent, control))
            {
                // Preserve native WebView2/WebKitGTK adapter across host moves instead of recreating.
                if (control is NativeWebView nativeWebView)
                {
                    using (nativeWebView.BeginReparenting())
                    {
                        previousHost.SlotContent = null;
                        host.SlotContent = control;
                    }
                }
                else
                {
                    previousHost.SlotContent = null;
                    host.SlotContent = control;
                }
            }
            else if (!ReferenceEquals(host.SlotContent, control))
            {
                host.SlotContent = control;
            }
        }
        else if (!ReferenceEquals(host.SlotContent, control))
        {
            host.SlotContent = control;
        }

        backend.SetTheme(document.IsDarkTheme);
        var previewUri = validatedDirectUrl ?? _server.Publish(document);
        await backend.LoadAsync(previewUri, document, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks <paramref name="host"/> inactive: unloads to <c>about:blank</c> immediately and starts
    /// the idle TTL timer to dispose the engine and stop the loopback server.
    /// </summary>
    public void Deactivate(IHtmlPreviewSlot? host)
    {
        IHtmlPreviewBackend? backend;
        lock (_gate)
        {
            if (host is not null && !ReferenceEquals(_attachedHost, host))
            {
                return;
            }
            backend = _activeBackend;
        }

        if (backend is null)
        {
            return;
        }

        try
        {
            backend.Unload();
        }
        catch
        {
            // Ignore unload failures on already-torn-down views.
        }

        ScheduleIdleRecycle();
    }

    public void NotifyThemeChanged(bool isDark)
    {
        IHtmlPreviewBackend? backend;
        lock (_gate) backend = _activeBackend;
        backend?.SetTheme(isDark);
    }

    public async Task RecycleNowAsync()
    {
        CancelCoolingTimer();

        IHtmlPreviewBackend? backend;
        IHtmlPreviewSlot? host;
        lock (_gate)
        {
            backend = _activeBackend;
            host = _attachedHost;
            _activeBackend = null;
            _attachedHost = null;
            _activeDevServerOrigin = null;
        }

        if (host is not null || backend is not null)
        {
            if (backend is not null)
            {
                backend.NavigationCompleted -= OnBackendNavigationCompleted;
                backend.ConsoleErrorCaptured -= OnBackendConsoleErrorCaptured;
            }
            _postToUi(() =>
            {
                if (host is not null)
                {
                    try { host.SlotContent = null; } catch { }
                }
                try { backend?.Dispose(); } catch { }
            });
        }

        await _server.StopAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await RecycleNowAsync().ConfigureAwait(false);
        await _server.DisposeAsync().ConfigureAwait(false);
    }

    private bool IsAllowedNavigation(Uri? uri)
    {
        if (_server.IsPreviewOrigin(uri)) return true;

        Uri? devOrigin;
        lock (_gate) devOrigin = _activeDevServerOrigin;
        return devOrigin is not null && HtmlPreviewSecurity.IsSameLoopbackOrigin(devOrigin, uri);
    }

    private IHtmlPreviewBackend CreateSelectedBackendLocked()
    {
        var context = new HtmlPreviewBackendContext(
            IsAllowedNavigation,
            _openExternalUrl,
            _resolveCacheDirectory);

        IHtmlPreviewBackendFactory? selected = null;
        if (_preference != HtmlPreviewEnginePreference.Auto)
        {
            selected = _factories.FirstOrDefault(f => f.Preference == _preference && f.IsAvailable());
        }

        selected ??= _factories
            .OrderByDescending(f => f.Priority)
            .FirstOrDefault(f => f.IsAvailable());

        selected ??= new ExternalBrowserPreviewBackendFactory();
        return selected.Create(context);
    }

    private void ScheduleIdleRecycle()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        CancellationTokenSource cts;
        TimeSpan delay;
        lock (_gate)
        {
            _coolCts?.Cancel();
            _coolCts?.Dispose();
            cts = new CancellationTokenSource();
            _coolCts = cts;
            delay = _idleRecycleDelay;
        }

        if (delay <= TimeSpan.Zero)
        {
            _ = RecycleIfCurrentAsync(cts);
            return;
        }

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    await RecycleIfCurrentAsync(cts).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Re-activated before TTL elapsed.
            }
        }, CancellationToken.None);
    }

    private async Task RecycleIfCurrentAsync(CancellationTokenSource expectedCts)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_coolCts, expectedCts))
            {
                return;
            }
        }
        await RecycleNowAsync().ConfigureAwait(false);
    }

    private void CancelCoolingTimer()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _coolCts;
            _coolCts = null;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void OnBackendNavigationCompleted(Uri? uri, bool isSuccess) =>
        NavigationCompleted?.Invoke(uri, isSuccess);

    private void OnBackendConsoleErrorCaptured(HtmlPreviewConsoleError error)
    {
        if (!CaptureConsoleErrors) return;
        _consoleErrors.Add(error);
        ConsoleErrorsChanged?.Invoke(_consoleErrors.Snapshot());
    }

    private static string DefaultCacheDirectory() =>
        Path.Combine(Path.GetTempPath(), "zcode-html-preview");
}

/// <summary>
/// Process-wide hook connecting <see cref="HtmlPreviewHost"/> controls to the active
/// <see cref="HtmlPreviewLeaseManager"/> registered by <c>App.axaml.cs</c>.
/// </summary>
public static class HtmlPreviewRuntime
{
    private static readonly Lock Gate = new();
    private static HtmlPreviewLeaseManager? _manager;

    public static HtmlPreviewLeaseManager? Manager
    {
        get
        {
            lock (Gate) return _manager;
        }
    }

    public static void Configure(HtmlPreviewLeaseManager? manager)
    {
        lock (Gate) _manager = manager;
    }
}
