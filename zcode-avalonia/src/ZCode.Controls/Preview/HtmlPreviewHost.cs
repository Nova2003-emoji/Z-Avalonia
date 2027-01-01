using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using ZCode.Domain.Preview;

namespace ZCode.Controls.Preview;

/// <summary>
/// Lightweight, engine-agnostic HTML preview container for right-drawer file tabs.
/// Holds zero browser resources when inactive; delegates lifecycle and backend pooling to
/// <see cref="HtmlPreviewRuntime.Manager"/>.
/// </summary>
public sealed class HtmlPreviewHost : ContentControl, IHtmlPreviewSlot
{
    object? IHtmlPreviewSlot.SlotContent
    {
        get => Content;
        set => Content = value;
    }
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<HtmlPreviewHost, bool>(nameof(IsActive));

    public static readonly StyledProperty<string?> WorkspaceRootProperty =
        AvaloniaProperty.Register<HtmlPreviewHost, string?>(nameof(WorkspaceRoot));

    public static readonly StyledProperty<string> RelativePathProperty =
        AvaloniaProperty.Register<HtmlPreviewHost, string>(nameof(RelativePath), string.Empty);

    public static readonly StyledProperty<string> HtmlContentProperty =
        AvaloniaProperty.Register<HtmlPreviewHost, string>(nameof(HtmlContent), string.Empty);

    public static readonly StyledProperty<bool> IsDirtyProperty =
        AvaloniaProperty.Register<HtmlPreviewHost, bool>(nameof(IsDirty));

    public static readonly StyledProperty<bool> AllowJavaScriptProperty =
        AvaloniaProperty.Register<HtmlPreviewHost, bool>(nameof(AllowJavaScript), defaultValue: true);

    public static readonly StyledProperty<long> RevisionProperty =
        AvaloniaProperty.Register<HtmlPreviewHost, long>(nameof(Revision));

    public static readonly StyledProperty<bool> IsDevServerModeProperty =
        AvaloniaProperty.Register<HtmlPreviewHost, bool>(nameof(IsDevServerMode));

    public static readonly StyledProperty<string?> DirectUrlProperty =
        AvaloniaProperty.Register<HtmlPreviewHost, string?>(nameof(DirectUrl));

    private bool _attached;
    private bool _refreshQueued;
    private long _lastAppliedRevision = -1;
    private string _lastAppliedPath = string.Empty;
    private bool _lastAppliedJs = true;
    private bool _lastAppliedDirty;
    private bool _lastAppliedDevServerMode;
    private string? _lastAppliedDirectUrl;

    public HtmlPreviewHost()
    {
        Focusable = false;
        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
    }

    static HtmlPreviewHost()
    {
        IsActiveProperty.Changed.AddClassHandler<HtmlPreviewHost>((h, _) => h.ScheduleSync(forceReload: false));
        WorkspaceRootProperty.Changed.AddClassHandler<HtmlPreviewHost>((h, _) => h.ScheduleSync(forceReload: true));
        RelativePathProperty.Changed.AddClassHandler<HtmlPreviewHost>((h, _) => h.ScheduleSync(forceReload: true));
        HtmlContentProperty.Changed.AddClassHandler<HtmlPreviewHost>((h, _) => h.ScheduleSync(forceReload: false));
        IsDirtyProperty.Changed.AddClassHandler<HtmlPreviewHost>((h, _) => h.ScheduleSync(forceReload: true));
        AllowJavaScriptProperty.Changed.AddClassHandler<HtmlPreviewHost>((h, _) => h.ScheduleSync(forceReload: true));
        RevisionProperty.Changed.AddClassHandler<HtmlPreviewHost>((h, _) => h.ScheduleSync(forceReload: true));
        IsDevServerModeProperty.Changed.AddClassHandler<HtmlPreviewHost>((h, _) => h.ScheduleSync(forceReload: true));
        DirectUrlProperty.Changed.AddClassHandler<HtmlPreviewHost>((h, _) => h.ScheduleSync(forceReload: true));
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public string? WorkspaceRoot
    {
        get => GetValue(WorkspaceRootProperty);
        set => SetValue(WorkspaceRootProperty, value);
    }

    public string RelativePath
    {
        get => GetValue(RelativePathProperty);
        set => SetValue(RelativePathProperty, value);
    }

    public string HtmlContent
    {
        get => GetValue(HtmlContentProperty);
        set => SetValue(HtmlContentProperty, value);
    }

    public bool IsDirty
    {
        get => GetValue(IsDirtyProperty);
        set => SetValue(IsDirtyProperty, value);
    }

    public bool AllowJavaScript
    {
        get => GetValue(AllowJavaScriptProperty);
        set => SetValue(AllowJavaScriptProperty, value);
    }

    public long Revision
    {
        get => GetValue(RevisionProperty);
        set => SetValue(RevisionProperty, value);
    }

    public bool IsDevServerMode
    {
        get => GetValue(IsDevServerModeProperty);
        set => SetValue(IsDevServerModeProperty, value);
    }

    public string? DirectUrl
    {
        get => GetValue(DirectUrlProperty);
        set => SetValue(DirectUrlProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        ScheduleSync(forceReload: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        HtmlPreviewRuntime.Manager?.Deactivate(this);
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        HtmlPreviewRuntime.Manager?.NotifyThemeChanged(IsDarkTheme());
    }

    private void ScheduleSync(bool forceReload)
    {
        if (forceReload)
        {
            _lastAppliedRevision = -1;
        }

        if (_refreshQueued) return;
        _refreshQueued = true;

        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            SyncNow();
        }, DispatcherPriority.Loaded);
    }

    private void SyncNow()
    {
        var manager = HtmlPreviewRuntime.Manager;
        if (manager is null) return;

        if (!_attached || !IsActive || !IsEffectivelyVisible)
        {
            manager.Deactivate(this);
            return;
        }

        if (IsDevServerMode)
        {
            var rawUrl = DirectUrl;
            if (!HtmlPreviewSecurity.TryValidateLoopbackDevServerUrl(rawUrl, out var validUri, out _) || validUri is null)
            {
                manager.Deactivate(this);
                return;
            }

            var devRev = Revision;
            if (_lastAppliedDevServerMode
                && devRev == _lastAppliedRevision
                && string.Equals(validUri.AbsoluteUri, _lastAppliedDirectUrl, StringComparison.Ordinal)
                && Content is not null)
            {
                return;
            }

            _lastAppliedDevServerMode = true;
            _lastAppliedDirectUrl = validUri.AbsoluteUri;
            _lastAppliedRevision = devRev;

            var devDoc = new HtmlPreviewDocument(
                WorkspaceRoot: null,
                RelativePath: validUri.AbsoluteUri,
                InMemoryHtml: null,
                AllowJavaScript: true,
                IsDarkTheme: IsDarkTheme(),
                Revision: devRev,
                PreferInMemory: false,
                DirectUrl: validUri);

            _ = manager.ActivateAsync(this, devDoc);
            return;
        }

        var path = RelativePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            manager.Deactivate(this);
            return;
        }

        var rev = Revision;
        var js = AllowJavaScript;
        var dirty = IsDirty;
        if (!_lastAppliedDevServerMode
            && rev == _lastAppliedRevision
            && string.Equals(path, _lastAppliedPath, StringComparison.Ordinal)
            && js == _lastAppliedJs
            && dirty == _lastAppliedDirty
            && Content is not null)
        {
            return;
        }

        _lastAppliedDevServerMode = false;
        _lastAppliedDirectUrl = null;
        _lastAppliedRevision = rev;
        _lastAppliedPath = path;
        _lastAppliedJs = js;
        _lastAppliedDirty = dirty;

        // Serve from disk when clean & present locally (preserves untruncated large files + sibling
        // assets); prefer the live buffer on unsaved edits and fall back to it for mock/remote paths.
        var doc = new HtmlPreviewDocument(
            WorkspaceRoot,
            path,
            HtmlContent,
            js,
            IsDarkTheme(),
            rev,
            PreferInMemory: dirty);

        _ = manager.ActivateAsync(this, doc);
    }

    private bool IsDarkTheme() => ActualThemeVariant == ThemeVariant.Dark;
}
