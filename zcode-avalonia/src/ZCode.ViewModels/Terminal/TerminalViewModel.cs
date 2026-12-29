using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Services;

namespace ZCode.ViewModels.Terminal;

/// <summary>
/// Local terminal panel. It is a thin mirror of one host PTY: every keystroke goes through
/// <c>pty.write</c>, resize through <c>pty.resize</c>, and output arrives as <c>evt.pty.data</c>.
/// The client never starts a shell process.
/// </summary>
public sealed partial class TerminalViewModel : ObservableObject, IDisposable
{
    /// <summary>Keep the scrollback bounded so a chatty shell cannot grow the UI heap.</summary>
    public const int MaxOutputChars = 200_000;

    private readonly IPtyService? _pty;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<string?> _cwd;
    private readonly Action<PtyOutput> _onData;
    private readonly Action<PtyExit> _onExit;
    private readonly VtResponseBridge _vt = new();
    private int _disposed;

    [ObservableProperty]
    public partial string Output { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Input { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "终端未打开";

    [ObservableProperty]
    public partial string? PtyId { get; set; }

    [ObservableProperty]
    public partial string ShellLabel { get; set; } = "—";

    [ObservableProperty]
    public partial int Cols { get; set; } = 120;

    [ObservableProperty]
    public partial int Rows { get; set; } = 32;

    public TerminalViewModel(IPtyService? pty, Func<string?> cwd, IUiDispatcher? dispatcher = null)
    {
        _pty = pty;
        _cwd = cwd ?? throw new ArgumentNullException(nameof(cwd));
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;

        _onData = data => _dispatcher.Post(() =>
        {
            // W3: answer DSR (ESC[6n) before rendering. PSReadLine blocks input echo until the
            // `ESC[row;colR` reply arrives; ConPTY does not synthesize it for nested pwsh.
            var reply = _vt.Feed(data.Data);
            AppendOutput(data.Data);
            if (reply.Length > 0 && PtyId is { Length: > 0 } id)
            {
                _ = WriteReplyAsync(id, reply);
            }
        });
        _onExit = exit => _dispatcher.Post(() =>
        {
            if (!string.Equals(exit.PtyId, PtyId, StringComparison.Ordinal)) return;
            AppendOutput(Environment.NewLine + $"[进程已退出 code={exit.Code?.ToString() ?? "—"}]" + Environment.NewLine);
            IsOpen = false;
            StatusText = "终端进程已退出";
        });

        if (_pty is not null)
        {
            _pty.DataReceived += _onData;
            _pty.Exited += _onExit;
        }
    }

    public string OutputLabel => string.IsNullOrEmpty(Output) ? "尚未打开终端" : string.Empty;

    [RelayCommand]
    public async Task OpenAsync()
    {
        if (_pty is null)
        {
            StatusText = "未连接 hostd（无法打开终端）";
            return;
        }

        if (IsOpen) return;
        try
        {
            var session = await _pty.OpenAsync(_cwd(), Cols, Rows);
            PtyId = session.PtyId;
            ShellLabel = string.IsNullOrEmpty(session.Shell) ? "shell" : session.Shell;
            Cols = session.Cols;
            Rows = session.Rows;
            _vt.Resize(Cols, Rows);
            IsOpen = true;
            Output = string.Empty;
            StatusText = $"终端已打开 · {ShellLabel} · {session.Cwd}";
        }
        catch (Exception ex)
        {
            StatusText = "打开终端失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task CloseAsync()
    {
        if (_pty is null || PtyId is not { Length: > 0 } id) return;
        try
        {
            await _pty.CloseAsync(id);
        }
        catch (Exception ex)
        {
            StatusText = "关闭终端失败：" + ex.Message;
        }
        finally
        {
            IsOpen = false;
            PtyId = null;
            StatusText = "终端已关闭";
        }
    }

    /// <summary>Send the input box contents plus CR (the Send button / Enter).</summary>
    [RelayCommand]
    public async Task SubmitAsync()
    {
        if (_pty is null || PtyId is not { Length: > 0 } id) return;
        var text = Input;
        Input = string.Empty;
        try
        {
            await _pty.WriteAsync(id, text + "\r");
        }
        catch (Exception ex)
        {
            StatusText = "写入终端失败：" + ex.Message;
        }
    }

    /// <summary>Write raw text (single keystrokes / control characters), no CR.</summary>
    public async Task WriteRawAsync(string text)
    {
        if (_pty is null || PtyId is not { Length: > 0 } id || text.Length == 0) return;
        try
        {
            await _pty.WriteAsync(id, text);
        }
        catch (Exception ex)
        {
            StatusText = "写入终端失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task ResizeAsync()
    {
        if (_pty is null || PtyId is not { Length: > 0 } id) return;
        try
        {
            await _pty.ResizeAsync(id, Cols, Rows);
            _vt.Resize(Cols, Rows);
            StatusText = $"终端尺寸 {Cols}×{Rows}";
        }
        catch (Exception ex)
        {
            StatusText = "调整终端尺寸失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public void Clear() => Output = string.Empty;

    /// <summary>Write a terminal query reply (DSR); failures stay out of the transcript.</summary>
    private async Task WriteReplyAsync(string ptyId, string reply)
    {
        if (_pty is null) return;
        try
        {
            await _pty.WriteAsync(ptyId, reply);
        }
        catch (Exception ex)
        {
            StatusText = "终端查询回写失败：" + ex.Message;
        }
    }

    private void AppendOutput(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var combined = Output + text;
        if (combined.Length > MaxOutputChars)
        {
            combined = combined[^MaxOutputChars..];
            var newline = combined.IndexOf('\n');
            if (newline > 0) combined = combined[(newline + 1)..];
        }

        Output = combined;
        OnPropertyChanged(nameof(OutputLabel));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_pty is not null)
        {
            _pty.DataReceived -= _onData;
            _pty.Exited -= _onExit;
        }
    }
}
