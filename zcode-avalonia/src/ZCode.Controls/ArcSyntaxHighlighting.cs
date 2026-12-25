using StreamMark.Avalonia.Extensions;
using StreamMark.Core.Highlighting;
using TKCode.Arc;

namespace ZCode.Controls;

/// <summary>
/// Bridges TKCode.Arc's Monarch tokenizers into StreamMark, the renderer this shell uses.
/// <para>
/// <c>UseArcHighlighting()</c> installs the tokenizer used by TKCode.Arc's own <c>CodeBlock</c>,
/// but StreamMark reads <see cref="MarkdownServices.Highlighter"/>. <c>TKCode.Arc.Markdown</c>
/// ships the supported adapter; without it fenced blocks render with chrome (badge, copy,
/// download) but flat single-color code — the exact Win11 M4.5 defect.
/// </para>
/// </summary>
public static class ArcSyntaxHighlighting
{
    /// <summary>Grammar families the coding client hits first; loaded in the background.</summary>
    private static readonly string[] Prewarm =
    [
        "rust", "rs", "csharp", "json", "bash", "typescript", "javascript", "python", "go",
        "sql", "xml", "html", "css", "yaml", "toml", "diff",
    ];

    private static MarkdownHighlightPlugin? _plugin;

    /// <summary>The Arc-palette StreamMark highlighter (created once per process).</summary>
    public static ISyntaxHighlighter Highlighter => Plugin.Highlighter;

    private static MarkdownHighlightPlugin Plugin =>
        _plugin ??= new MarkdownHighlightPlugin(Prewarm);

    /// <summary>StreamMark services with syntax highlighting wired; attach with <c>SetServices</c>.</summary>
    public static MarkdownServices CreateServices() => new() { Highlighter = Highlighter };
}
