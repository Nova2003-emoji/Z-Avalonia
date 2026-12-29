namespace ZCode.Controls;

/// <summary>
/// Semantic token role used to remap Monarch/Arc syntax tokens onto any built-in code theme.
/// </summary>
public enum CodeSyntaxRole
{
    Plain,
    Keyword,
    Type,
    String,
    Number,
    Comment,
    Function,
    Constant,
    Operator,
    Punctuation,
}

/// <summary>
/// Immutable ARGB palette (0xAARRGGBB) for one light or dark code highlighting theme.
/// Keeps all syntax color definitions out of XAML Views (preserving zero hardcoded hex in Views).
/// </summary>
public sealed record CodeThemePalette(
    string Id,
    string DisplayName,
    bool IsDark,
    uint Background,
    uint Border,
    uint Foreground,
    uint LineNumber,
    uint Keyword,
    uint Type,
    uint String,
    uint Number,
    uint Comment,
    uint Function,
    uint Constant,
    uint Operator,
    uint Punctuation)
{
    public uint ColorFor(CodeSyntaxRole role) => role switch
    {
        CodeSyntaxRole.Keyword => Keyword,
        CodeSyntaxRole.Type => Type,
        CodeSyntaxRole.String => String,
        CodeSyntaxRole.Number => Number,
        CodeSyntaxRole.Comment => Comment,
        CodeSyntaxRole.Function => Function,
        CodeSyntaxRole.Constant => Constant,
        CodeSyntaxRole.Operator => Operator,
        CodeSyntaxRole.Punctuation => Punctuation,
        _ => Foreground,
    };
}

/// <summary>
/// Curated light and dark code themes matching ZCode's appearance settings (Minimal Light,
/// GitHub Light/Dark, One Light/Dark Pro, Catppuccin Latte/Mocha, Solarized Light, Dracula,
/// Tokyo Night). Zero reflection, 100% NativeAOT-safe.
/// </summary>
public static class CodeThemeCatalog
{
    public static readonly CodeThemePalette MinimalLight = new(
        Id: "minimal-light",
        DisplayName: "Minimal Light",
        IsDark: false,
        Background: 0xFFF7F8FA,
        Border: 0x1F0A0A0A,
        Foreground: 0xFF24292F,
        LineNumber: 0xFF9CA3AF,
        Keyword: 0xFFCF222E,
        Type: 0xFF8250DF,
        String: 0xFF116329,
        Number: 0xFF0550AE,
        Comment: 0xFF6E7781,
        Function: 0xFF0969DA,
        Constant: 0xFF0550AE,
        Operator: 0xFF0969DA,
        Punctuation: 0xFF57606A);

    public static readonly CodeThemePalette GitHubLight = new(
        Id: "github-light",
        DisplayName: "GitHub Light",
        IsDark: false,
        Background: 0xFFFFFFFF,
        Border: 0xFFDFE3E8,
        Foreground: 0xFF1F2328,
        LineNumber: 0xFF8C959F,
        Keyword: 0xFFCF222E,
        Type: 0xFF953800,
        String: 0xFF0A3069,
        Number: 0xFF0550AE,
        Comment: 0xFF59636E,
        Function: 0xFF8250DF,
        Constant: 0xFF0550AE,
        Operator: 0xFFCF222E,
        Punctuation: 0xFF1F2328);

    public static readonly CodeThemePalette OneLight = new(
        Id: "one-light",
        DisplayName: "One Light",
        IsDark: false,
        Background: 0xFFFAFAFA,
        Border: 0xFFE5E5E6,
        Foreground: 0xFF383A42,
        LineNumber: 0xFFA0A1A7,
        Keyword: 0xFFA626A4,
        Type: 0xFFC18401,
        String: 0xFF50A14F,
        Number: 0xFF986801,
        Comment: 0xFFA0A1A7,
        Function: 0xFF4078F2,
        Constant: 0xFF0184BC,
        Operator: 0xFF0184BC,
        Punctuation: 0xFF383A42);

    public static readonly CodeThemePalette CatppuccinLatte = new(
        Id: "catppuccin-latte",
        DisplayName: "Catppuccin Latte",
        IsDark: false,
        Background: 0xFFEFF1F5,
        Border: 0xFFCCD0DA,
        Foreground: 0xFF4C4F69,
        LineNumber: 0xFF8C8FA1,
        Keyword: 0xFF8839EF,
        Type: 0xFFDF8E1D,
        String: 0xFF40A02B,
        Number: 0xFFFE640B,
        Comment: 0xFF9CA0B0,
        Function: 0xFF1E66F5,
        Constant: 0xFFFE640B,
        Operator: 0xFF04A5E5,
        Punctuation: 0xFF6C6F85);

    public static readonly CodeThemePalette SolarizedLight = new(
        Id: "solarized-light",
        DisplayName: "Solarized Light",
        IsDark: false,
        Background: 0xFFFDF6E3,
        Border: 0xFFEEE8D5,
        Foreground: 0xFF657B83,
        LineNumber: 0xFF93A1A1,
        Keyword: 0xFF859900,
        Type: 0xFFB58900,
        String: 0xFF2AA198,
        Number: 0xFFD33682,
        Comment: 0xFF93A1A1,
        Function: 0xFF268BD2,
        Constant: 0xFFCB4B16,
        Operator: 0xFF859900,
        Punctuation: 0xFF586E75);

    public static readonly CodeThemePalette GitHubDark = new(
        Id: "github-dark",
        DisplayName: "GitHub Dark",
        IsDark: true,
        Background: 0xFF0D1117,
        Border: 0xFF30363D,
        Foreground: 0xFFE6EDF3,
        LineNumber: 0xFF6E7681,
        Keyword: 0xFFFF7B72,
        Type: 0xFFD2A8FF,
        String: 0xFFA5D6FF,
        Number: 0xFF79C0FF,
        Comment: 0xFF8B949E,
        Function: 0xFF79C0FF,
        Constant: 0xFF79C0FF,
        Operator: 0xFFFF7B72,
        Punctuation: 0xFFC9D1D9);

    public static readonly CodeThemePalette OneDark = new(
        Id: "one-dark",
        DisplayName: "One Dark Pro",
        IsDark: true,
        Background: 0xFF1E222A,
        Border: 0xFF333842,
        Foreground: 0xFFABB2BF,
        LineNumber: 0xFF5C6370,
        Keyword: 0xFFC678DD,
        Type: 0xFFE5C07B,
        String: 0xFF98C379,
        Number: 0xFFD19A66,
        Comment: 0xFF5C6370,
        Function: 0xFF61AFEF,
        Constant: 0xFF56B6C2,
        Operator: 0xFF56B6C2,
        Punctuation: 0xFFABB2BF);

    public static readonly CodeThemePalette CatppuccinMocha = new(
        Id: "catppuccin-mocha",
        DisplayName: "Catppuccin Mocha",
        IsDark: true,
        Background: 0xFF1E1E2E,
        Border: 0xFF313244,
        Foreground: 0xFFCDD6F4,
        LineNumber: 0xFF6C7086,
        Keyword: 0xFFCBA6F7,
        Type: 0xFFF9E2AF,
        String: 0xFFA6E3A1,
        Number: 0xFFFAB387,
        Comment: 0xFF6C7086,
        Function: 0xFF89B4FA,
        Constant: 0xFFFAB387,
        Operator: 0xFF89DCEB,
        Punctuation: 0xFF9399B2);

    public static readonly CodeThemePalette Dracula = new(
        Id: "dracula",
        DisplayName: "Dracula",
        IsDark: true,
        Background: 0xFF282A36,
        Border: 0xFF44475A,
        Foreground: 0xFFF8F8F2,
        LineNumber: 0xFF6272A4,
        Keyword: 0xFFFF79C6,
        Type: 0xFF8BE9FD,
        String: 0xFFF1FA8C,
        Number: 0xFFBD93F9,
        Comment: 0xFF6272A4,
        Function: 0xFF50FA7B,
        Constant: 0xFFBD93F9,
        Operator: 0xFFFF79C6,
        Punctuation: 0xFFF8F8F2);

    public static readonly CodeThemePalette TokyoNight = new(
        Id: "tokyo-night",
        DisplayName: "Tokyo Night",
        IsDark: true,
        Background: 0xFF1A1B26,
        Border: 0xFF292E42,
        Foreground: 0xFFC0CAF5,
        LineNumber: 0xFF565F89,
        Keyword: 0xFFBB9AF7,
        Type: 0xFF2AC3DE,
        String: 0xFF9ECE6A,
        Number: 0xFFFF9E64,
        Comment: 0xFF565F89,
        Function: 0xFF7AA2F7,
        Constant: 0xFFFF9E64,
        Operator: 0xFF89DDFF,
        Punctuation: 0xFF9ABDF5);

    public static readonly IReadOnlyList<CodeThemePalette> LightThemes =
    [
        MinimalLight,
        GitHubLight,
        OneLight,
        CatppuccinLatte,
        SolarizedLight,
    ];

    public static readonly IReadOnlyList<CodeThemePalette> DarkThemes =
    [
        GitHubDark,
        OneDark,
        CatppuccinMocha,
        Dracula,
        TokyoNight,
    ];

    public static CodeThemePalette ResolveLight(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (var theme in LightThemes)
            {
                if (string.Equals(theme.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                    return theme;
            }
        }
        return MinimalLight;
    }

    public static CodeThemePalette ResolveDark(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (var theme in DarkThemes)
            {
                if (string.Equals(theme.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                    return theme;
            }
        }
        return GitHubDark;
    }

    public static CodeThemePalette Find(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var trimmed = id.Trim();
            foreach (var theme in LightThemes)
            {
                if (string.Equals(theme.Id, trimmed, StringComparison.OrdinalIgnoreCase))
                    return theme;
            }
            foreach (var theme in DarkThemes)
            {
                if (string.Equals(theme.Id, trimmed, StringComparison.OrdinalIgnoreCase))
                    return theme;
            }
        }
        return MinimalLight;
    }
}
