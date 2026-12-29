using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Json;
using ZCode.Domain.Models;

namespace ZCode.ViewModels.Settings;

/// <summary>Stable action identifiers persisted in <c>avalonia-shortcuts.json</c>.</summary>
public static class ShortcutActionIds
{
    public const string CommandPalette = "command_palette";
    public const string ToggleSidebar = "toggle_sidebar";
    public const string ToggleRightDrawer = "toggle_right_drawer";
    public const string ToggleTerminal = "toggle_terminal";
    public const string OpenSettings = "open_settings";
    public const string NewSession = "new_session";
    public const string ToggleTheme = "toggle_theme";
    public const string OpenWorkspace = "open_workspace";
    public const string SearchTranscript = "search_transcript";
}

/// <summary>
/// Customizable keyboard shortcuts (pure C#, no Avalonia types). Gestures travel as canonical
/// strings (<c>Ctrl+Alt+B</c>); the shell converts Avalonia keys to that form and dispatches back
/// through <see cref="TryResolveAction"/>.
/// <para>
/// Persistence is atomic (<c>tmp → rename</c>) into <c>$ZCODE_HOME/avalonia-shortcuts.json</c>; a
/// missing, truncated or hand-mangled file silently falls back to the defaults.
/// </para>
/// </summary>
public sealed partial class ShortcutsViewModel : ObservableObject
{
    public const string DefaultBindingFileName = "avalonia-shortcuts.json";

    /// <summary>Action id, label, default gesture, in display order.</summary>
    private static readonly (string ActionId, string Label, string Description, string DefaultGesture)[] Definitions =
    [
        (ShortcutActionIds.CommandPalette, "命令面板", "命令面板（搜索命令 / 会话 / 文件）", "Ctrl+K"),
        (ShortcutActionIds.ToggleSidebar, "左侧栏", "显示 / 隐藏左侧栏", "Ctrl+B"),
        (ShortcutActionIds.ToggleRightDrawer, "右侧检查器", "显示 / 隐藏右侧检查器", "Ctrl+Alt+B"),
        (ShortcutActionIds.ToggleTerminal, "底部终端", "显示 / 隐藏底部终端", "Ctrl+J"),
        (ShortcutActionIds.OpenSettings, "打开设置", "打开设置", "Ctrl+,"),
        (ShortcutActionIds.NewSession, "新建会话", "新建会话", "Ctrl+N"),
        (ShortcutActionIds.ToggleTheme, "切换主题", "切换深 / 浅主题", "Ctrl+Shift+L"),
        (ShortcutActionIds.OpenWorkspace, "打开工作区", "打开工作区", "Ctrl+O"),
        (ShortcutActionIds.SearchTranscript, "搜索会话", "在当前会话转录中查找文本", "Ctrl+F"),
    ];

    private readonly string _path;
    private bool _loading;

    public ShortcutsViewModel(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? DefaultShortcutsPath() : path;
        foreach (var definition in Definitions)
        {
            Items.Add(new ShortcutRowViewModel(
                definition.ActionId,
                definition.Label,
                definition.Description,
                definition.DefaultGesture,
                ResetRowInternal));
        }

        _loading = true;
        try
        {
            Load();
        }
        finally
        {
            _loading = false;
            ResetRecordingState();
        }
    }

    /// <summary><c>$ZCODE_HOME/avalonia-shortcuts.json</c> (falls back to <c>~/.zcode</c>).</summary>
    public static string DefaultShortcutsPath()
    {
        var home = Environment.GetEnvironmentVariable("ZCODE_HOME");
        if (string.IsNullOrWhiteSpace(home))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            home = Path.Combine(string.IsNullOrEmpty(profile) ? "." : profile, ".zcode");
        }

        return Path.Combine(home, DefaultBindingFileName);
    }

    public string ShortcutsPath => _path;

    public ObservableCollection<ShortcutRowViewModel> Items { get; } = [];

    /// <summary>Raised whenever any binding changes or resets.</summary>
    public event Action? BindingsChanged;

    /// <summary>Live shortcut badge for the title-bar command center pill.</summary>
    public string CommandPaletteGesture => GetGesture(ShortcutActionIds.CommandPalette);

    /// <summary>Live tooltip for the title-bar command center button.</summary>
    public string CommandPaletteTooltip => $"搜索命令、会话或文件 ({CommandPaletteGesture})";

    [ObservableProperty]
    public partial string? RecordingActionId { get; set; }

    [ObservableProperty]
    public partial bool IsRecording { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "点击快捷键按钮后按下组合键即可修改";

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusText);

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(HasStatus));

    partial void OnIsRecordingChanged(bool value)
    {
        if (!value) Recordify(null);
    }

    /// <summary>Current gesture for an action (custom or default).</summary>
    public string GetGesture(string actionId) =>
        FindRow(actionId)?.DisplayGesture ?? string.Empty;

    /// <summary>True when the action is bound exactly like its default.</summary>
    public bool IsDefault(string actionId) => FindRow(actionId) is { IsCustomized: false };

    /// <summary>Resolve a canonical gesture to the action owning it (null when unbound).</summary>
    public bool TryResolveAction(string? canonicalGesture, out string actionId)
    {
        actionId = string.Empty;
        var canonical = NormalizeGestureString(canonicalGesture);
        if (canonical is null) return false;
        foreach (var row in Items)
        {
            if (string.Equals(row.DisplayGesture, canonical, StringComparison.Ordinal))
            {
                actionId = row.ActionId;
                return true;
            }
        }
        return false;
    }

    [RelayCommand]
    public void StartRecording(ShortcutRowViewModel? row)
    {
        if (row is null) return;
        RecordingActionId = row.ActionId;
        IsRecording = true;
        foreach (var item in Items) item.IsRecording = ReferenceEquals(item, row);
        StatusText = $"请按下「{row.Label}」的新组合键（Esc 取消，Backspace 恢复默认）";
    }

    [RelayCommand]
    public void CancelRecording()
    {
        ResetRecordingState();
        StatusText = "已取消快捷键修改";
    }

    /// <summary>
    /// Bind the just-captured gesture. Rejects bare keys, duplicate bindings (with a clear Chinese
    /// status) and canonicalizes modifier order.
    /// </summary>
    public bool HandleCapturedGesture(string? gesture)
    {
        var actionId = RecordingActionId;
        if (!IsRecording || string.IsNullOrEmpty(actionId))
        {
            return false;
        }

        var row = FindRow(actionId);
        if (row is null) return false;

        var canonical = NormalizeGestureString(gesture);
        if (canonical is null)
        {
            StatusText = $"组合键无效：「{gesture?.Trim()}」不能用作快捷键，请包含 Ctrl/Alt/Meta 修饰键或使用 F1–F12";
            return false;
        }

        if (TrySetGesture(actionId, canonical))
        {
            ResetRecordingState();
            StatusText = $"已将「{row.Label}」设置为 {canonical}";
            return true;
        }

        return false;
    }

    /// <summary>
    /// Assign a canonical gesture to an action. Refuses (and explains) when another action already
    /// owns the same gesture.
    /// </summary>
    public bool TrySetGesture(string actionId, string? gesture)
    {
        var canonical = NormalizeGestureString(gesture);
        if (canonical is null)
        {
            StatusText = $"组合键无效：「{gesture?.Trim()}」不能用作快捷键，请包含 Ctrl/Alt/Meta 修饰键或使用 F1–F12";
            return false;
        }

        var target = FindRow(actionId);
        if (target is null) return false;

        foreach (var row in Items)
        {
            if (ReferenceEquals(row, target)) continue;
            if (string.Equals(row.DisplayGesture, canonical, StringComparison.Ordinal))
            {
                StatusText = $"快捷键 {canonical} 已被「{row.Description}」占用";
                return false;
            }
        }

        target.DisplayGesture = canonical;
        Save();
        NotifyBindingsChanged();
        return true;
    }

    [RelayCommand]
    public void ResetShortcut(ShortcutRowViewModel? row)
    {
        if (row is null) return;
        ResetRowInternal(row);
        StatusText = $"已恢复「{row.Label}」的默认快捷键 {row.DisplayGesture}";
    }

    [RelayCommand]
    public void ResetAll()
    {
        foreach (var row in Items) row.ResetToDefault();
        ResetRecordingState();
        Save();
        NotifyBindingsChanged();
        StatusText = "已恢复全部默认快捷键";
    }

    private void ResetRowInternal(ShortcutRowViewModel row)
    {
        row.ResetToDefault();
        if (IsRecording && string.Equals(RecordingActionId, row.ActionId, StringComparison.Ordinal))
        {
            ResetRecordingState();
        }
        Save();
        NotifyBindingsChanged();
    }

    private void NotifyBindingsChanged()
    {
        OnPropertyChanged(nameof(CommandPaletteGesture));
        OnPropertyChanged(nameof(CommandPaletteTooltip));
        BindingsChanged?.Invoke();
    }

    /// <summary>Reset the currently recording action (Backspace/Delete while recording).</summary>
    public bool ResetRecordingAction()
    {
        var row = FindRow(RecordingActionId);
        if (!IsRecording || row is null) return false;
        ResetRowInternal(row);
        StatusText = $"已恢复「{row.Label}」的默认快捷键 {row.DisplayGesture}";
        return true;
    }

    private void ResetRecordingState()
    {
        Recordify(null);
        RecordingActionId = null;
        IsRecording = false;
    }

    private void Recordify(ShortcutRowViewModel? row)
    {
        foreach (var item in Items) item.IsRecording = ReferenceEquals(item, row);
    }

    private ShortcutRowViewModel? FindRow(string? actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId)) return null;
        foreach (var row in Items)
        {
            if (string.Equals(row.ActionId, actionId, StringComparison.Ordinal)) return row;
        }
        return null;
    }

    // ── Canonicalization ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Canonical modifier order <c>Ctrl+Alt+Shift+Meta+&lt;Key&gt;</c>. Requires at least one of
    /// Ctrl/Alt/Meta, or an F-key, so a bare letter can never be stolen from text input.
    /// </summary>
    public static string? NormalizeGesture(bool ctrl, bool shift, bool alt, bool meta, string keyToken)
    {
        var key = NormalizeKeyToken(keyToken);
        if (key is null) return null;
        if (!ctrl && !alt && !meta && !IsFunctionKey(key)) return null;

        var parts = new List<string>(5);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        if (meta) parts.Add("Meta");
        parts.Add(key);
        return string.Join('+', parts);
    }

    /// <summary>Normalize a user/RPC supplied gesture string (<c>ctrl + shift + l</c> → <c>Ctrl+Shift+L</c>).</summary>
    public static string? NormalizeGestureString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var trimmed = raw.Trim();
        // Preserve a literal trailing '+' key token (e.g. "Ctrl++" or "Ctrl+Shift++").
        bool trailingPlus = trimmed.EndsWith("++", StringComparison.Ordinal);
        var toSplit = trailingPlus ? trimmed[..^1] : trimmed;

        bool ctrl = false, shift = false, alt = false, meta = false;
        string? key = null;
        foreach (var rawPart in toSplit.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var part = rawPart.Trim();
            if (part.Length == 0) continue;
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control" or "ctl":
                    ctrl = true;
                    continue;
                case "shift":
                    shift = true;
                    continue;
                case "alt" or "option" or "opt":
                    alt = true;
                    continue;
                case "meta" or "win" or "cmd" or "command" or "super":
                    meta = true;
                    continue;
            }

            // Anything else is the key token; the last one wins ("Ctrl+Shift+K" style chains).
            key = part;
        }

        if (trailingPlus) key = "+";
        return key is null ? null : NormalizeGesture(ctrl, shift, alt, meta, key);
    }

    /// <summary>Canonical display token for a physical key name (letters upper-cased).</summary>
    public static string? NormalizeKeyToken(string? keyToken)
    {
        if (string.IsNullOrWhiteSpace(keyToken)) return null;
        var key = keyToken.Trim();
        if (key.Length == 1 && char.IsAsciiLetter(key[0])) return key.ToUpperInvariant();
        if (key.Length == 1 && char.IsAsciiDigit(key[0])) return key;
        if (key.Length == 1 && key[0] is ',' or '.' or '/' or ';' or '\'' or '[' or ']' or '\\' or '-' or '=' or '`')
            return key;

        return key.ToLowerInvariant() switch
        {
            "space" or "spacebar" => "Space",
            "enter" or "return" => "Enter",
            "tab" => "Tab",
            "escape" or "esc" => "Escape",
            "backspace" or "back" => "Backspace",
            "delete" or "del" => "Delete",
            "insert" => "Insert",
            "home" => "Home",
            "end" => "End",
            "pageup" or "prior" => "PageUp",
            "pagedown" or "next" => "PageDown",
            "up" or "arrowup" => "Up",
            "down" or "arrowdown" => "Down",
            "left" or "arrowleft" => "Left",
            "right" or "arrowright" => "Right",
            "comma" or "oemcomma" => ",",
            "period" or "oemperiod" => ".",
            "oemquestion" or "slash" => "/",
            "oemminus" or "subtract" => "-",
            "oemplus" or "add" => "=",
            "oemsemicolon" or "semicolon" => ";",
            "oemtilde" or "backquote" or "grave" => "`",
            "oemopenbrackets" or "bracketleft" => "[",
            "oemclosebrackets" or "bracketright" => "]",
            "oempipe" or "oembackslash" or "backslash" => "\\",
            "oemquotes" or "quote" => "'",
            "d0" or "numpad0" => "0",
            "d1" or "numpad1" => "1",
            "d2" or "numpad2" => "2",
            "d3" or "numpad3" => "3",
            "d4" or "numpad4" => "4",
            "d5" or "numpad5" => "5",
            "d6" or "numpad6" => "6",
            "d7" or "numpad7" => "7",
            "d8" or "numpad8" => "8",
            "d9" or "numpad9" => "9",
            "minus" => "-",
            "plus" => "+",
            _ when IsFunctionKey(key) => key.ToUpperInvariant(),
            _ when key.Length <= 12 && key.All(char.IsAsciiLetterOrDigit) => char.ToUpperInvariant(key[0]) + key[1..],
            _ => key,
        };
    }

    private static bool IsFunctionKey(string key)
    {
        if (key.Length is < 2 or > 3) return false;
        if (key[0] is not ('F' or 'f') || !key[1..].All(char.IsAsciiDigit)) return false;
        return int.Parse(key[1..]) is >= 1 and <= 12;
    }

    // ── Persistence ───────────────────────────────────────────────────────────────────────────

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            var json = File.ReadAllText(_path);
            var doc = ZCodeJson.Deserialize<ShortcutConfigDocument>(json);
            if (doc?.Bindings is null) return;
            var usedGestures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (actionId, gesture) in doc.Bindings)
            {
                var row = FindRow(actionId);
                var canonical = NormalizeGestureString(gesture);
                if (row is null || canonical is null) continue;
                if (!usedGestures.Add(canonical)) continue;
                row.DisplayGesture = canonical;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Corrupt or unreadable file: keep the defaults rather than failing the settings window.
        }
    }

    private void Save()
    {
        if (_loading) return;
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in Items)
        {
            if (row.IsCustomized) bindings[row.ActionId] = row.DisplayGesture;
        }

        string? temp = null;
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, ZCodeJson.Serialize(new ShortcutConfigDocument { Bindings = bindings }));
            File.Move(temp, _path, overwrite: true);
            temp = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Shortcut persistence is best effort; never break the settings window on a read-only profile.
            if (temp is not null)
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }
}

/// <summary>One shortcut row: action label, canonical gesture and default fallback.</summary>
public sealed partial class ShortcutRowViewModel : ObservableObject
{
    private readonly Action<ShortcutRowViewModel> _resetCallback;

    public ShortcutRowViewModel(string actionId, string label, string description, string defaultGesture,
        Action<ShortcutRowViewModel> resetCallback)
    {
        ActionId = actionId;
        Label = label;
        Description = description;
        DefaultGesture = defaultGesture;
        DisplayGesture = defaultGesture;
        _resetCallback = resetCallback;
    }

    public string ActionId { get; }

    public string Label { get; }

    public string Description { get; }

    public string DefaultGesture { get; }

    [ObservableProperty]
    public partial string DisplayGesture { get; set; }

    [ObservableProperty]
    public partial bool IsRecording { get; set; }

    public bool IsCustomized => !string.Equals(DisplayGesture, DefaultGesture, StringComparison.Ordinal);

    public string KeycapLabel => IsRecording ? "按下快捷键…" : DisplayGesture;

    public void ResetToDefault() => DisplayGesture = DefaultGesture;

    [RelayCommand]
    private void Reset() => _resetCallback(this);

    partial void OnDisplayGestureChanged(string value)
    {
        OnPropertyChanged(nameof(IsCustomized));
        OnPropertyChanged(nameof(KeycapLabel));
    }

    partial void OnIsRecordingChanged(bool value) => OnPropertyChanged(nameof(KeycapLabel));
}
