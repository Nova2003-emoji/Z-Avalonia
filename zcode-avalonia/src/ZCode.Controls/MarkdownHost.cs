using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Rendering;

namespace ZCode.Controls;

/// <summary>
/// Hosts one StreamMark <see cref="MarkdownView"/> for a single transcript card.
/// <para>
/// The M7.1 QA bug at 1280×800 was a long Rust line silently clipped at the code block's right
/// edge. StreamMark exposes a per-block soft-wrap toggle; we turn it on for every realized
/// <see cref="CodeBlockView"/> so long lines wrap inside the card at any window width. The block
/// keeps its language label and copy button.
/// </para>
/// </summary>
public sealed class MarkdownHost : ContentControl
{
    public static readonly StyledProperty<string> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownHost, string>(nameof(Markdown), string.Empty);

    private readonly MarkdownView _view;
    private bool _initialized;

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
        if (_initialized)
        {
            _view.ApplyLatest();
        }
        Dispatcher.UIThread.Post(ApplyCodeWrap, DispatcherPriority.Loaded);
    }

    private void Apply(string? markdown)
    {
        var text = markdown ?? string.Empty;
        if (!_initialized)
        {
            _initialized = true;
            _view.Markdown = text;
            _view.ApplyLatest();
        }
        else
        {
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

        Dispatcher.UIThread.Post(ApplyCodeWrap, DispatcherPriority.Loaded);
    }

    /// <summary>Soft-wrap every realized code block (no horizontal clipping at 1280×800).</summary>
    private void ApplyCodeWrap()
    {
        foreach (var block in _view.GetVisualDescendants().OfType<CodeBlockView>())
        {
            if (!block.Wrap) block.Wrap = true;
        }
    }
}
