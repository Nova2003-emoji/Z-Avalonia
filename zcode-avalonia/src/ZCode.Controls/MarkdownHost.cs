using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Rendering;

namespace ZCode.Controls;

/// <summary>
/// Hosts one StreamMark <see cref="MarkdownView"/> for a single transcript card.
/// Subscribes to <see cref="ArcSyntaxHighlighting.AppearanceChanged"/> while attached so theme,
/// line-number, word-wrap, and code-font changes propagate live without leaking detached hosts.
/// </summary>
public sealed class MarkdownHost : ContentControl
{
    public static readonly StyledProperty<string> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownHost, string>(nameof(Markdown), string.Empty);

    private readonly MarkdownView _view;
    private bool _initialized;
    private bool _appearanceHooked;
    private string _lastAppliedText = string.Empty;
    private CodeAppearanceSettings _appliedAppearance = ArcSyntaxHighlighting.CurrentAppearance;

    public MarkdownHost()
    {
        _view = new MarkdownView
        {
            Focusable = true,
            IsTabStop = true,
            IsTaskInteractionEnabled = false,
        };
        MarkdownServices.SetServices(_view, ArcSyntaxHighlighting.CreateServices());
        Content = _view;
        Focusable = false;
        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;

        _view.LayoutUpdated += (_, _) => ApplyCodeWrap();
    }

    static MarkdownHost()
    {
        MarkdownProperty.Changed.AddClassHandler<MarkdownHost>((host, args) =>
            host.Apply(args.GetNewValue<string>()));
    }

    public string Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_appearanceHooked)
        {
            ArcSyntaxHighlighting.AppearanceChanged += OnCodeAppearanceChanged;
            _appearanceHooked = true;
        }
        var current = ArcSyntaxHighlighting.CurrentAppearance;
        var appearanceDrifted = _appliedAppearance != current;
        _appliedAppearance = current;
        MarkdownServices.SetServices(_view, ArcSyntaxHighlighting.CreateServices());
        if (_initialized)
        {
            if (appearanceDrifted)
            {
                _view.Markdown = Markdown ?? string.Empty;
            }
            _view.ApplyLatest();
        }
        Dispatcher.UIThread.Post(ApplyCodeWrap, DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_appearanceHooked)
        {
            ArcSyntaxHighlighting.AppearanceChanged -= OnCodeAppearanceChanged;
            _appearanceHooked = false;
        }
    }

    private void OnCodeAppearanceChanged(CodeAppearanceSettings settings)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_appearanceHooked) return;
            _appliedAppearance = settings;
            MarkdownServices.SetServices(_view, ArcSyntaxHighlighting.CreateServices());
            if (_initialized)
            {
                var current = Markdown ?? string.Empty;
                _view.Markdown = current;
                _view.ApplyLatest();
            }
            ApplyCodeWrap();
        }, DispatcherPriority.Background);
    }

    private void Apply(string? markdown)
    {
        var text = markdown ?? string.Empty;
        if (!_initialized)
        {
            _initialized = true;
            _lastAppliedText = text;
            _view.Markdown = text;
            _view.ApplyLatest();
        }
        else if (_lastAppliedText.Length > 0 && text.StartsWith(_lastAppliedText, StringComparison.Ordinal))
        {
            _lastAppliedText = text;
            try
            {
                _view.RefreshMarkdown(text);
                _view.ApplyLatest();
            }
            catch (InvalidOperationException)
            {
                // A deleted/recreated host cannot refresh; set a fresh document instead.
                _view.Markdown = text;
                _view.ApplyLatest();
            }
        }
        else
        {
            // Non-append replacement (e.g. switching files or editing source in the middle):
            // reset the document cleanly so no stale blocks from the previous document remain.
            _lastAppliedText = text;
            _view.Markdown = text;
            _view.ApplyLatest();
        }

        Dispatcher.UIThread.Post(ApplyCodeWrap, DispatcherPriority.Loaded);
    }

    private void ApplyCodeWrap()
    {
        var wrap = ArcSyntaxHighlighting.CurrentAppearance.WordWrap;
        foreach (var block in _view.GetVisualDescendants().OfType<CodeBlockView>())
        {
            if (block.Wrap != wrap) block.Wrap = wrap;
        }
    }
}
