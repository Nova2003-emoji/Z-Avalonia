using System.ComponentModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Json;
using ZCode.Domain.Localization;
using ZCode.Domain.Models;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// Single owner for the M7.0 workbench layout: theme mode, sidebar, right drawer, bottom terminal
/// dock and status bar. The shell binds to these properties so every surface can be toggled without
/// duplicating visibility state in <see cref="MainViewModel"/>.
/// <para>
/// Persistence is atomic (<c>write temp → rename</c>) and AOT-safe: the DTO is registered in
/// <see cref="ZCodeJsonContext"/>, and a missing/corrupt file falls back to the defaults below.
/// </para>
/// </summary>
public sealed partial class WorkbenchLayoutViewModel : ObservableObject
{
    public const double MinSidebarWidth = 200;
    public const double MaxSidebarWidth = 480;
    public const double DefaultSidebarWidth = 264;
    public const double MinRightDrawerWidth = 280;
    public const double MaxRightDrawerWidth = 960;
    public const double DefaultRightDrawerWidth = 420;
    public const double MinTerminalHeight = 120;
    public const double MaxTerminalHeight = 600;
    public const double DefaultTerminalHeight = 220;
    public const double MinUiFontSize = 11;
    public const double MaxUiFontSize = 20;
    public const double DefaultUiFontSize = 14;
    public const double MinCodeFontSize = 10;
    public const double MaxCodeFontSize = 20;
    public const double DefaultCodeFontSize = 12;
    public const string DefaultLightCodeTheme = "minimal-light";
    public const string DefaultDarkCodeTheme = "github-dark";

    public static readonly string[] AllowedLightCodeThemes =
    [
        "minimal-light",
        "github-light",
        "one-light",
        "catppuccin-latte",
        "solarized-light",
    ];

    public static readonly string[] AllowedDarkCodeThemes =
    [
        "github-dark",
        "one-dark",
        "catppuccin-mocha",
        "dracula",
        "tokyo-night",
    ];

    private readonly string _path;
    private bool _loading;
    private bool _interactiveResizing;

    // Persisted state lives in the auto-property backing fields (C# 14 `field` keyword);
    // `_pinnedTaskIds` stays standalone because it is a mutable collection, not a scalar.
    private HashSet<string> _pinnedTaskIds = new(StringComparer.Ordinal);

    public event Action? PinnedTasksChanged;

    public WorkbenchLayoutViewModel(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? DefaultLayoutPath() : path;
        // Plain auto-properties (C# 14 `field`) start at their CLR defaults; seed the layout defaults
        // here. `_loading` suppresses persistence and per-property notifications, exactly like the
        // load path below, so only the final `Save()` touches the disk.
        _loading = true;
        try
        {
            ThemeMode = "system";
            RightDrawerOpen = true;
            SidebarVisible = true;
            SidebarWidth = DefaultSidebarWidth;
            SidebarMode = "project";
            RightDrawerTab = "home";
            RightDrawerWidth = DefaultRightDrawerWidth;
            TerminalHeight = DefaultTerminalHeight;
            StatusBarVisible = true;
            StatusBarStyle = "default";
            UiFontSize = DefaultUiFontSize;
            LightCodeTheme = DefaultLightCodeTheme;
            DarkCodeTheme = DefaultDarkCodeTheme;
            CodeShowLineNumbers = true;
            CodeWordWrap = false;
            CodeFontSize = DefaultCodeFontSize;
        }
        finally
        {
            _loading = false;
        }

        Load();
    }

    /// <summary><c>$ZCODE_HOME/avalonia-layout.json</c> (falls back to <c>~/.zcode</c>).</summary>
    public static string DefaultLayoutPath()
    {
        var home = Environment.GetEnvironmentVariable("ZCODE_HOME");
        if (string.IsNullOrWhiteSpace(home))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            home = Path.Combine(string.IsNullOrEmpty(profile) ? "." : profile, ".zcode");
        }

        return Path.Combine(home, "avalonia-layout.json");
    }

    public string LayoutPath => _path;

    /// <summary>Fired after the theme mode changed (so the Avalonia layer can update the app theme).</summary>
    public event Action<string>? ThemeModeChanged;

    /// <summary>Fired after the UI language preference changed.</summary>
    public event Action<string>? UiLanguageChanged;

    /// <summary>Fired after any typography or code appearance property changed.</summary>
    public event Action? AppearanceChanged;

    /// <summary>Actual resolved theme darkness reported by the Avalonia host (handles system theme).</summary>
    public bool IsActualDarkTheme
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            OnPropertyChanged(nameof(IsActualDarkTheme));
            OnPropertyChanged(nameof(IsLightPreviewActive));
            OnPropertyChanged(nameof(IsDarkPreviewActive));
            OnPropertyChanged(nameof(LightPreviewBadgeText));
            OnPropertyChanged(nameof(DarkPreviewBadgeText));
        }
    }

    public bool IsLightPreviewActive => !IsActualDarkTheme;
    public bool IsDarkPreviewActive => IsActualDarkTheme;
    public string LightPreviewBadgeText => IsActualDarkTheme ? "浅色" : "当前生效";
    public string DarkPreviewBadgeText => IsActualDarkTheme ? "当前生效" : "深色";

    public double UiFontSize
    {
        get => field;
        set
        {
            var next = Math.Round(Clamp(value, MinUiFontSize, MaxUiFontSize, DefaultUiFontSize));
            if (Math.Abs(field - next) < 0.01) return;
            field = next;
            NotifyFieldChanged(nameof(UiFontSize));
            OnPropertyChanged(nameof(UiFontSizeText));
            AppearanceChanged?.Invoke();
        }
    }

    public string UiFontSizeText
    {
        get => ((int)Math.Round(UiFontSize)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        set
        {
            if (double.TryParse(value?.Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                UiFontSize = parsed;
            }
            OnPropertyChanged(nameof(UiFontSizeText));
        }
    }

    public string LightCodeTheme
    {
        get => field ?? DefaultLightCodeTheme;
        set
        {
            var normalized = Normalize(value, AllowedLightCodeThemes);
            if (field == normalized) return;
            field = normalized;
            NotifyFieldChanged(nameof(LightCodeTheme));
            OnPropertyChanged(nameof(LightCodeThemeLabel));
            AppearanceChanged?.Invoke();
        }
    }

    public string LightCodeThemeLabel => LightCodeTheme switch
    {
        "github-light" => "GitHub Light",
        "one-light" => "One Light",
        "catppuccin-latte" => "Catppuccin Latte",
        "solarized-light" => "Solarized Light",
        _ => "Minimal Light",
    };

    public string DarkCodeTheme
    {
        get => field ?? DefaultDarkCodeTheme;
        set
        {
            var normalized = Normalize(value, AllowedDarkCodeThemes);
            if (field == normalized) return;
            field = normalized;
            NotifyFieldChanged(nameof(DarkCodeTheme));
            OnPropertyChanged(nameof(DarkCodeThemeLabel));
            AppearanceChanged?.Invoke();
        }
    }

    public string DarkCodeThemeLabel => DarkCodeTheme switch
    {
        "one-dark" => "One Dark Pro",
        "catppuccin-mocha" => "Catppuccin Mocha",
        "dracula" => "Dracula",
        "tokyo-night" => "Tokyo Night",
        _ => "GitHub Dark",
    };

    public bool CodeShowLineNumbers
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            NotifyFieldChanged(nameof(CodeShowLineNumbers));
            AppearanceChanged?.Invoke();
        }
    }

    public bool CodeWordWrap
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            NotifyFieldChanged(nameof(CodeWordWrap));
            AppearanceChanged?.Invoke();
        }
    }

    public double CodeFontSize
    {
        get => field;
        set
        {
            var next = Math.Round(Clamp(value, MinCodeFontSize, MaxCodeFontSize, DefaultCodeFontSize));
            if (Math.Abs(field - next) < 0.01) return;
            field = next;
            NotifyFieldChanged(nameof(CodeFontSize));
            OnPropertyChanged(nameof(CodeFontSizeText));
            AppearanceChanged?.Invoke();
        }
    }

    public string CodeFontSizeText
    {
        get => ((int)Math.Round(CodeFontSize)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        set
        {
            if (double.TryParse(value?.Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                CodeFontSize = parsed;
            }
            OnPropertyChanged(nameof(CodeFontSizeText));
        }
    }

    [RelayCommand]
    private void IncrementUiFontSize() => UiFontSize += 1;

    [RelayCommand]
    private void DecrementUiFontSize() => UiFontSize -= 1;

    [RelayCommand]
    private void IncrementCodeFontSize() => CodeFontSize += 1;

    [RelayCommand]
    private void DecrementCodeFontSize() => CodeFontSize -= 1;

    public string ThemeMode
    {
        // `field` defaults to null until the constructor sets it; "system" is the layout default.
        get => field ?? "system";
        set
        {
            var normalized = Normalize(value, "system", "light", "dark");
            if (field == normalized) return;
            field = normalized;
            OnPropertyChanged(nameof(ThemeMode));
            // Snapshot-before-notify: object initializers write the theme before the remaining layout
            // values, and listeners may read (or re-save) the layout during the notification.
            Save();
            OnPropertyChanged(nameof(ThemeModeLabel));
            OnPropertyChanged(nameof(IsSystemTheme));
            OnPropertyChanged(nameof(IsLightTheme));
            OnPropertyChanged(nameof(IsDarkTheme));
            ThemeModeChanged?.Invoke(normalized);
        }
    }

    public string ThemeModeLabel => ThemeMode switch
    {
        "light" => AppStrings.Pick("浅色", "Light"),
        "dark" => AppStrings.Pick("深色", "Dark"),
        _ => AppStrings.Pick("跟随系统", "System"),
    };

    public bool IsSystemTheme => ThemeMode == "system";
    public bool IsLightTheme => ThemeMode == "light";
    public bool IsDarkTheme => ThemeMode == "dark";

    /// <summary>UI display language: <c>zh-CN</c> | <c>en-US</c> | <c>system</c>.</summary>
    public string UiLanguage
    {
        get => field ?? AppStrings.ZhCn;
        set
        {
            var normalized = AppStrings.NormalizeMode(value);
            if (field == normalized) return;
            field = normalized;
            OnPropertyChanged(nameof(UiLanguage));
            OnPropertyChanged(nameof(UiLanguageLabel));
            OnPropertyChanged(nameof(IsZhCnLanguage));
            OnPropertyChanged(nameof(IsEnUsLanguage));
            OnPropertyChanged(nameof(IsSystemLanguage));
            if (!_loading)
            {
                Save();
                AppStrings.SetMode(normalized);
                OnPropertyChanged(nameof(ThemeModeLabel));
                OnPropertyChanged(nameof(SidebarModeLabel));
                OnPropertyChanged(nameof(StatusBarStyleLabel));
                UiLanguageChanged?.Invoke(normalized);
            }
        }
    }

    public string UiLanguageLabel => UiLanguage switch
    {
        AppStrings.EnUs => "English",
        AppStrings.System => AppStrings.Pick("跟随系统", "System"),
        _ => "简体中文",
    };

    public bool IsZhCnLanguage => UiLanguage == AppStrings.ZhCn;
    public bool IsEnUsLanguage => UiLanguage == AppStrings.EnUs;
    public bool IsSystemLanguage => UiLanguage == AppStrings.System;

    public bool SidebarVisible
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            NotifyFieldChanged(nameof(SidebarVisible));
            OnPropertyChanged(nameof(SidebarAnimatedWidth));
            OnPropertyChanged(nameof(SidebarOpacity));
        }
    }

    public double SidebarAnimatedWidth => SidebarVisible ? SidebarWidth : 0.0;

    public double SidebarOpacity => SidebarVisible ? 1.0 : 0.0;

    /// <summary>Sidebar width in DIP, clamped to 240–480.</summary>
    public double SidebarWidth
    {
        get => field;
        set
        {
            var next = Clamp(value, MinSidebarWidth, MaxSidebarWidth, DefaultSidebarWidth);
            if (field == next) return;
            field = next;
            NotifyFieldChanged(nameof(SidebarWidth));
            OnPropertyChanged(nameof(SidebarAnimatedWidth));
        }
    }

    /// <summary><c>project</c> | <c>pinned</c> | <c>timeline</c> | <c>unread</c>.</summary>
    public string SidebarMode
    {
        get => field;
        set
        {
            var normalized = Normalize(value, "project", "pinned", "timeline", "unread");
            if (field == normalized) return;
            field = normalized;
            NotifyFieldChanged(nameof(SidebarMode));
            OnPropertyChanged(nameof(SidebarModeLabel));
            OnPropertyChanged(nameof(IsProjectSidebar));
            OnPropertyChanged(nameof(IsPinnedSidebar));
            OnPropertyChanged(nameof(IsTimelineSidebar));
            OnPropertyChanged(nameof(IsUnreadSidebar));
            OnPropertyChanged(nameof(IsNonProjectSidebar));
        }
    }

    public string SidebarModeLabel => SidebarMode switch
    {
        "pinned" => AppStrings.Pick("固定", "Pinned"),
        "timeline" => AppStrings.Pick("时间线", "Timeline"),
        "unread" => AppStrings.Pick("未读", "Unread"),
        _ => AppStrings.Pick("项目", "Projects"),
    };

    [RelayCommand]
    private void CycleSidebarMode()
    {
        SidebarMode = SidebarMode switch
        {
            "project" => "pinned",
            "pinned" => "timeline",
            "timeline" => "unread",
            _ => "project",
        };
    }

    public bool IsProjectSidebar => SidebarMode == "project";
    public bool IsPinnedSidebar => SidebarMode == "pinned";
    public bool IsTimelineSidebar => SidebarMode == "timeline";
    public bool IsUnreadSidebar => SidebarMode == "unread";
    public bool IsNonProjectSidebar => !IsProjectSidebar;

    public bool RightDrawerOpen
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            NotifyFieldChanged(nameof(RightDrawerOpen));
            OnPropertyChanged(nameof(RightDrawerAnimatedWidth));
            OnPropertyChanged(nameof(RightDrawerOpacity));
        }
    }

    public double RightDrawerAnimatedWidth => RightDrawerOpen ? RightDrawerWidth : 0.0;

    public double RightDrawerOpacity => RightDrawerOpen ? 1.0 : 0.0;

    /// <summary><c>home</c> | <c>files</c> | <c>git</c> | <c>plans</c> | <c>background</c> | <c>workflows</c> | <c>tool</c> | <c>webpreview</c>.</summary>
    public string RightDrawerTab
    {
        get => field;
        set
        {
            var normalized = Normalize(value, "home", "git", "files", "plans", "background", "workflows", "tool", "webpreview");
            if (field == normalized) return;
            field = normalized;
            NotifyFieldChanged(nameof(RightDrawerTab));
            OnPropertyChanged(nameof(IsHomeTab));
            OnPropertyChanged(nameof(IsFilesTab));
            OnPropertyChanged(nameof(IsGitTab));
            OnPropertyChanged(nameof(IsPlansTab));
            OnPropertyChanged(nameof(IsBackgroundTab));
            OnPropertyChanged(nameof(IsWorkflowsTab));
            OnPropertyChanged(nameof(IsToolTab));
            OnPropertyChanged(nameof(IsWebPreviewTab));
        }
    }

    public bool IsHomeTab => RightDrawerTab == "home";
    public bool IsFilesTab => RightDrawerTab == "files";
    public bool IsGitTab => RightDrawerTab == "git";
    public bool IsPlansTab => RightDrawerTab == "plans";
    public bool IsBackgroundTab => RightDrawerTab == "background";
    public bool IsWorkflowsTab => RightDrawerTab == "workflows";
    public bool IsToolTab => RightDrawerTab == "tool";
    public bool IsWebPreviewTab => RightDrawerTab == "webpreview";

    public double RightDrawerWidth
    {
        get => field;
        set
        {
            var next = Clamp(value, MinRightDrawerWidth, MaxRightDrawerWidth, DefaultRightDrawerWidth);
            if (field == next) return;
            field = next;
            NotifyFieldChanged(nameof(RightDrawerWidth));
            OnPropertyChanged(nameof(RightDrawerAnimatedWidth));
        }
    }

    public bool TerminalVisible
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            NotifyFieldChanged(nameof(TerminalVisible));
            OnPropertyChanged(nameof(TerminalAnimatedHeight));
            OnPropertyChanged(nameof(TerminalOpacity));
        }
    }

    public double TerminalAnimatedHeight => TerminalVisible ? TerminalHeight : 0.0;

    public double TerminalOpacity => TerminalVisible ? 1.0 : 0.0;

    public double TerminalHeight
    {
        get => field;
        set
        {
            var next = Clamp(value, MinTerminalHeight, MaxTerminalHeight, DefaultTerminalHeight);
            if (field == next) return;
            field = next;
            NotifyFieldChanged(nameof(TerminalHeight));
            OnPropertyChanged(nameof(TerminalAnimatedHeight));
        }
    }

    public bool StatusBarVisible
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            NotifyFieldChanged(nameof(StatusBarVisible));
        }
    }

    /// <summary><c>default</c> | <c>pill</c> | <c>compact</c>.</summary>
    public string StatusBarStyle
    {
        get => field;
        set
        {
            var normalized = Normalize(value, "default", "pill", "compact");
            if (field == normalized) return;
            field = normalized;
            NotifyFieldChanged(nameof(StatusBarStyle));
            OnPropertyChanged(nameof(IsDefaultStatusBar));
            OnPropertyChanged(nameof(IsPillStatusBar));
            OnPropertyChanged(nameof(IsCompactStatusBar));
            OnPropertyChanged(nameof(StatusBarStyleLabel));
        }
    }

    public bool IsDefaultStatusBar => StatusBarStyle == "default";
    public bool IsPillStatusBar => StatusBarStyle == "pill";
    public bool IsCompactStatusBar => StatusBarStyle == "compact";

    public string StatusBarStyleLabel => StatusBarStyle switch
    {
        "pill" => AppStrings.Pick("胶囊", "Pill"),
        "compact" => AppStrings.Pick("紧凑", "Compact"),
        _ => AppStrings.Pick("默认", "Default"),
    };

    [RelayCommand]
    private void CycleStatusBarStyle() => StatusBarStyle = StatusBarStyle switch
    {
        "default" => "pill",
        "pill" => "compact",
        _ => "default",
    };

    [RelayCommand]
    private void ToggleSidebar() => SidebarVisible = !SidebarVisible;

    [RelayCommand]
    private void ToggleRightDrawer() => RightDrawerOpen = !RightDrawerOpen;

    [RelayCommand]
    private void ToggleTerminal() => TerminalVisible = !TerminalVisible;

    [RelayCommand]
    private void ToggleStatusBar() => StatusBarVisible = !StatusBarVisible;

    /// <summary>Title-bar one-click cycle: system → light → dark → system.</summary>
    [RelayCommand]
    private void CycleTheme() => ThemeMode = ThemeMode switch
    {
        "system" => "light",
        "light" => "dark",
        _ => "system",
    };

    [RelayCommand]
    private void SetThemeMode(string? mode) => ThemeMode = mode ?? "system";

    [RelayCommand]
    private void SetUiLanguage(string? language) => UiLanguage = language ?? AppStrings.ZhCn;

    [RelayCommand]
    private void SetSidebarMode(string? mode) => SidebarMode = mode ?? "project";

    [RelayCommand]
    private void SetRightDrawerTab(string? tab)
    {
        RightDrawerTab = tab ?? "home";
        RightDrawerOpen = true;
    }

    [RelayCommand]
    private void SetStatusBarStyle(string? style) => StatusBarStyle = style ?? "default";

    [RelayCommand]
    private void ResetLayout()
    {
        _loading = true;
        try
        {
            ThemeMode = "system";
            UiLanguage = AppStrings.ZhCn;
            SidebarVisible = true;
            SidebarWidth = DefaultSidebarWidth;
            SidebarMode = "project";
            RightDrawerOpen = true;
            RightDrawerTab = "git";
            RightDrawerWidth = DefaultRightDrawerWidth;
            TerminalVisible = false;
            TerminalHeight = DefaultTerminalHeight;
            StatusBarVisible = true;
            StatusBarStyle = "default";
            UiFontSize = DefaultUiFontSize;
            LightCodeTheme = DefaultLightCodeTheme;
            DarkCodeTheme = DefaultDarkCodeTheme;
            CodeShowLineNumbers = true;
            CodeWordWrap = false;
            CodeFontSize = DefaultCodeFontSize;
        }
        finally
        {
            _loading = false;
        }

        Save();
        AppearanceChanged?.Invoke();
    }

    /// <summary>Force a write (used by tests and app shutdown).</summary>
    /// <summary>Suppress per-pixel disk writes while a splitter drag is active.</summary>
    public void BeginInteractiveResize() => _interactiveResizing = true;

    /// <summary>End splitter drag and persist the final layout once.</summary>
    public void EndInteractiveResize()
    {
        if (!_interactiveResizing) return;
        _interactiveResizing = false;
        Save();
    }

    public void SaveNow() => Save();

    public WorkbenchLayoutState Snapshot() => new()
    {
        ThemeMode = ThemeMode,
        UiLanguage = UiLanguage,
        SidebarVisible = SidebarVisible,
        SidebarWidth = SidebarWidth,
        SidebarMode = SidebarMode,
        RightDrawerOpen = RightDrawerOpen,
        RightDrawerTab = RightDrawerTab,
        RightDrawerWidth = RightDrawerWidth,
        TerminalVisible = TerminalVisible,
        TerminalHeight = TerminalHeight,
        StatusBarVisible = StatusBarVisible,
        StatusBarStyle = StatusBarStyle,
        UiFontSize = UiFontSize,
        LightCodeTheme = LightCodeTheme,
        DarkCodeTheme = DarkCodeTheme,
        CodeShowLineNumbers = CodeShowLineNumbers,
        CodeWordWrap = CodeWordWrap,
        CodeFontSize = CodeFontSize,
        PinnedTaskIds = _pinnedTaskIds.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
    };

    public IReadOnlyCollection<string> PinnedTaskIds => _pinnedTaskIds;

    public bool IsTaskPinned(string? taskId) =>
        !string.IsNullOrWhiteSpace(taskId) && _pinnedTaskIds.Contains(taskId);

    public void SetTaskPinned(string taskId, bool pinned)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        var changed = pinned ? _pinnedTaskIds.Add(taskId) : _pinnedTaskIds.Remove(taskId);
        if (!changed) return;
        OnPropertyChanged(nameof(PinnedTaskIds));
        Save();
        PinnedTasksChanged?.Invoke();
    }

    public bool ToggleTaskPinned(string taskId)
    {
        var next = !IsTaskPinned(taskId);
        SetTaskPinned(taskId, next);
        return next;
    }

    /// <summary>
    /// Notifies that the C# 14 <c>field</c> backing field of <paramref name="propertyName"/> changed,
    /// then persists the layout. Callers assign <c>field</c> themselves and only invoke this when the
    /// value actually changed (mirrors <c>ObservableObject.SetProperty</c> semantics).
    /// </summary>
    private void NotifyFieldChanged(string propertyName)
    {
        OnPropertyChanged(propertyName);
        Save();
    }

    private static string Normalize(string? value, params string[] allowed) =>
        value is not null && Array.IndexOf(allowed, value) >= 0 ? value : allowed[0];

    private static double Clamp(double value, double min, double max, double fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
        return Math.Clamp(value, min, max);
    }

    private void Load()
    {
        WorkbenchLayoutState? state = null;
        try
        {
            if (File.Exists(_path))
            {
                state = ZCodeJson.Deserialize<WorkbenchLayoutState>(File.ReadAllText(_path));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A truncated or hand-edited layout is not fatal: use the defaults and let the next
            // save overwrite the damaged file.
            state = null;
        }

        state ??= new WorkbenchLayoutState();

        _loading = true;
        try
        {
            ThemeMode = Normalize(state.ThemeMode, "system", "light", "dark");
            UiLanguage = AppStrings.NormalizeMode(state.UiLanguage);
            SidebarVisible = state.SidebarVisible;
            SidebarWidth = Clamp(state.SidebarWidth, MinSidebarWidth, MaxSidebarWidth, DefaultSidebarWidth);
            SidebarMode = Normalize(state.SidebarMode, "project", "pinned", "timeline", "unread");
            RightDrawerOpen = state.RightDrawerOpen;
            RightDrawerTab = Normalize(state.RightDrawerTab, "home", "git", "files", "plans", "background", "workflows", "tool", "webpreview");
            RightDrawerWidth = Clamp(state.RightDrawerWidth, MinRightDrawerWidth, MaxRightDrawerWidth,
                DefaultRightDrawerWidth);
            TerminalVisible = state.TerminalVisible;
            TerminalHeight = Clamp(state.TerminalHeight, MinTerminalHeight, MaxTerminalHeight,
                DefaultTerminalHeight);
            StatusBarVisible = state.StatusBarVisible;
            StatusBarStyle = Normalize(state.StatusBarStyle, "default", "pill", "compact");
            UiFontSize = Math.Round(Clamp(state.UiFontSize, MinUiFontSize, MaxUiFontSize, DefaultUiFontSize));
            LightCodeTheme = Normalize(state.LightCodeTheme, AllowedLightCodeThemes);
            DarkCodeTheme = Normalize(state.DarkCodeTheme, AllowedDarkCodeThemes);
            CodeShowLineNumbers = state.CodeShowLineNumbers;
            CodeWordWrap = state.CodeWordWrap;
            CodeFontSize = Math.Round(Clamp(state.CodeFontSize, MinCodeFontSize, MaxCodeFontSize, DefaultCodeFontSize));
            _pinnedTaskIds = new HashSet<string>(
                (state.PinnedTaskIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.Ordinal);
        }
        finally
        {
            _loading = false;
        }
    }

    private void Save()
    {
        if (_loading || _interactiveResizing) return;
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, ZCodeJson.Serialize(Snapshot()));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Layout persistence is best effort; never let a read-only profile break the shell.
        }
    }
}
