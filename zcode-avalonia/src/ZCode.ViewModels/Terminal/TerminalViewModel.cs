using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Services;
using ZCode.ViewModels.Session;

namespace ZCode.ViewModels.Terminal;

/// <summary>
/// Local terminal panel. It is a thin mirror of one host PTY: every keystroke goes through
/// <c>pty.write</c>, resize through <c>pty.resize</c>, and output arrives as <c>evt.pty.data</c>.
/// The client never starts a shell process.
/// <para>
/// Output is kept in a mutable <see cref="StringBuilder"/> and the published <see cref="Output"/>
/// string is only re-materialized on a coalesced UI flush: a chatty command (cargo/build/htop)
/// emits hundreds of chunks per second, and rebuilding a 200k-char transcript per chunk allocated
/// megabyte-scale LOH garbage. With a real async UI dispatcher the chunks are batched into one flush
/// per frame (≤60/s); the inline test dispatcher flushes eagerly so unit tests stay synchronous.
/// </para>
/// </summary>
public sealed partial class TerminalViewModel : ObservableObject, IDisposable
{
    /// <summary>Keep the scrollback bounded so a chatty shell cannot grow the UI heap.</summary>
    public const int MaxOutputChars = 200_000;

    /// <summary>Trim hysteresis (chars) so a chatty stream does not re-trim on every flush.</summary>
    internal const int TrimSlackChars = 32_768;

    /// <summary>Frame-coalesce interval used with a real (async) UI dispatcher.</summary>
    internal const int DefaultAsyncCoalesceMs = 16;

    private readonly IPtyService? _pty;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<string?> _cwd;
    private readonly Action<PtyOutput> _onData;
    private readonly Action<PtyExit> _onExit;
    private readonly VtResponseBridge _vt = new();
    private readonly int _coalesceMs;

    // UI-thread-owned scrollback. Guarded by _outputBufferGate: a timer flush can race a Clear()
    // from a command while a chunk drain is still in flight.
    private readonly StringBuilder _outputBuffer = new(MaxOutputChars);
    private readonly Lock _outputBufferGate = new();

    // Chunks that arrive between two flushes. PTY data is raised on a background thread while the
    // UI flush runs on the dispatcher thread, hence the dedicated gate.
    private readonly Lock _pendingGate = new();
    private readonly List<string> _pending = [];

    private readonly ITimer? _flushTimer;
    private int _flushScheduled;
    // Publish counter so coalescing regression tests can assert one publish/burst in both Debug and Release.
    private int _publishedCount;
    private bool _outputLabelEmpty = true;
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

    public TerminalViewModel(
        IPtyService? pty,
        Func<string?> cwd,
        IUiDispatcher? dispatcher = null,
        int? coalesceMs = null,
        TimeProvider? timeProvider = null)
    {
        _pty = pty;
        _cwd = cwd ?? throw new ArgumentNullException(nameof(cwd));
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        _coalesceMs = coalesceMs.HasValue
            ? Math.Max(0, coalesceMs.Value)
            : (_dispatcher is InlineUiDispatcher ? 0 : DefaultAsyncCoalesceMs);

        if (_coalesceMs > 0)
        {
            // One reusable timer for the life of the view model: arming it per burst allocates nothing.
            _flushTimer = (timeProvider ?? TimeProvider.System).CreateTimer(
                static state => ((TerminalViewModel)state!).OnFlushTimer(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
        }

        _onData = data => _dispatcher.Post(() => OnPtyData(data));
        _onExit = exit => _dispatcher.Post(() => OnPtyExit(exit));

        if (_pty is not null)
        {
            _pty.DataReceived += _onData;
            _pty.Exited += _onExit;
        }
    }

    public string OutputLabel => string.IsNullOrEmpty(Output) ? "尚未打开终端" : string.Empty;

    /// <summary>Effective output coalesce interval (0 = flush every chunk immediately).</summary>
    public int CoalesceMs => _coalesceMs;

    [RelayCommand]
    public async Task OpenAsync()
    {
        if (_pty is null)
        {
            StatusText = "本地服务未就绪（无法打开终端）";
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
            Clear();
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
    public void Clear()
    {
        lock (_pendingGate) _pending.Clear();
        DisarmFlushTimer();
        ResetOutput();
    }

    /// <summary>
    /// Feed the VT state machine right away (the DSR reply must never wait behind the coalesce
    /// timer: PSReadLine stalls until <c>ESC[row;colR</c> arrives), queue the text, and arm one flush.
    /// </summary>
    private void OnPtyData(PtyOutput data)
    {
        // W3: answer DSR (ESC[6n) before rendering. PSReadLine blocks input echo until the
        // `ESC[row;colR` reply arrives; ConPTY does not synthesize it for nested pwsh.
        var reply = _vt.Feed(data.Data);
        if (reply.Length > 0)
        {
            // Reply on the chunk's own pty id (the mirror can still be null when the event races
            // OpenAsync), falling back to the mirror id when the event carries none.
            var replyId = data.PtyId is { Length: > 0 } eventId
                ? eventId
                : (PtyId is { Length: > 0 } mirrorId ? mirrorId : null);
            if (replyId is not null) WriteReply(replyId, reply);
        }

        AppendOutput(data.Data);
    }

    private void OnPtyExit(PtyExit exit)
    {
        if (!string.Equals(exit.PtyId, PtyId, StringComparison.Ordinal)) return;
        // The exit banner always belongs after every byte the process produced.
        FlushPendingOutput();
        AppendOutput(Environment.NewLine + $"[进程已退出 code={exit.Code?.ToString() ?? "—"}]" + Environment.NewLine);
        FlushPendingOutput();
        IsOpen = false;
        // The shell is gone: forget the pty id so later writes/replies are not sent to a dead pty.
        PtyId = null;
        StatusText = "终端进程已退出";
    }

    /// <summary>
    /// Write a terminal query reply (DSR). Deliberately synchronous: the call must reach the PTY
    /// service before we return to the dispatcher (no await suspension), otherwise PSReadLine can
    /// stall on the reply. Async failures stay out of the transcript.
    /// </summary>
    private void WriteReply(string ptyId, string reply)
    {
        if (_pty is null) return;
        try
        {
            _ = WriteReplyCoreAsync(ptyId, reply);
        }
        catch (Exception ex)
        {
            StatusText = "终端查询回写失败：" + ex.Message;
        }
    }

    private async Task WriteReplyCoreAsync(string ptyId, string reply)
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
        if (string.IsNullOrEmpty(text) || Volatile.Read(ref _disposed) != 0) return;

        lock (_pendingGate) _pending.Add(text);

        if (_coalesceMs == 0)
        {
            FlushPendingOutput();
            return;
        }

        // idle -> scheduled only once per burst; the timer callback itself posts the drain.
        if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) == 0)
        {
            try
            {
                _flushTimer?.Change(TimeSpan.FromMilliseconds(_coalesceMs), Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
                Interlocked.Exchange(ref _flushScheduled, 0);
                // Only fall back to an inline flush if we were not disposed concurrently.
                if (Volatile.Read(ref _disposed) == 0)
                    FlushPendingOutput();
            }
        }
    }

    private void OnFlushTimer() => _dispatcher.Post(FlushPendingOutput);

    /// <summary>
    /// Drain queued chunks into the scrollback buffer, trim it in place, and publish the string.
    /// Runs on the UI thread (dispatcher post) or inline for <see cref="InlineUiDispatcher"/>.
    /// </summary>
    internal void FlushPendingOutput()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        List<string>? drained = null;
        lock (_pendingGate)
        {
            if (_pending.Count > 0)
            {
                drained = [.. _pending];
                _pending.Clear();
            }
        }

        DisarmFlushTimer();

        // Publish even when a race handed the drain to a concurrent flush: posting order is only
        // guaranteed per dispatcher, so re-reading Output here is what makes the newest text
        // observable. With no newly drained chunks this re-publishes the current buffer as-is.
        string text;
        lock (_outputBufferGate)
        {
            if (drained is not null)
            {
                foreach (var chunk in drained) _outputBuffer.Append(chunk);
            }

            text = ComposeOutputLocked();
        }

        // Observable property mutation stays outside the gate (UI thread only).
        PublishOutput(text);
    }

    /// <summary>Trim/cap the buffer and materialize the published string. Caller holds the gate.</summary>
    private string ComposeOutputLocked()
    {
        // Trim in place whenever the cap is exceeded: no 400 KB `Output + text` intermediate and no
        // per-chunk copy, so every observable Output stays <= MaxOutputChars. The slack constant is
        // how far past the cap a batch may grow before the single O(n) trim below.
        if (_outputBuffer.Length > MaxOutputChars + TrimSlackChars)
        {
            TrimToCap();
            // The oldest line is usually clipped mid-way: drop the partial head line without
            // allocating an extra 400 KB string copy via ToString().
            var newline = FindFirstNewline(_outputBuffer);
            if (newline > 0) _outputBuffer.Remove(0, newline + 1);
        }

        // Final safeguard (a single chunk or a burst bigger than the slack): the published string
        // must never exceed the documented cap.
        if (_outputBuffer.Length > MaxOutputChars) TrimToCap();

        return _outputBuffer.ToString();
    }

    private void PublishOutput(string text)
    {
        _publishedCount++;
        Output = text;

        var empty = text.Length == 0;
        if (_outputLabelEmpty != empty)
        {
            _outputLabelEmpty = empty;
            OnPropertyChanged(nameof(OutputLabel));
        }
    }

    private static int FindFirstNewline(StringBuilder sb)
    {
        var offset = 0;
        foreach (var chunk in sb.GetChunks())
        {
            var idx = chunk.Span.IndexOf('\n');
            if (idx >= 0) return offset + idx;
            offset += chunk.Length;
        }
        return -1;
    }

    /// <summary>Keep at most <see cref="MaxOutputChars"/> newest chars without splitting a surrogate pair.</summary>
    private void TrimToCap()
    {
        var drop = _outputBuffer.Length - MaxOutputChars;
        // A split lands on a low surrogate: step forward one so the pair stays intact AND Length <= MaxOutputChars.
        if (drop < _outputBuffer.Length && char.IsLowSurrogate(_outputBuffer[drop])) drop++;
        if (drop > 0) _outputBuffer.Remove(0, Math.Min(drop, _outputBuffer.Length));
    }

    private void ResetOutput()
    {
        lock (_outputBufferGate) _outputBuffer.Clear();
        Output = string.Empty;
        if (!_outputLabelEmpty)
        {
            _outputLabelEmpty = true;
            OnPropertyChanged(nameof(OutputLabel));
        }
    }

    private void DisarmFlushTimer()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        try
        {
            _flushTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposed concurrently.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_pty is not null)
        {
            _pty.DataReceived -= _onData;
            _pty.Exited -= _onExit;
        }

        _flushTimer?.Dispose();
        lock (_pendingGate) _pending.Clear();
    }
}
