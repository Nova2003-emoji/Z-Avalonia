using System.Collections.Immutable;
using StreamMark.Avalonia.Extensions;
using StreamMark.Core.Highlighting;
using TKCode.Arc;

namespace ZCode.Controls;

/// <summary>
/// Active code appearance configuration shared between StreamMark markdown blocks and code previews.
/// </summary>
public sealed record CodeAppearanceSettings(
    string LightThemeId,
    string DarkThemeId,
    bool ShowLineNumbers,
    bool WordWrap,
    double CodeFontSize)
{
    public static readonly CodeAppearanceSettings Default = new(
        LightThemeId: CodeThemeCatalog.MinimalLight.Id,
        DarkThemeId: CodeThemeCatalog.GitHubDark.Id,
        ShowLineNumbers: true,
        WordWrap: false,
        CodeFontSize: 12);
}

/// <summary>
/// Bridges TKCode.Arc's Monarch tokenizers into StreamMark, with live remapping onto the user's
/// selected light and dark <see cref="CodeThemePalette"/>.
/// <para>
/// <see cref="Highlighter"/> remains a process-wide singleton so StreamMark consumers and tests
/// observe stable identity while theme changes take effect immediately on refresh.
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

    private static readonly Lock Gate = new();
    private static MarkdownHighlightPlugin? _plugin;
    private static ThemedSyntaxHighlighter? _themedHighlighter;
    private static CodeAppearanceSettings _current = CodeAppearanceSettings.Default;

    /// <summary>Raised on the caller thread after <see cref="ApplyCodeAppearance"/> mutates settings.</summary>
    public static event Action<CodeAppearanceSettings>? AppearanceChanged;

    public static CodeAppearanceSettings CurrentAppearance => Volatile.Read(ref _current);

    /// <summary>The themed StreamMark highlighter (created once per process).</summary>
    public static ISyntaxHighlighter Highlighter
    {
        get
        {
            var existing = Volatile.Read(ref _themedHighlighter);
            if (existing is not null) return existing;
            lock (Gate)
            {
                _plugin ??= new MarkdownHighlightPlugin(Prewarm);
                _themedHighlighter ??= new ThemedSyntaxHighlighter(_plugin.Highlighter);
                return _themedHighlighter;
            }
        }
    }

    public static void ApplyCodeAppearance(
        string? lightThemeId,
        string? darkThemeId,
        bool showLineNumbers,
        bool wordWrap,
        double codeFontSize)
    {
        var next = new CodeAppearanceSettings(
            CodeThemeCatalog.ResolveLight(lightThemeId).Id,
            CodeThemeCatalog.ResolveDark(darkThemeId).Id,
            showLineNumbers,
            wordWrap,
            Math.Clamp(double.IsFinite(codeFontSize) ? codeFontSize : 12, 10, 20));

        var prev = Interlocked.Exchange(ref _current, next);
        if (prev == next) return;
        AppearanceChanged?.Invoke(next);
    }

    /// <summary>
    /// StreamMark services with themed syntax highlighting and current code-block options wired;
    /// attach with <c>MarkdownServices.SetServices</c>.
    /// </summary>
    public static MarkdownServices CreateServices()
    {
        var appearance = CurrentAppearance;
        return new MarkdownServices
        {
            Highlighter = Highlighter,
            CodeBlocks = new CodeBlockOptions
            {
                ShowLineNumbers = appearance.ShowLineNumbers,
            },
        };
    }

    /// <summary>
    /// Highlights <paramref name="code"/> directly for an explicit <see cref="CodeThemePalette"/>
    /// (used by the side-by-side light/dark preview cards in Appearance settings).
    /// </summary>
    public static IReadOnlyList<ImmutableArray<HighlightToken>> HighlightForPalette(
        string code,
        string language,
        CodeThemePalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        var themed = (ThemedSyntaxHighlighter)Highlighter;
        return themed.HighlightWithExplicitPalette(code, language, palette);
    }

    private sealed class ThemedSyntaxHighlighter : ISyntaxHighlighter
    {
        private readonly ISyntaxHighlighter _inner;
        private readonly Lock _calibGate = new();
        private Dictionary<uint, CodeSyntaxRole>? _lightRoleMap;
        private Dictionary<uint, CodeSyntaxRole>? _darkRoleMap;

        public ThemedSyntaxHighlighter(ISyntaxHighlighter inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        public bool SupportsLanguage(string? language) => _inner.SupportsLanguage(language);

        public (uint Foreground, uint Background) GetThemeColors(HighlightThemeKind theme)
        {
            var palette = ResolveActivePalette(theme);
            return (palette.Foreground, palette.Background);
        }

        public IHighlightSession CreateSession(string language, HighlightThemeKind theme)
        {
            var innerSession = _inner.CreateSession(language, theme);
            return new ThemedHighlightSession(this, innerSession, theme, explicitPalette: null);
        }

        public IReadOnlyList<ImmutableArray<HighlightToken>> HighlightWithExplicitPalette(
            string code,
            string language,
            CodeThemePalette palette)
        {
            var kind = palette.IsDark ? HighlightThemeKind.Dark : HighlightThemeKind.Light;
            using var session = new ThemedHighlightSession(
                this,
                _inner.CreateSession(language, kind),
                kind,
                palette);
            return session.Update(code);
        }

        internal CodeThemePalette ResolveActivePalette(HighlightThemeKind theme)
        {
            var settings = CurrentAppearance;
            return theme == HighlightThemeKind.Dark
                ? CodeThemeCatalog.ResolveDark(settings.DarkThemeId)
                : CodeThemeCatalog.ResolveLight(settings.LightThemeId);
        }

        internal uint RemapColor(uint arcArgb, HighlightThemeKind kind, CodeThemePalette palette)
        {
            if (arcArgb == 0) return 0;
            var map = GetRoleMap(kind);
            if (map.TryGetValue(arcArgb, out var role))
            {
                return palette.ColorFor(role);
            }
            return arcArgb;
        }

        private Dictionary<uint, CodeSyntaxRole> GetRoleMap(HighlightThemeKind kind)
        {
            var cached = kind == HighlightThemeKind.Dark
                ? Volatile.Read(ref _darkRoleMap)
                : Volatile.Read(ref _lightRoleMap);
            if (cached is not null) return cached;

            lock (_calibGate)
            {
                cached = kind == HighlightThemeKind.Dark ? _darkRoleMap : _lightRoleMap;
                if (cached is not null) return cached;

                var built = CalibrateRoleMap(kind);
                if (built.Count > 0)
                {
                    if (kind == HighlightThemeKind.Dark)
                        _darkRoleMap = built;
                    else
                        _lightRoleMap = built;
                }
                return built;
            }
        }

        /// <summary>
        /// Self-calibrates Arc's native Monarch token ARGB values into semantic roles once per
        /// theme variant so theme remapping never drifts across TKCode.Arc package upgrades.
        /// </summary>
        private Dictionary<uint, CodeSyntaxRole> CalibrateRoleMap(HighlightThemeKind kind)
        {
            var map = new Dictionary<uint, CodeSyntaxRole>();
            const string probe =
                "const themePreview: ThemeConfig = {\n" +
                "  surface: \"sidebar\",\n" +
                "  contrast: 45, // note\n" +
                "};\n" +
                "function run(x: number): boolean { return x + 1 === 2 && true; }\n";
            var probeLines = probe.Split('\n');

            try
            {
                using var session = _inner.CreateSession("typescript", kind);
                var tokenLines = session.Update(probe);
                for (var i = 0; i < tokenLines.Count && i < probeLines.Length; i++)
                {
                    var line = probeLines[i];
                    foreach (var tok in tokenLines[i])
                    {
                        if (tok.Foreground == 0 || tok.Start < 0 || tok.Length <= 0 || tok.Start >= line.Length)
                            continue;
                        var len = Math.Min(tok.Length, line.Length - tok.Start);
                        var fragment = line.AsSpan(tok.Start, len).Trim();
                        var role = ClassifyProbeToken(fragment);
                        if (role != CodeSyntaxRole.Plain)
                        {
                            map.TryAdd(tok.Foreground, role);
                        }
                    }
                }
            }
            catch
            {
                // If calibration cannot run (e.g. grammar not installed), passthrough keeps Arc colors.
            }

            return map;
        }

        private static CodeSyntaxRole ClassifyProbeToken(ReadOnlySpan<char> fragment)
        {
            if (fragment.IsEmpty) return CodeSyntaxRole.Plain;
            if (fragment.StartsWith("//")) return CodeSyntaxRole.Comment;
            if (fragment[0] == '"') return CodeSyntaxRole.String;
            if (fragment.SequenceEqual("const") || fragment.SequenceEqual("function") || fragment.SequenceEqual("return"))
                return CodeSyntaxRole.Keyword;
            if (fragment.SequenceEqual("ThemeConfig") || fragment.SequenceEqual("number") || fragment.SequenceEqual("boolean"))
                return CodeSyntaxRole.Type;
            if (fragment.SequenceEqual("45") || fragment.SequenceEqual("1") || fragment.SequenceEqual("2"))
                return CodeSyntaxRole.Number;
            if (fragment.SequenceEqual("true"))
                return CodeSyntaxRole.Constant;
            if (fragment.SequenceEqual("run"))
                return CodeSyntaxRole.Function;
            if (fragment.SequenceEqual("===") || fragment.SequenceEqual("&&") || fragment.SequenceEqual("+") || fragment.SequenceEqual("="))
                return CodeSyntaxRole.Operator;
            if (fragment.SequenceEqual("{") || fragment.SequenceEqual("}") || fragment.SequenceEqual(";") || fragment.SequenceEqual(","))
                return CodeSyntaxRole.Punctuation;
            return CodeSyntaxRole.Plain;
        }
    }

    private sealed class ThemedHighlightSession : IHighlightSession
    {
        private readonly ThemedSyntaxHighlighter _owner;
        private readonly IHighlightSession _inner;
        private readonly HighlightThemeKind _themeKind;
        private readonly CodeThemePalette? _explicitPalette;

        public ThemedHighlightSession(
            ThemedSyntaxHighlighter owner,
            IHighlightSession inner,
            HighlightThemeKind themeKind,
            CodeThemePalette? explicitPalette)
        {
            _owner = owner;
            _inner = inner;
            _themeKind = themeKind;
            _explicitPalette = explicitPalette;
        }

        public IReadOnlyList<ImmutableArray<HighlightToken>> Update(string code)
        {
            var rawLines = _inner.Update(code);
            var palette = _explicitPalette ?? _owner.ResolveActivePalette(_themeKind);
            var result = new ImmutableArray<HighlightToken>[rawLines.Count];
            for (var i = 0; i < rawLines.Count; i++)
            {
                var line = rawLines[i];
                if (line.IsDefaultOrEmpty)
                {
                    result[i] = ImmutableArray<HighlightToken>.Empty;
                    continue;
                }

                var builder = ImmutableArray.CreateBuilder<HighlightToken>(line.Length);
                for (var j = 0; j < line.Length; j++)
                {
                    var tok = line[j];
                    var color = _owner.RemapColor(tok.Foreground, _themeKind, palette);
                    builder.Add(new HighlightToken(tok.Start, tok.Length, color, tok.Style));
                }
                result[i] = builder.MoveToImmutable();
            }
            return result;
        }

        public void Dispose() => _inner.Dispose();
    }
}
