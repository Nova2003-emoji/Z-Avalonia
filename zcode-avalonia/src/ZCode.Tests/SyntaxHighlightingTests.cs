using StreamMark.Avalonia.Extensions;
using StreamMark.Core.Highlighting;
using TKCode.Arc;
using ZCode.Controls;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// Regression guard for the Win11 M4.5 rendering defect: StreamMark showed the fenced block
/// chrome but one flat code color because no <see cref="MarkdownServices.Highlighter"/> was wired.
/// </summary>
public sealed class SyntaxHighlightingTests
{
    public SyntaxHighlightingTests() =>
        // The app installs this in Program.BuildAvaloniaApp; unit tests must do the same before
        // MarkdownHighlightPlugin captures the installed tokenizer.
        new ArcBuilder().UseArcControls().UseArcHighlighting();

    private const string Rust = """
    fn tail_window(rows: &[Row]) -> usize {
        let mut i = 0; // 尾页
        if rows.is_empty() { return 42; }
        i + 42
    }
    """;

    [Theory]
    [InlineData("rust")]
    [InlineData("rs")]
    [InlineData("csharp")]
    [InlineData("json")]
    [InlineData("bash")]
    public void Arc_monarch_bridge_supports_the_fenced_aliases_the_shell_uses(string language)
    {
        var highlighter = ArcSyntaxHighlighting.Highlighter;
        Assert.True(highlighter.SupportsLanguage(language), $"{language} should have a grammar");
    }

    [Fact]
    public void Rust_fence_produces_multiple_arc_token_colors()
    {
        var highlighter = ArcSyntaxHighlighting.Highlighter;
        var lines = highlighter.CreateSession("rust", HighlightThemeKind.Dark).Update(Rust);
        var colors = lines
            .SelectMany(line => line)
            .Select(token => token.Foreground)
            .Where(color => color != 0)
            .Distinct()
            .ToArray();

        Assert.True(colors.Length >= 3, $"expected keyword/type/comment/number colors, got {colors.Length}");
        Assert.DoesNotContain(0u, colors);
    }

    [Fact]
    public void Services_wire_streammark_and_reuse_one_highlighter()
    {
        var first = ArcSyntaxHighlighting.CreateServices();
        var second = ArcSyntaxHighlighting.CreateServices();

        Assert.NotNull(first.Highlighter);
        Assert.Same(first.Highlighter, second.Highlighter);
        Assert.Same(first.Highlighter, ArcSyntaxHighlighting.Highlighter);
    }
}
