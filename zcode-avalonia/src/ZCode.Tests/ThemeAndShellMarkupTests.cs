using System.Text.RegularExpressions;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// Guards the M7.0 design-system contract without booting Avalonia: the token file must declare
/// the full Neutral + Sky palette in both theme dictionaries, and no shell view may reintroduce a
/// literal colour or a floating layer around a text input.
/// </summary>
public sealed class ThemeAndShellMarkupTests
{
    private static string RepoRoot()
    {
        var directory = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(directory))
        {
            if (File.Exists(Path.Combine(directory, "ZCode.sln"))) return directory;
            directory = Directory.GetParent(directory)?.FullName;
        }

        throw new InvalidOperationException("ZCode.sln not found above " + AppContext.BaseDirectory);
    }

    private static string ThemeTokens() =>
        File.ReadAllText(Path.Combine(RepoRoot(), "src", "ZCode.Controls", "Themes", "ThemeTokens.axaml"));

    [Fact]
    public void ThemeTokensDeclareEveryM70TokenInBothThemes()
    {
        var text = ThemeTokens();
        string[] brushes =
        [
            "BgCanvas", "BgSidebar", "BgSurface", "BgElevated", "BgHover", "BgSelected", "UserBubbleBg",
            "BorderSubtle", "BorderStrong", "TextPrimary", "TextSecondary", "TextMuted", "AccentPrimary",
            "UnreadDot", "IdleViolet", "IdleVioletBg", "PrimaryCtaBg", "PrimaryCtaFg", "OnAccentFg",
            "StatusSuccess", "StatusWarning", "StatusDanger", "DiffAddedBg", "DiffRemovedBg",
        ];

        foreach (var token in brushes)
        {
            var count = Regex.Matches(text, $"x:Key=\"{token}\"").Count;
            Assert.Equal(2, count);
        }

        string[] metrics =
        [
            "FontSizeXs", "FontSizeSm", "FontSizeCaption", "FontSizeBase", "FontSizeLg",
            "FontSizeTitle", "RadiusSm", "RadiusMd", "RadiusLg", "MonoFontFamily",
        ];
        foreach (var token in metrics)
        {
            Assert.Contains($"x:Key=\"{token}\"", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ThemeTokensMatchTheOfficialLightAndDarkValues()
    {
        var text = ThemeTokens();
        (string Key, string Light, string Dark)[] expected =
        [
            ("BgCanvas", "#FFFAFAFA", "#FF171717"),
            ("BgSidebar", "#FFF5F5F5", "#FF0A0A0A"),
            ("BgSurface", "#FFFAFAFB", "#FF1A1C20"),
            ("BgElevated", "#FFF5F6F8", "#FF1F2126"),
            ("BgHover", "#FFECEDF0", "#FF272A30"),
            ("BgSelected", "#1A0A0A0A", "#1AFFFFFF"),
            ("UserBubbleBg", "#0D0A0A0A", "#14FFFFFF"),
            ("BorderSubtle", "#1A0A0A0A", "#1AFFFFFF"),
            ("BorderStrong", "#330A0A0A", "#4DFFFFFF"),
            ("TextPrimary", "#FF111318", "#FFECEEF2"),
            ("TextSecondary", "#FF525866", "#FF9BA1AE"),
            ("TextMuted", "#FF7C8494", "#FF848B98"),
            ("AccentPrimary", "#FF0EA5E9", "#FF38BDF8"),
            ("UnreadDot", "#FF0EA5E9", "#FF38BDF8"),
            ("IdleViolet", "#FF7C3AED", "#FFA78BFA"),
            ("IdleVioletBg", "#FFF5F3FF", "#332E1065"),
            ("PrimaryCtaBg", "#FF111318", "#FFF4F5F7"),
            ("PrimaryCtaFg", "#FFFFFFFF", "#FF111215"),
            ("OnAccentFg", "#FFFFFFFF", "#FFFFFFFF"),
            ("StatusSuccess", "#FF16A34A", "#FF22C55E"),
            ("StatusWarning", "#FFCA8A04", "#FFEAB308"),
            ("StatusDanger", "#FFDC2626", "#FFEF4444"),
            ("DiffAddedBg", "#1A16A34A", "#2422C55E"),
            ("DiffRemovedBg", "#1ADC2626", "#24EF4444"),
        ];

        foreach (var (key, light, dark) in expected)
        {
            Assert.Contains($"{key}\" Color=\"{light}\"", text, StringComparison.Ordinal);
            Assert.Contains($"{key}\" Color=\"{dark}\"", text, StringComparison.Ordinal);
        }

        Assert.Contains("<x:Double x:Key=\"FontSizeXs\">10</x:Double>", text, StringComparison.Ordinal);
        Assert.Contains("<CornerRadius x:Key=\"RadiusSm\">4</CornerRadius>", text, StringComparison.Ordinal);
    }

    [Fact]
    public void NoHardcodedColoursOrFloatingLayersInShellViews()
    {
        var root = Path.Combine(RepoRoot(), "src", "ZCode.App");
        var files = Directory.GetFiles(Path.Combine(root, "Views"), "*.axaml", SearchOption.AllDirectories)
            .Append(Path.Combine(root, "App.axaml"));
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotMatch(new Regex("#[0-9A-Fa-f]{3,8}\\b"), text);
            // Comments must not even mention the forbidden layer type: guard the whole file.
            Assert.DoesNotContain("Flyout", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EveryViewDeclaresCompiledBindingDataTypesAndHidesInternalRowCounts()
    {
        var views = Path.Combine(RepoRoot(), "src", "ZCode.App", "Views");
        foreach (var file in Directory.GetFiles(views, "*.axaml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.Contains("x:DataType=", text, StringComparison.Ordinal);
        }

        var transcript = File.ReadAllText(Path.Combine(views, "Shell", "TranscriptView.axaml"));
        Assert.DoesNotContain("Text=\"{Binding Session.WindowLabel}\"", transcript,
            StringComparison.Ordinal);
        Assert.DoesNotContain("ToolTip.Tip=\"{Binding Session.WindowLabel}\"", transcript,
            StringComparison.Ordinal);

        var composer = File.ReadAllText(Path.Combine(views, "Shell", "ComposerView.axaml"));
        Assert.Contains("ColumnDefinitions=\"*,Auto\"", composer, StringComparison.Ordinal);
        Assert.Contains("ColumnSpacing=\"10\"", composer, StringComparison.Ordinal);
        Assert.Contains("ContextRing", composer, StringComparison.Ordinal);
        Assert.DoesNotContain("ComboBox", composer, StringComparison.Ordinal);
    }

    [Fact]
    public void MonoFontFamilyIsCjkSafe()
    {
        var text = ThemeTokens();
        Assert.Contains("Sarasa Mono SC", text, StringComparison.Ordinal);
        Assert.Contains("Noto Sans Mono CJK SC", text, StringComparison.Ordinal);
    }
}
