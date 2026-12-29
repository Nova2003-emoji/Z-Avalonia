using StreamMark.Core.Highlighting;
using TKCode.Arc;
using Xunit;
using ZCode.Controls;
using ZCode.ViewModels.Shell;

namespace ZCode.Tests;

public sealed class AppearanceAndCodeThemeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _layoutPath;

    public AppearanceAndCodeThemeTests()
    {
        new ArcBuilder().UseArcControls().UseArcHighlighting();
        _tempDir = Path.Combine(Path.GetTempPath(), "zcode-appearance-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _layoutPath = Path.Combine(_tempDir, "avalonia-layout.json");
    }

    public void Dispose()
    {
        ArcSyntaxHighlighting.ApplyCodeAppearance(
            CodeThemeCatalog.MinimalLight.Id,
            CodeThemeCatalog.GitHubDark.Id,
            showLineNumbers: true,
            wordWrap: false,
            codeFontSize: 12);
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Layout_persists_font_sizes_and_code_theme_options_across_reload()
    {
        var vm = new WorkbenchLayoutViewModel(_layoutPath);
        Assert.Equal(14, vm.UiFontSize);
        Assert.Equal(12, vm.CodeFontSize);
        Assert.Equal("minimal-light", vm.LightCodeTheme);
        Assert.Equal("github-dark", vm.DarkCodeTheme);
        Assert.True(vm.CodeShowLineNumbers);
        Assert.False(vm.CodeWordWrap);

        vm.UiFontSize = 16;
        vm.CodeFontSize = 14;
        vm.LightCodeTheme = "solarized-light";
        vm.DarkCodeTheme = "dracula";
        vm.CodeShowLineNumbers = false;
        vm.CodeWordWrap = true;

        var reloaded = new WorkbenchLayoutViewModel(_layoutPath);
        Assert.Equal(16, reloaded.UiFontSize);
        Assert.Equal(14, reloaded.CodeFontSize);
        Assert.Equal("solarized-light", reloaded.LightCodeTheme);
        Assert.Equal("dracula", reloaded.DarkCodeTheme);
        Assert.False(reloaded.CodeShowLineNumbers);
        Assert.True(reloaded.CodeWordWrap);
    }

    [Fact]
    public void Font_size_clamping_and_invalid_theme_fallback_stay_safe()
    {
        var vm = new WorkbenchLayoutViewModel(_layoutPath);
        vm.UiFontSize = 99;
        Assert.Equal(WorkbenchLayoutViewModel.MaxUiFontSize, vm.UiFontSize);
        vm.UiFontSize = 2;
        Assert.Equal(WorkbenchLayoutViewModel.MinUiFontSize, vm.UiFontSize);

        vm.CodeFontSize = 50;
        Assert.Equal(WorkbenchLayoutViewModel.MaxCodeFontSize, vm.CodeFontSize);
        vm.CodeFontSize = 3;
        Assert.Equal(WorkbenchLayoutViewModel.MinCodeFontSize, vm.CodeFontSize);

        vm.LightCodeTheme = "nonexistent-theme";
        Assert.Equal("minimal-light", vm.LightCodeTheme);
        vm.DarkCodeTheme = "nonexistent-theme";
        Assert.Equal("github-dark", vm.DarkCodeTheme);

        vm.IsActualDarkTheme = false;
        Assert.Equal("当前生效", vm.LightPreviewBadgeText);
        Assert.Equal("深色", vm.DarkPreviewBadgeText);

        vm.IsActualDarkTheme = true;
        Assert.Equal("浅色", vm.LightPreviewBadgeText);
        Assert.Equal("当前生效", vm.DarkPreviewBadgeText);
    }

    [Fact]
    public void Themed_syntax_highlighter_switches_palettes_while_preserving_singleton_identity()
    {
        var h1 = ArcSyntaxHighlighting.Highlighter;
        ArcSyntaxHighlighting.ApplyCodeAppearance("minimal-light", "github-dark", true, false, 12);
        var darkGithub = h1.GetThemeColors(HighlightThemeKind.Dark);
        var lightMinimal = h1.GetThemeColors(HighlightThemeKind.Light);

        ArcSyntaxHighlighting.ApplyCodeAppearance("solarized-light", "dracula", false, true, 15);
        var h2 = ArcSyntaxHighlighting.Highlighter;
        var darkDracula = h2.GetThemeColors(HighlightThemeKind.Dark);
        var lightSolarized = h2.GetThemeColors(HighlightThemeKind.Light);

        Assert.Same(h1, h2);
        Assert.NotEqual(darkGithub.Background, darkDracula.Background);
        Assert.NotEqual(lightMinimal.Background, lightSolarized.Background);
        Assert.Equal(CodeThemeCatalog.Dracula.Background, darkDracula.Background);
        Assert.Equal(CodeThemeCatalog.SolarizedLight.Background, lightSolarized.Background);

        var services = ArcSyntaxHighlighting.CreateServices();
        Assert.NotNull(services.CodeBlocks);
        Assert.False(services.CodeBlocks.ShowLineNumbers);

        var previewTokens = ArcSyntaxHighlighting.HighlightForPalette(
            CodePreviewControl.DefaultSampleCode,
            "typescript",
            CodeThemeCatalog.Dracula);
        var distinctColors = previewTokens
            .SelectMany(line => line)
            .Select(t => t.Foreground)
            .Where(c => c != 0)
            .Distinct()
            .ToArray();
        Assert.True(distinctColors.Length >= 3, $"expected syntax colors for Dracula preview, got {distinctColors.Length}");
    }
}
