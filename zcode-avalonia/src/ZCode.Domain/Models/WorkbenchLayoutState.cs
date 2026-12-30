using System.Text.Json.Serialization;

namespace ZCode.Domain.Models;

/// <summary>
/// Persisted workbench layout (M7.0). Stored as <c>$ZCODE_HOME/avalonia-layout.json</c>; the view
/// model owns validation so a hand-edited or truncated file falls back to these defaults.
/// <para>
/// Registered in <c>ZCodeJsonContext</c>; no runtime reflection is involved in persistence.
/// </para>
/// </summary>
public sealed record WorkbenchLayoutState
{
    /// <summary><c>system</c> | <c>light</c> | <c>dark</c>.</summary>
    [JsonPropertyName("themeMode")] public string ThemeMode { get; init; } = "system";

    /// <summary>UI display language: <c>zh-CN</c> | <c>en-US</c> | <c>system</c>.</summary>
    [JsonPropertyName("uiLanguage")] public string UiLanguage { get; init; } = "zh-CN";

    [JsonPropertyName("sidebarVisible")] public bool SidebarVisible { get; init; } = true;

    /// <summary>Sidebar width in DIP (240–480, default 264).</summary>
    [JsonPropertyName("sidebarWidth")] public double SidebarWidth { get; init; } = 264;

    /// <summary><c>project</c> | <c>pinned</c> | <c>timeline</c> | <c>unread</c>.</summary>
    [JsonPropertyName("sidebarMode")] public string SidebarMode { get; init; } = "project";

    [JsonPropertyName("rightDrawerOpen")] public bool RightDrawerOpen { get; init; } = true;

    /// <summary><c>files</c> | <c>git</c> | <c>plans</c> | <c>background</c> | <c>workflows</c>.</summary>
    [JsonPropertyName("rightDrawerTab")] public string RightDrawerTab { get; init; } = "home";

    [JsonPropertyName("rightDrawerWidth")] public double RightDrawerWidth { get; init; } = 420;

    [JsonPropertyName("terminalVisible")] public bool TerminalVisible { get; init; }

    [JsonPropertyName("terminalHeight")] public double TerminalHeight { get; init; } = 220;

    [JsonPropertyName("statusBarVisible")] public bool StatusBarVisible { get; init; } = true;

    /// <summary><c>default</c> | <c>pill</c> | <c>compact</c>.</summary>
    [JsonPropertyName("statusBarStyle")] public string StatusBarStyle { get; init; } = "default";

    /// <summary>Application UI font size in px (11–20, default 14).</summary>
    [JsonPropertyName("uiFontSize")] public double UiFontSize { get; init; } = 14;

    /// <summary>Code highlight theme id used in light UI mode.</summary>
    [JsonPropertyName("lightCodeTheme")] public string LightCodeTheme { get; init; } = "minimal-light";

    /// <summary>Code highlight theme id used in dark UI mode.</summary>
    [JsonPropertyName("darkCodeTheme")] public string DarkCodeTheme { get; init; } = "github-dark";

    /// <summary>Show line numbers in code blocks and diff views.</summary>
    [JsonPropertyName("codeShowLineNumbers")] public bool CodeShowLineNumbers { get; init; } = true;

    /// <summary>Soft-wrap long lines in code blocks, file previews, and diff views.</summary>
    [JsonPropertyName("codeWordWrap")] public bool CodeWordWrap { get; init; }

    /// <summary>Default font size in px for code blocks, file previews, and diffs (10–20, default 12).</summary>
    [JsonPropertyName("codeFontSize")] public double CodeFontSize { get; init; } = 12;

    /// <summary>Client-persisted pinned task ids (survives restart).</summary>
    [JsonPropertyName("pinnedTaskIds")] public string[] PinnedTaskIds { get; init; } = [];
}
