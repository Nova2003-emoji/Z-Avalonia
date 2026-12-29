using System.Collections.Immutable;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using StreamMark.Core.Highlighting;

namespace ZCode.Controls;

/// <summary>
/// Live syntax-highlighted code preview card used in Appearance settings to preview light and
/// dark code themes side-by-side with live line numbers, word-wrap, and code font size.
/// All colors come from <see cref="CodeThemeCatalog"/> (zero hardcoded hex in Views).
/// </summary>
public sealed class CodePreviewControl : ContentControl
{
    public const string DefaultSampleCode =
        "const themePreview: ThemeConfig = {\n" +
        "  surface: \"sidebar\",\n" +
        "  accent: \"#339CFF\",\n" +
        "  contrast: 45,\n" +
        "};";

    public static readonly StyledProperty<string> ThemeIdProperty =
        AvaloniaProperty.Register<CodePreviewControl, string>(nameof(ThemeId), CodeThemeCatalog.MinimalLight.Id);

    public static readonly StyledProperty<bool> ShowLineNumbersProperty =
        AvaloniaProperty.Register<CodePreviewControl, bool>(nameof(ShowLineNumbers), true);

    public static readonly StyledProperty<bool> WordWrapProperty =
        AvaloniaProperty.Register<CodePreviewControl, bool>(nameof(WordWrap), false);

    public static readonly StyledProperty<double> CodeFontSizeProperty =
        AvaloniaProperty.Register<CodePreviewControl, double>(nameof(CodeFontSize), 12);

    public static readonly StyledProperty<string> SampleCodeProperty =
        AvaloniaProperty.Register<CodePreviewControl, string>(nameof(SampleCode), DefaultSampleCode);

    private readonly Border _frame;
    private readonly ScrollViewer _scroller;
    private readonly StackPanel _linesPanel;

    static CodePreviewControl()
    {
        ThemeIdProperty.Changed.AddClassHandler<CodePreviewControl>((c, _) => c.Rebuild());
        ShowLineNumbersProperty.Changed.AddClassHandler<CodePreviewControl>((c, _) => c.Rebuild());
        WordWrapProperty.Changed.AddClassHandler<CodePreviewControl>((c, _) => c.Rebuild());
        CodeFontSizeProperty.Changed.AddClassHandler<CodePreviewControl>((c, _) => c.Rebuild());
        SampleCodeProperty.Changed.AddClassHandler<CodePreviewControl>((c, _) => c.Rebuild());
    }

    public CodePreviewControl()
    {
        _linesPanel = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(12, 10, 12, 10),
        };

        _scroller = new ScrollViewer
        {
            Content = _linesPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        _frame = new Border
        {
            Child = _scroller,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            MinHeight = 116,
        };

        Content = _frame;
        Focusable = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Rebuild();
    }

    public string ThemeId
    {
        get => GetValue(ThemeIdProperty);
        set => SetValue(ThemeIdProperty, value);
    }

    public bool ShowLineNumbers
    {
        get => GetValue(ShowLineNumbersProperty);
        set => SetValue(ShowLineNumbersProperty, value);
    }

    public bool WordWrap
    {
        get => GetValue(WordWrapProperty);
        set => SetValue(WordWrapProperty, value);
    }

    public double CodeFontSize
    {
        get => GetValue(CodeFontSizeProperty);
        set => SetValue(CodeFontSizeProperty, value);
    }

    public string SampleCode
    {
        get => GetValue(SampleCodeProperty);
        set => SetValue(SampleCodeProperty, value);
    }

    private FontFamily ResolveMonoFont()
    {
        if (this.TryFindResource("MonoFontFamily", ActualThemeVariant, out var res) && res is FontFamily ff)
            return ff;
        return new FontFamily("Cascadia Mono, Consolas, monospace");
    }

    private void Rebuild()
    {
        var palette = CodeThemeCatalog.Find(ThemeId);
        var fontSize = Math.Clamp(double.IsFinite(CodeFontSize) ? CodeFontSize : 12, 10, 20);
        var lineHeight = Math.Round(fontSize * 1.55);
        var mono = ResolveMonoFont();
        var wrap = WordWrap;

        _frame.Background = new SolidColorBrush(Color.FromUInt32(palette.Background));
        _frame.BorderBrush = new SolidColorBrush(Color.FromUInt32(palette.Border));
        _scroller.HorizontalScrollBarVisibility = wrap
            ? ScrollBarVisibility.Disabled
            : ScrollBarVisibility.Auto;

        var defaultFg = new SolidColorBrush(Color.FromUInt32(palette.Foreground));
        var lineNumFg = new SolidColorBrush(Color.FromUInt32(palette.LineNumber));
        var brushCache = new Dictionary<uint, IBrush>();

        var code = string.IsNullOrEmpty(SampleCode) ? DefaultSampleCode : SampleCode;
        var sourceLines = code.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        IReadOnlyList<ImmutableArray<HighlightToken>>? highlighted = null;
        try
        {
            highlighted = ArcSyntaxHighlighting.HighlightForPalette(code, "typescript", palette);
        }
        catch
        {
            // Fallback to plain palette foreground when tokenizer is unavailable (e.g. designer).
        }

        _linesPanel.Children.Clear();
        var digits = Math.Max(1, sourceLines.Length.ToString(CultureInfo.InvariantCulture).Length);
        var gutterWidth = Math.Max(20, digits * fontSize * 0.7 + 12);

        for (var i = 0; i < sourceLines.Length; i++)
        {
            var lineText = sourceLines[i];
            var codeBlock = new SelectableTextBlock
            {
                FontFamily = mono,
                FontSize = fontSize,
                LineHeight = lineHeight,
                Foreground = defaultFg,
                TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            };

            var tokens = highlighted is not null && i < highlighted.Count
                ? highlighted[i]
                : ImmutableArray<HighlightToken>.Empty;
            PopulateInlines(codeBlock, lineText, tokens, defaultFg, brushCache);

            if (ShowLineNumbers)
            {
                var row = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions($"{gutterWidth.ToString(CultureInfo.InvariantCulture)},*"),
                    ColumnSpacing = 10,
                };
                var num = new TextBlock
                {
                    Text = (i + 1).ToString(CultureInfo.InvariantCulture),
                    FontFamily = mono,
                    FontSize = fontSize,
                    LineHeight = lineHeight,
                    Foreground = lineNumFg,
                    TextAlignment = TextAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    IsHitTestVisible = false,
                };
                Grid.SetColumn(num, 0);
                Grid.SetColumn(codeBlock, 1);
                row.Children.Add(num);
                row.Children.Add(codeBlock);
                _linesPanel.Children.Add(row);
            }
            else
            {
                _linesPanel.Children.Add(codeBlock);
            }
        }
    }

    private static void PopulateInlines(
        SelectableTextBlock target,
        string lineText,
        ImmutableArray<HighlightToken> tokens,
        IBrush defaultFg,
        Dictionary<uint, IBrush> brushCache)
    {
        if (string.IsNullOrEmpty(lineText))
        {
            target.Text = " ";
            return;
        }

        if (tokens.IsDefaultOrEmpty)
        {
            target.Text = lineText;
            return;
        }

        target.Inlines ??= new InlineCollection();
        var cursor = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            var start = Math.Clamp(tok.Start, cursor, lineText.Length);
            if (start > cursor)
            {
                target.Inlines.Add(new Run(lineText[cursor..start]) { Foreground = defaultFg });
            }

            var end = Math.Clamp(tok.Start + tok.Length, start, lineText.Length);
            if (end > start)
            {
                IBrush brush;
                if (tok.Foreground == 0)
                {
                    brush = defaultFg;
                }
                else if (!brushCache.TryGetValue(tok.Foreground, out brush!))
                {
                    brush = new SolidColorBrush(Color.FromUInt32(tok.Foreground));
                    brushCache[tok.Foreground] = brush;
                }
                var run = new Run(lineText[start..end]) { Foreground = brush };
                if (tok.Style.HasFlag(HighlightFontStyle.Italic))
                    run.FontStyle = FontStyle.Italic;
                if (tok.Style.HasFlag(HighlightFontStyle.Bold))
                    run.FontWeight = FontWeight.SemiBold;
                target.Inlines.Add(run);
                cursor = end;
            }
        }

        if (cursor < lineText.Length)
        {
            target.Inlines.Add(new Run(lineText[cursor..]) { Foreground = defaultFg });
        }
    }
}
