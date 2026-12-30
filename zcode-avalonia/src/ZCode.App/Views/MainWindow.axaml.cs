using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ZCode.App.Composition;
using ZCode.App.Platform;
using ZCode.Domain.Rpc;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;

namespace ZCode.App.Views;

/// <summary>
/// Shell window. M7.1 owns the single-line title bar, resizable five-tab inspector, the Ctrl+K
/// command overlay, the in-window session menu and the full keyboard map. Pure state actions stay
/// in <see cref="MainViewModel"/>; this class only schedules dialogs, storage pickers and clipboard.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = null!;
    // Only the perf bench harness reads the composition after startup; drop the field entirely
    // from production builds so it cannot trip an unused-field analyzer.
#if ZCODE_DEV_HARNESS
    private readonly AppComposition? _composition;
#endif
    private bool _initialized;
    private bool _closing;
    private bool _allowClose;
    private int _confirmInFlight;

    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainViewModel viewModel, AppComposition? composition = null) : this()
    {
        _viewModel = viewModel;
#if ZCODE_DEV_HARNESS
        _composition = composition;
#else
        _ = composition;
#endif
        DataContext = viewModel;

        Sidebar.RemoveProjectRequested += OnRemoveProjectRequested;
        Sidebar.PurgeProjectRequested += OnPurgeProjectRequested;
        Sidebar.OpenProjectRequested += OnOpenProjectRequested;
        Sidebar.SetProjectIconRequested += OnSetProjectIconRequested;
        Composer.AttachmentRequested += OnAttachmentRequested;
        EmbeddedSettings.CloseRequested += OnEmbeddedSettingsCloseRequested;
        Transcript.ComposerFocusRequested += OnComposerFocusRequested;
        WireDestructiveConfirmations(viewModel);
        UpdateWindowTitle();

        viewModel.Session.PropertyChanged += OnSessionPropertyChanged;
        viewModel.SearchRequested += OnSearchRequested;
        viewModel.OpenWorkspaceRequested += OnOpenWorkspaceRequested;
        viewModel.ExportMarkdownRequested += OnExportMarkdownRequested;
        viewModel.CommandPalette.PropertyChanged += OnPalettePropertyChanged;
        viewModel.ClipboardTextRequested += OnClipboardTextRequested;
        viewModel.RewindRequested += OnRewindTargetRequested;
        viewModel.ForkRequested += OnForkTargetRequested;
        viewModel.DeleteTaskRequested += OnDeleteTaskRequested;

        CenterGrid.AddHandler(DragDrop.DragOverEvent, OnCenterDragOver);
        CenterGrid.AddHandler(DragDrop.DropEvent, OnCenterDrop);

        AttachResizeHandle(
            SidebarSplitter,
            SidebarHost,
            vertical: false,
            invertDelta: false,
            minSize: WorkbenchLayoutViewModel.MinSidebarWidth,
            defaultSize: WorkbenchLayoutViewModel.DefaultSidebarWidth,
            getSize: () => _viewModel.Layout.SidebarWidth,
            setSize: w => _viewModel.Layout.SidebarWidth = w,
            getMaxSize: () =>
            {
                var windowWidth = ClientSize.Width > 0 ? ClientSize.Width : Bounds.Width;
                var viewportCap = windowWidth > 0 ? Math.Max(WorkbenchLayoutViewModel.MinSidebarWidth, windowWidth - 480) : WorkbenchLayoutViewModel.MaxSidebarWidth;
                return Math.Min(WorkbenchLayoutViewModel.MaxSidebarWidth, viewportCap);
            });

        AttachResizeHandle(
            DrawerSplitter,
            RightDrawerHost,
            vertical: false,
            invertDelta: true,
            minSize: WorkbenchLayoutViewModel.MinRightDrawerWidth,
            defaultSize: WorkbenchLayoutViewModel.DefaultRightDrawerWidth,
            getSize: () => _viewModel.Layout.RightDrawerWidth,
            setSize: w => _viewModel.Layout.RightDrawerWidth = w,
            getMaxSize: () =>
            {
                var windowWidth = ClientSize.Width > 0 ? ClientSize.Width : Bounds.Width;
                var sidebarWidth = _viewModel.IsSidebarShown ? _viewModel.Layout.SidebarWidth : 0;
                var viewportCap = windowWidth > 0 ? Math.Max(WorkbenchLayoutViewModel.MinRightDrawerWidth, windowWidth - sidebarWidth - 420) : WorkbenchLayoutViewModel.MaxRightDrawerWidth;
                return Math.Min(WorkbenchLayoutViewModel.MaxRightDrawerWidth, viewportCap);
            });

        AttachResizeHandle(
            TerminalSplitter,
            TerminalHost,
            vertical: true,
            invertDelta: true,
            minSize: WorkbenchLayoutViewModel.MinTerminalHeight,
            defaultSize: WorkbenchLayoutViewModel.DefaultTerminalHeight,
            getSize: () => _viewModel.Layout.TerminalHeight,
            setSize: h => _viewModel.Layout.TerminalHeight = h,
            getMaxSize: () =>
            {
                var windowHeight = ClientSize.Height > 0 ? ClientSize.Height : Bounds.Height;
                var viewportCap = windowHeight > 0 ? Math.Max(WorkbenchLayoutViewModel.MinTerminalHeight, windowHeight - 240) : WorkbenchLayoutViewModel.MaxTerminalHeight;
                return Math.Min(WorkbenchLayoutViewModel.MaxTerminalHeight, viewportCap);
            });

        Opened += OnOpened;
        Closing += OnClosing;
        Closed += OnClosed;
        KeyDown += OnWindowKeyDown;
        SizeChanged += OnWindowSizeChanged;
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        StartupProbe.Log("first-frame");
        if (_initialized) return;
        _initialized = true;
        UpdateNarrowFlag();

        try
        {
            await _viewModel.EnsureInitializedAsync();
            StartupProbe.Log("interactive");
        }
        catch (Exception ex)
        {
            // InitializeAsync already maps failures into StatusText; this is the last-resort guard.
            Console.Error.WriteLine("[fatal] initialize failed: " + ex);
        }

        // Headless E2E / Perf Benchmark harnesses (strictly opt-in via env vars; dev builds only).
#if ZCODE_DEV_HARNESS
        if (E2eHarness.Enabled)
        {
            await E2eHarness.RunAsync(_viewModel, Transcript.Renderer, this);
        }
        else if (PerfBenchHarness.Enabled)
        {
            await PerfBenchHarness.RunAsync(_viewModel, _composition, this);
        }
#endif
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_allowClose
            && e.CloseReason == WindowCloseReason.WindowClosing
            && IsVisible
            && (_viewModel.Session.IsStreaming || _viewModel.Terminal.IsOpen))
        {
            e.Cancel = true;
            if (Volatile.Read(ref _confirmInFlight) == 0)
            {
                _ = ConfirmCloseAsync();
            }
            return;
        }

        _closing = true;
    }

    private async Task ConfirmCloseAsync()
    {
        try
        {
            var active = new List<string>(2);
            if (_viewModel.Session.IsStreaming) active.Add("正在进行的对话回复");
            if (_viewModel.Terminal.IsOpen) active.Add("已打开的内置终端");
            if (active.Count == 0)
            {
                _allowClose = true;
                Close();
                return;
            }

            var message = $"当前仍有{string.Join("和", active)}，关闭窗口会中断它们。确定要退出 ZCode 吗？";
            if (!await ConfirmDestructiveAsync("确认退出", message)) return;
            _allowClose = true;
            Close();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[close-confirm] failed: " + ex);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing = true;
        _viewModel.Session.PropertyChanged -= OnSessionPropertyChanged;
        _viewModel.SearchRequested -= OnSearchRequested;
        _viewModel.OpenWorkspaceRequested -= OnOpenWorkspaceRequested;
        _viewModel.ExportMarkdownRequested -= OnExportMarkdownRequested;
        CenterGrid.RemoveHandler(DragDrop.DragOverEvent, OnCenterDragOver);
        CenterGrid.RemoveHandler(DragDrop.DropEvent, OnCenterDrop);
        _viewModel.CommandPalette.PropertyChanged -= OnPalettePropertyChanged;
        _viewModel.ClipboardTextRequested -= OnClipboardTextRequested;
        _viewModel.RewindRequested -= OnRewindTargetRequested;
        _viewModel.ForkRequested -= OnForkTargetRequested;
        _viewModel.DeleteTaskRequested -= OnDeleteTaskRequested;
        Sidebar.RemoveProjectRequested -= OnRemoveProjectRequested;
        Sidebar.PurgeProjectRequested -= OnPurgeProjectRequested;
        Sidebar.OpenProjectRequested -= OnOpenProjectRequested;
        Sidebar.SetProjectIconRequested -= OnSetProjectIconRequested;
        Composer.AttachmentRequested -= OnAttachmentRequested;
        EmbeddedSettings.CloseRequested -= OnEmbeddedSettingsCloseRequested;
        Transcript.ComposerFocusRequested -= OnComposerFocusRequested;
        ClearDestructiveConfirmations();
        Transcript.DisposeRenderer();
    }

    /// <summary>
    /// Wire every destructive view-model action to one modal confirmation. The window owns the
    /// dialog; view models stay dialog-free (null <c>ConfirmAsync</c> means "act directly").
    /// </summary>
    private void WireDestructiveConfirmations(MainViewModel viewModel)
    {
        viewModel.Git.ConfirmAsync = message => ConfirmDestructiveAsync("确认操作", message);
        viewModel.Automation.ConfirmAsync = ConfirmDestructiveAsync;
        viewModel.Settings.ConfirmAsync = ConfirmDestructiveAsync;
        viewModel.Settings.Memory.ConfirmAsync = ConfirmDestructiveAsync;
        viewModel.Settings.Mcp.ConfirmAsync = ConfirmDestructiveAsync;
        viewModel.Settings.Skills.ConfirmAsync = ConfirmDestructiveAsync;
        viewModel.Settings.Plugins.ConfirmAsync = ConfirmDestructiveAsync;
        viewModel.Settings.Remote.ConfirmAsync = ConfirmDestructiveAsync;
        viewModel.Settings.WebRemote.ConfirmAsync = ConfirmDestructiveAsync;
    }

    private void ClearDestructiveConfirmations()
    {
        _viewModel.Git.ConfirmAsync = null;
        _viewModel.Automation.ConfirmAsync = null;
        _viewModel.Settings.ConfirmAsync = null;
        _viewModel.Settings.Memory.ConfirmAsync = null;
        _viewModel.Settings.Mcp.ConfirmAsync = null;
        _viewModel.Settings.Skills.ConfirmAsync = null;
        _viewModel.Settings.Plugins.ConfirmAsync = null;
        _viewModel.Settings.Remote.ConfirmAsync = null;
        _viewModel.Settings.WebRemote.ConfirmAsync = null;
    }

    /// <summary>
    /// Shared destructive confirmation: destructive styling, explicit confirm label. Refuses to open
    /// while the window is closing or when another confirmation modal is already up, and treats a
    /// failed modal (owner not shown / closed mid-flight) as "not confirmed".
    /// </summary>
    private async Task<bool> ConfirmDestructiveAsync(string title, string message)
    {
        if (_closing || !IsVisible) return false;
        if (Interlocked.CompareExchange(ref _confirmInFlight, 1, 0) != 0) return false;
        try
        {
            var dialog = new ConfirmActionWindow(title, message, "确认");
            return await dialog.ShowAsync(this);
        }
        catch (InvalidOperationException)
        {
            // Owner is no longer shown (closed while the confirm was being scheduled).
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _confirmInFlight, 0);
        }
    }

    private void OnComposerFocusRequested() => Composer.FocusInput();

    private void OnEmbeddedSettingsCloseRequested(object? sender, EventArgs e) =>
        _viewModel.CloseSettings();

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SessionViewModel.Title) or nameof(SessionViewModel.DisplayTitle))) return;
        UpdateWindowTitle();
    }

    private void UpdateWindowTitle() =>
        Title = _viewModel.Session.DisplayTitle + " · ZCode Avalonia";

    /// <summary>Card copy buttons: the window owns the platform clipboard (M7.2).</summary>
    private async void OnClipboardTextRequested(string text)
    {
        if (string.IsNullOrEmpty(text) || Clipboard is null) return;
        try
        {
            await Clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[clipboard] copy failed: " + ex.Message);
        }
    }

    private void OnSearchRequested(string query)
    {
        int matches = Transcript.Renderer.Find(query);
        _viewModel.StatusText = matches > 0 ? $"搜索：{query}（{matches} 处）" : $"搜索：{query}（无匹配）";
    }

    private void OnPalettePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CommandPaletteViewModel.IsOpen)) return;
        if (_viewModel.CommandPalette.IsOpen)
        {
            PaletteOverlay.FocusInput();
        }
    }

    /// <summary>
    /// Attaches a 1:1 window-coordinate pointer-capture resize drag to a panel divider.
    /// Updating the ViewModel size directly while keeping the Grid column/row <c>Auto</c>
    /// avoids Avalonia <c>GridSplitter</c> desyncing the Grid track from the animated host Border.
    /// </summary>
    private void AttachResizeHandle(
        Border handle,
        Border host,
        bool vertical,
        bool invertDelta,
        double minSize,
        double defaultSize,
        Func<double> getSize,
        Action<double> setSize,
        Func<double> getMaxSize)
    {
        var dragging = false;
        Point startPos = default;
        double startSize = 0;

        void EndDrag(IPointer? pointer)
        {
            if (!dragging) return;
            dragging = false;
            handle.Classes.Remove("dragging");
            host.Classes.Remove("dragging");
            host.ClearValue(TransitionsProperty);
            if (pointer is not null && Equals(pointer.Captured, handle))
            {
                pointer.Capture(null);
            }
            _viewModel.Layout.EndInteractiveResize();
        }

        handle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount >= 2)
            {
                setSize(defaultSize);
                _viewModel.Layout.SaveNow();
                e.Handled = true;
                return;
            }

            dragging = true;
            startPos = e.GetPosition(this);
            startSize = getSize();
            _viewModel.Layout.BeginInteractiveResize();
            handle.Classes.Add("dragging");
            host.Classes.Add("dragging");
            host.Transitions = null;
            e.Pointer.Capture(handle);
            e.Handled = true;
        };

        handle.PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            var pos = e.GetPosition(this);
            var delta = vertical ? (pos.Y - startPos.Y) : (pos.X - startPos.X);
            if (invertDelta) delta = -delta;
            var maxSize = Math.Max(minSize, getMaxSize());
            var next = Math.Round(Math.Clamp(startSize + delta, minSize, maxSize));
            if (Math.Abs(next - getSize()) >= 1)
            {
                setSize(next);
            }
            e.Handled = true;
        };

        handle.PointerReleased += (_, e) =>
        {
            if (!dragging) return;
            EndDrag(e.Pointer);
            e.Handled = true;
        };

        handle.PointerCaptureLost += (_, _) => EndDrag(null);
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateNarrowFlag();

    private void UpdateNarrowFlag()
    {
        var width = ClientSize.Width > 0 ? ClientSize.Width : Bounds.Width;
        _viewModel.IsNarrowShell = width < 1440;
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        bool control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        // Customizable shortcuts: while recording, the next key chord becomes the binding.
        var shortcuts = _viewModel.Settings.Shortcuts;
        if (shortcuts.IsRecording)
        {
            // Pressing a modifier key on Windows/Linux already sets its corresponding KeyModifiers
            // bit, so ignore any modifier key regardless of e.KeyModifiers and wait for the chord key.
            if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift
                or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            {
                return;
            }

            if (!control && !shift && !alt && e.Key == Key.Escape)
            {
                e.Handled = true;
                shortcuts.CancelRecording();
                return;
            }

            if (!control && !shift && !alt && e.Key is Key.Back or Key.Delete)
            {
                e.Handled = true;
                shortcuts.ResetRecordingAction();
                return;
            }

            e.Handled = true;
            shortcuts.HandleCapturedGesture(FormatAvaloniaGesture(e.Key, e.KeyModifiers));
            return;
        }

        // User-customizable global shortcuts (persisted in avalonia-shortcuts.json).
        if (shortcuts.TryResolveAction(FormatAvaloniaGesture(e.Key, e.KeyModifiers), out var actionId)
            && HandleShortcutAction(actionId))
        {
            e.Handled = true;
            return;
        }

        if (_viewModel.CommandPalette.IsOpen)
        {
            switch (e.Key)
            {
                case Key.Escape:
                    e.Handled = true;
                    _viewModel.CommandPalette.Close();
                    return;
                case Key.Down:
                    e.Handled = true;
                    _viewModel.CommandPalette.Move(1);
                    return;
                case Key.Up:
                    e.Handled = true;
                    _viewModel.CommandPalette.Move(-1);
                    return;
                case Key.Enter:
                    e.Handled = true;
                    await _viewModel.CommandPalette.ExecuteSelectedAsync();
                    return;
            }
        }

        if (!_viewModel.IsChatVisible && e.Key == Key.Escape && !control && !shift && !alt)
        {
            e.Handled = true;
            _viewModel.CloseSettings();
            return;
        }

        // Ctrl+Shift+C copies the transcript selection when focus is not inside a text input
        // and the transcript actually has an active selection (never steal keystrokes otherwise).
        if (e.Key == Key.C && control && shift)
        {
            var focusedInTextInput = Composer.IsInputFocused
                || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox;
            if (!focusedInTextInput && Transcript.Renderer.HasSelection)
            {
                e.Handled = true;
                await Transcript.Renderer.CopySelectionAsync();
                _viewModel.StatusText = "已复制选中内容";
            }
            return;
        }

        // Plain Ctrl+C/Ctrl+A belong to the composer when it has focus; otherwise they act on the
        // transcript (StreamMark selection), matching the desktop convention.
        if (Composer.IsInputFocused) return;

        if (e.Key == Key.A && control)
        {
            e.Handled = true;
            Transcript.Renderer.SelectAll();
            _viewModel.StatusText = "已全选会话内容（Ctrl+C 复制）";
            return;
        }

        if (e.Key == Key.C && control && Transcript.Renderer.HasSelection)
        {
            e.Handled = true;
            await Transcript.Renderer.CopySelectionAsync();
            _viewModel.StatusText = "已复制选中内容";
        }
    }

    /// <summary>Dispatch one customizable shortcut action; false when the action is unknown.</summary>
    private bool HandleShortcutAction(string actionId)
    {
        switch (actionId)
        {
            case ShortcutActionIds.CommandPalette:
                _viewModel.CommandPalette.Toggle();
                return true;
            case ShortcutActionIds.ToggleSidebar:
                _viewModel.Layout.ToggleSidebarCommand.Execute(null);
                return true;
            case ShortcutActionIds.ToggleRightDrawer:
                _viewModel.Layout.ToggleRightDrawerCommand.Execute(null);
                return true;
            case ShortcutActionIds.ToggleTerminal:
                _viewModel.Layout.ToggleTerminalCommand.Execute(null);
                return true;
            case ShortcutActionIds.OpenSettings:
                _viewModel.OpenSettingsAtCommand.Execute("basics");
                return true;
            case ShortcutActionIds.NewSession:
                _viewModel.NewSessionCommand.Execute(null);
                return true;
            case ShortcutActionIds.ToggleTheme:
                _viewModel.ToggleLightDarkThemeCommand.Execute(null);
                return true;
            case ShortcutActionIds.OpenWorkspace:
                OnOpenWorkspaceRequested();
                return true;
            case ShortcutActionIds.SearchTranscript:
                _viewModel.SearchCommand.Execute(null);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Canonical shortcut string (<c>Ctrl+Alt+B</c>) matching <c>ShortcutsViewModel</c>.</summary>
    internal static string? FormatAvaloniaGesture(Key key, KeyModifiers modifiers)
    {
        var keyToken = key switch
        {
            Key.D0 or Key.NumPad0 => "0",
            Key.D1 or Key.NumPad1 => "1",
            Key.D2 or Key.NumPad2 => "2",
            Key.D3 or Key.NumPad3 => "3",
            Key.D4 or Key.NumPad4 => "4",
            Key.D5 or Key.NumPad5 => "5",
            Key.D6 or Key.NumPad6 => "6",
            Key.D7 or Key.NumPad7 => "7",
            Key.D8 or Key.NumPad8 => "8",
            Key.D9 or Key.NumPad9 => "9",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemQuestion => "/",
            Key.OemSemicolon => ";",
            Key.OemMinus or Key.Subtract => "-",
            Key.OemPlus or Key.Add => "=",
            Key.OemTilde => "`",
            Key.OemOpenBrackets => "[",
            Key.OemCloseBrackets => "]",
            Key.OemPipe or Key.OemBackslash => "\\",
            Key.OemQuotes => "'",
            Key.Space => "Space",
            Key.Return => "Enter",
            Key.Tab => "Tab",
            Key.Escape => "Escape",
            Key.Back => "Backspace",
            Key.Delete => "Delete",
            Key.Insert => "Insert",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            Key.None => null,
            _ => key.ToString(),
        };
        if (keyToken is null) return null;
        return ShortcutsViewModel.NormalizeGesture(
            ctrl: modifiers.HasFlag(KeyModifiers.Control),
            shift: modifiers.HasFlag(KeyModifiers.Shift),
            alt: modifiers.HasFlag(KeyModifiers.Alt),
            meta: modifiers.HasFlag(KeyModifiers.Meta),
            keyToken);
    }

    private async void OnCopyRequested(object? sender, EventArgs e)
    {
        await Transcript.Renderer.CopySelectionAsync();
        _viewModel.StatusText = "已复制选中内容（Ctrl+Shift+C 同效）";
    }

    private async void OnAttachmentRequested(object? sender, EventArgs e)
    {
        if (!_viewModel.Session.HasSession) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择要发送的附件",
            AllowMultiple = true,
            FileTypeFilter = [FilePickerFileTypes.All],
        });
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (string.IsNullOrEmpty(path)) continue;
            await _viewModel.AddAttachmentAsync(path);
        }
    }

    private async void OnOpenWorkspaceRequested()
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "打开工作区",
                AllowMultiple = false,
            });
            var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            if (string.IsNullOrWhiteSpace(path)) return;
            await _viewModel.OpenWorkspaceAsync(path);
        }
        catch (Exception ex)
        {
            _viewModel.StatusText = "打开工作区失败：" + ex.Message;
        }
    }

    private async void OnFileChangesRequested(object? sender, EventArgs e)
    {
        var changes = await _viewModel.LoadFileChangesAsync();
        if (changes is null) return;

        var lines = changes.Items
            .Select(item =>
                $"{item.Path}  +{item.Additions} -{item.Deletions}  ({item.WriteCount} 次写入 · {string.Join(", ", item.ToolNames)})")
            .ToList();
        if (lines.Count == 0) lines.Add("（该 checkpoint 没有记录文件改动）");

        var window = new SessionChangesWindow(
            "文件改动",
            $"共 {changes.Files} 个文件，+{changes.Additions} / -{changes.Deletions}。",
            lines,
            confirmLabel: null);
        await window.ShowDialog(this);
    }

    private async void OnRewindRequested(object? sender, EventArgs e) =>
        await ShowRewindDialogAsync(null);

    private async void OnRewindTargetRequested(SessionCheckpointTarget? target) =>
        await ShowRewindDialogAsync(target);

    private async Task ShowRewindDialogAsync(SessionCheckpointTarget? target)
    {
        var preview = await _viewModel.PreviewRewindAsync(target);
        if (preview is null) return;

        var lines = new List<string>();
        foreach (var file in preview.SafeFiles)
        {
            lines.Add($"[恢复] {file.Path}（{file.Action}，{file.OperationCount} 次操作）");
        }
        foreach (var file in preview.UnsafeFiles)
        {
            lines.Add($"[冲突] {file.Path}：{file.Reason ?? file.Message}");
        }
        foreach (var file in preview.IgnoredFiles)
        {
            lines.Add($"[忽略] {file.Path}：{file.Reason}");
        }
        if (lines.Count == 0) lines.Add("（没有可回退的文件）");

        var window = new SessionChangesWindow(
            "回退文件",
            preview.CanApply
                ? "将把下列文件恢复到该 checkpoint。聊天记录不会删除。"
                : "该 checkpoint 存在冲突或缺失，无法回退。",
            lines,
            confirmLabel: preview.CanApply ? "确认回退" : null);
        if (!await window.ShowAsync(this) || !preview.CanApply) return;
        await _viewModel.RewindAsync(target);
    }

    private async void OnForkRequested(object? sender, EventArgs e)
    {
        var confirm = new ConfirmActionWindow(
            "分叉会话",
            "从最近一条助手回复分叉一个新会话？当前会话保持不变。",
            "分叉");
        if (!await confirm.ShowAsync(this)) return;
        await _viewModel.ForkAsync();
    }

    private async void OnForkTargetRequested(SessionCheckpointTarget? target)
    {
        var confirm = new ConfirmActionWindow(
            "分叉会话",
            "从这条助手回复分叉一个新会话？当前会话保持不变。",
            "分叉");
        if (!await confirm.ShowAsync(this)) return;
        await _viewModel.ForkAsync(target);
    }

    private async void OnDeleteTaskRequested(TaskItemViewModel task)
    {
        var title = string.IsNullOrWhiteSpace(task.Title) ? task.TaskId : task.Title;
        var confirm = new ConfirmActionWindow(
            "删除会话",
            $"确定要删除会话「{title}」吗？此操作无法撤销。",
            "删除");
        if (!await confirm.ShowAsync(this)) return;
        await _viewModel.DeleteTaskAsync(task);
    }

    private void OnFileChangesMenuClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.CloseSessionMenuCommand.Execute(null);
        OnFileChangesRequested(sender, e);
    }

    private void OnRewindMenuClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.CloseSessionMenuCommand.Execute(null);
        OnRewindRequested(sender, e);
    }

    private void OnForkMenuClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.CloseSessionMenuCommand.Execute(null);
        OnForkRequested(sender, e);
    }

    private void OnCenterDragOver(object? sender, DragEventArgs e)
    {
        if (!_viewModel.Session.HasSession)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        var files = e.DataTransfer.TryGetFiles();
        e.DragEffects = files is { Length: > 0 } ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnCenterDrop(object? sender, DragEventArgs e)
    {
        if (!_viewModel.Session.HasSession) return;
        try
        {
            var files = e.DataTransfer.TryGetFiles();
            if (files is null || files.Length == 0) return;

            e.Handled = true;
            var added = 0;
            var failed = 0;
            var skippedDirs = 0;
            foreach (var item in files)
            {
                var path = item.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (Directory.Exists(path))
                {
                    skippedDirs++;
                    continue;
                }
                if (!File.Exists(path)) continue;
                if (await _viewModel.AddAttachmentAsync(path))
                    added++;
                else
                    failed++;
            }

            if (added > 0)
            {
                if (failed > 0)
                    _viewModel.StatusText = $"已附加 {added} 个文件，{failed} 个上传失败";
                else if (skippedDirs > 0)
                    _viewModel.StatusText = $"已附加 {added} 个文件（已忽略 {skippedDirs} 个文件夹）";
                else
                    _viewModel.StatusText = $"已附加 {added} 个文件";
            }
            else if (failed == 0 && skippedDirs > 0)
            {
                _viewModel.StatusText = "暂不支持直接拖拽文件夹，请拖入具体文件或图片";
            }
        }
        catch (Exception ex)
        {
            _viewModel.StatusText = "拖拽附加文件失败：" + ex.Message;
        }
    }

    private void OnExportMarkdownMenuClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.CloseSessionMenuCommand.Execute(null);
        OnExportMarkdownRequested();
    }

    private async void OnExportMarkdownRequested()
    {
        if (!_viewModel.Session.HasSession)
        {
            _viewModel.StatusText = "当前没有可导出的会话";
            return;
        }

        // Snapshot before the modal picker opens so switching sessions mid-dialog exports cleanly.
        var suggestedName = _viewModel.Session.SuggestExportFileName();
        var markdown = _viewModel.Session.BuildMarkdownExport();

        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出会话为 Markdown",
                SuggestedFileName = suggestedName,
                DefaultExtension = "md",
                FileTypeChoices =
                [
                    new FilePickerFileType("Markdown 文档") { Patterns = ["*.md"] },
                    FilePickerFileTypes.All,
                ],
            });
            if (file is null) return;

            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            await using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await writer.WriteAsync(markdown);
            await writer.FlushAsync();

            _viewModel.StatusText = $"已导出会话：{file.Name}";
        }
        catch (Exception ex)
        {
            _viewModel.StatusText = "导出会话失败：" + ex.Message;
        }
    }

    private void OnCopyMenuClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.CloseSessionMenuCommand.Execute(null);
        OnCopyRequested(sender, e);
    }

    private async void OnRemoveProjectRequested(ProjectViewModel project)
    {
        try
        {
            if (_closing || !IsVisible) return;
            var dialog = new ConfirmActionWindow(
                "移除项目",
                $"移除「{project.Name}」？\n只会从 ZCode 侧栏移除；磁盘上的项目文件夹不会被删除，可随时恢复。",
                "移除");
            if (!await ConfirmDialogAsync(dialog)) return;
            await _viewModel.RemoveProjectAsync(project.Id);
        }
        catch (Exception ex)
        {
            _viewModel.StatusText = "移除项目失败：" + ex.Message;
        }
    }

    private async void OnPurgeProjectRequested(ProjectViewModel project)
    {
        try
        {
            if (_closing || !IsVisible) return;
            // Purge needs the recycle-bin row: match the clicked project instead of reading the
            // mutable "currently selected removed project".
            var removed = _viewModel.ProjectData.RemovedProjects
                .FirstOrDefault(row => string.Equals(row.Id, project.Id, StringComparison.Ordinal));
            if (removed is null)
            {
                _viewModel.StatusText = $"「{project.Name}」不在回收站中，无需清理数据";
                return;
            }
            var dialog = new ConfirmActionWindow(
                "删除项目数据",
                $"永久删除「{removed.Name}」的 ZCode 会话、checkpoint 与索引数据？\n" +
                "磁盘上的用户项目文件夹绝对不会被删除；有会话运行时会保留数据供稍后重试。",
                "删除数据");
            if (!await ConfirmDialogAsync(dialog)) return;
            await _viewModel.ProjectData.PurgeAsync(removed);
        }
        catch (Exception ex)
        {
            _viewModel.StatusText = "删除项目数据失败：" + ex.Message;
        }
    }

    /// <summary>
    /// Run one explicit confirm dialog under the same re-entrancy / visibility guard as the shared
    /// destructive confirmation, so two context-menu clicks can never stack two modals.
    /// </summary>
    private async Task<bool> ConfirmDialogAsync(ConfirmActionWindow dialog)
    {
        if (Interlocked.CompareExchange(ref _confirmInFlight, 1, 0) != 0) return false;
        try
        {
            if (_closing || !IsVisible) return false;
            return await dialog.ShowAsync(this);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _confirmInFlight, 0);
        }
    }

    private async void OnOpenProjectRequested(ProjectViewModel project) =>
        await _viewModel.OpenProjectFolderCommand.ExecuteAsync(project);

    private async void OnSetProjectIconRequested(ProjectViewModel project) =>
        await _viewModel.CycleProjectIconCommand.ExecuteAsync(project);

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Composer.FocusInput();
    }
}
