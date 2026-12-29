using System.Reflection;
using ZCode.Domain.Models;
using ZCode.Services;
using ZCode.ViewModels.Terminal;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// Batch 4 §1: the terminal mirrors PTY output through a StringBuilder + frame-coalesced flush.
/// These tests pin the invariants: DSR replies are never delayed behind the coalesce timer,
/// <c>Output.Length</c> never exceeds the cap, and a PTY exit flushes buffered output first.
/// </summary>
public sealed class TerminalOutputCoalescingTests
{
    private sealed class FakePty : IPtyService
    {
        private readonly Lock _writeGate = new();
        private readonly List<string> _writes = [];

        public event Action<PtyOutput>? DataReceived;
        public event Action<PtyExit>? Exited;

        public string[] Writes
        {
            get
            {
                lock (_writeGate) return [.. _writes];
            }
        }

        public Task<PtySession> OpenAsync(string? cwd = null, int cols = 120, int rows = 32,
            CancellationToken ct = default) =>
            Task.FromResult(new PtySession("pty-1", "fake-shell", cols, rows, cwd ?? "/tmp"));

        public Task WriteAsync(string ptyId, string data, CancellationToken ct = default)
        {
            lock (_writeGate) _writes.Add(data);
            return Task.CompletedTask;
        }

        public Task ResizeAsync(string ptyId, int cols, int rows, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task CloseAsync(string ptyId, CancellationToken ct = default) => Task.CompletedTask;

        public void Emit(string data) => DataReceived?.Invoke(new PtyOutput("pty-1", 1, data));

        public void Exit(int? code = 0) => Exited?.Invoke(new PtyExit("pty-1", code, null));

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// A dispatcher that is *not* <see cref="InlineUiDispatcher"/> (so the view model picks the
    /// frame-coalesced default) and posts back asynchronously, like <c>AvaloniaUiDispatcher</c>:
    /// posts are marshalled to the "UI" thread (this test's original synchronization context,
    /// captured at construction and already set by <c>await</c>). A flush post is a wrapper whose
    /// target is the view model and whose method is the static lambda inside the view model; the
    /// published <c>Output</c> changes are counted through <see cref="PropertyChanged"/> instead,
    /// which is exactly what the UI observes.
    /// </summary>
    private sealed class RecordingUiDispatcher : IUiDispatcher
    {
        private readonly SynchronizationContext _uiContext;
        private readonly int _uiThreadId;
        private int _posts;

        public RecordingUiDispatcher()
        {
            _uiContext = SynchronizationContext.Current
                ?? throw new InvalidOperationException("tests must run under a synchronization context");
            _uiThreadId = Environment.CurrentManagedThreadId;
        }

        public int Posts => Volatile.Read(ref _posts);

        public bool IsUiThread => Environment.CurrentManagedThreadId == _uiThreadId;

        public void Post(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            Interlocked.Increment(ref _posts);
            if (IsUiThread)
            {
                action();
                return;
            }

            _uiContext.Post(_ => action(), null);
        }
    }

    private static int PublishedCount(TerminalViewModel vm) =>
        (int)typeof(TerminalViewModel)
            .GetField("_publishedCount", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(vm)!;

    private static int ScheduledFlag(TerminalViewModel vm) =>
        (int)typeof(TerminalViewModel)
            .GetField("_flushScheduled", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(vm)!;

    private static int PendingEntries(TerminalViewModel vm)
    {
        var pending = typeof(TerminalViewModel)
            .GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(vm)!;
        // List<string>.Count via reflection (no generic type in the public surface).
        return (int)pending.GetType().GetProperty("Count")!.GetValue(pending)!;
    }

    private static async Task<TerminalViewModel> OpenAsync(FakePty pty, IUiDispatcher dispatcher,
        int? coalesceMs = null, TimeProvider? timeProvider = null)
    {
        var vm = new TerminalViewModel(pty, () => "/tmp", dispatcher, coalesceMs, timeProvider);
        await vm.OpenAsync();
        return vm;
    }

    [Fact]
    public async Task Inline_dispatcher_defaults_to_immediate_flush_async()
    {
        var pty = new FakePty();
        using var vm = await OpenAsync(pty, InlineUiDispatcher.Instance);

        Assert.Equal(0, vm.CoalesceMs);

        pty.Emit("hello");
        Assert.Equal("hello", vm.Output);

        pty.Emit(" world");
        Assert.Equal("hello world", vm.Output);
        Assert.Equal(0, ScheduledFlag(vm));
    }

    [Fact]
    public async Task Async_dispatcher_defaults_to_one_frame_and_coalesces_a_burst()
    {
        var pty = new FakePty();
        var dispatcher = new RecordingUiDispatcher();
        using var vm = await OpenAsync(pty, dispatcher);

        Assert.Equal(16, vm.CoalesceMs); // one frame, not one post per PTY chunk

        for (var i = 0; i < 200; i++) pty.Emit(i.ToString("000"));

        // The burst shares a single armed flush; nothing reaches the UI until that flush runs.
        Assert.Equal(1, ScheduledFlag(vm));
        Assert.Equal(string.Empty, vm.Output);

        vm.FlushPendingOutput();

        var expected = string.Concat(Enumerable.Range(0, 200).Select(i => i.ToString("000")));
        Assert.Equal(expected, vm.Output);
        Assert.Equal(1, PublishedCount(vm)); // 200 chunks -> exactly one published string
        Assert.Equal(0, ScheduledFlag(vm));
        Assert.Equal(0, PendingEntries(vm));
    }

    [Fact]
    public async Task Dsr_is_answered_immediately_even_when_the_flush_is_coalesced()
    {
        var pty = new FakePty();
        var dispatcher = new RecordingUiDispatcher();
        using var vm = await OpenAsync(pty, dispatcher, coalesceMs: 5_000);

        pty.Emit("ab\u001b[6n");

        // PSReadLine's reply lands immediately, long before the (5s) coalesced flush publishes text.
        Assert.Equal(["\u001b[1;3R"], pty.Writes);
        Assert.Equal(string.Empty, vm.Output);
        Assert.Equal(1, ScheduledFlag(vm));

        vm.FlushPendingOutput();
        Assert.Equal("ab\u001b[6n", vm.Output);
    }

    [Fact]
    public async Task Output_length_never_exceeds_the_cap_across_huge_chunks()
    {
        var pty = new FakePty();
        var dispatcher = new RecordingUiDispatcher();
        using var vm = await OpenAsync(pty, dispatcher, coalesceMs: 8);

        var chunk = "0123456789".PadRight(70_000, 'x');
        var maxSeen = 0;
        var published = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TerminalViewModel.Output)) return;
            published++;
            maxSeen = Math.Max(maxSeen, vm.Output.Length);
        };

        for (var i = 0; i < 6; i++)
        {
            pty.Emit(chunk);
            maxSeen = Math.Max(maxSeen, vm.Output.Length);
            vm.FlushPendingOutput(); // the coalesced flush (whichever thread won the drain)
            maxSeen = Math.Max(maxSeen, vm.Output.Length);
        }

        Assert.True(maxSeen <= TerminalViewModel.MaxOutputChars,
            $"observed Output of {maxSeen} chars > {TerminalViewModel.MaxOutputChars}");
        Assert.Equal(TerminalViewModel.MaxOutputChars, vm.Output.Length);
        // 6 x 70k chars = 420k -> at most 4 published strings (some batches stop just under the cap).
        Assert.True(published <= 4, $"published {published} times for 6 chunks");
    }

    [Fact]
    public async Task Trim_keeps_the_newest_output_and_drops_the_partial_head_line()
    {
        var pty = new FakePty();
        using var vm = await OpenAsync(pty, new RecordingUiDispatcher(), coalesceMs: 5_000);

        // 250k chars exceeds cap + slack (232,768): the in-place trim runs on this flush.
        pty.Emit(new string('a', 150_000) + "\n" + new string('b', 100_000));
        vm.FlushPendingOutput();

        Assert.True(vm.Output.Length <= TerminalViewModel.MaxOutputChars);
        Assert.DoesNotContain('a', vm.Output); // the clipped head line is gone entirely
        Assert.All(vm.Output, c => Assert.Equal('b', c));
    }

    [Fact]
    public async Task Final_flush_after_exit_never_exceeds_the_cap()
    {
        var pty = new FakePty();
        using var vm = await OpenAsync(pty, new RecordingUiDispatcher(), coalesceMs: 5_000);

        pty.Emit(new string('a', 100_000) + "\n" + new string('b', 60_000) + "\n" + new string('c', 90_000));
        pty.Exit();

        // 250k chars of output + banner, published by the final flush: the oldest lines are
        // clipped off the top and the banner is the tail.
        Assert.True(vm.Output.Length <= TerminalViewModel.MaxOutputChars, $"{vm.Output.Length} chars");
        Assert.DoesNotContain('a', vm.Output);
        Assert.Contains("[进程已退出 code=0]", vm.Output);
        Assert.Equal(0, PendingEntries(vm));
        Assert.Equal(0, ScheduledFlag(vm));
    }

    [Fact]
    public async Task Pty_exit_flushes_pending_output_before_the_exit_banner()
    {
        var pty = new FakePty();
        using var vm = await OpenAsync(pty, new RecordingUiDispatcher(), coalesceMs: 5_000);

        pty.Emit("last words");
        Assert.Equal(string.Empty, vm.Output);
        Assert.Equal(1, PendingEntries(vm));

        pty.Exit(3);

        Assert.True(vm.Output.StartsWith("last words", StringComparison.Ordinal), vm.Output);
        Assert.Contains("[进程已退出 code=3]", vm.Output);
        Assert.True(vm.Output.IndexOf("last words", StringComparison.Ordinal)
                    < vm.Output.IndexOf("[进程已退出", StringComparison.Ordinal));
        Assert.False(vm.IsOpen);
        Assert.Equal(0, PendingEntries(vm));
        Assert.Equal(0, ScheduledFlag(vm));
    }

    [Fact]
    public async Task Clear_drops_pending_chunks_and_disarms_the_flush()
    {
        var pty = new FakePty();
        using var vm = await OpenAsync(pty, new RecordingUiDispatcher(), coalesceMs: 5_000);

        pty.Emit("buffered");
        Assert.Equal(1, ScheduledFlag(vm));

        vm.Clear();

        Assert.Equal(0, ScheduledFlag(vm));
        Assert.Equal(0, PendingEntries(vm));
        Assert.Equal(string.Empty, vm.Output);
        Assert.Equal("尚未打开终端", vm.OutputLabel);
    }

    [Fact]
    public async Task Opening_a_terminal_resets_the_mirror_and_label()
    {
        var pty = new FakePty();
        using var vm = new TerminalViewModel(pty, () => "/tmp");
        Assert.Equal("尚未打开终端", vm.OutputLabel);

        await vm.OpenAsync();

        Assert.True(vm.IsOpen);
        Assert.Equal("pty-1", vm.PtyId);
        Assert.Equal("fake-shell", vm.ShellLabel);
        Assert.Equal(string.Empty, vm.Output);
    }

    [Fact]
    public async Task Output_label_only_changes_when_the_empty_state_flips()
    {
        var pty = new FakePty();
        using var vm = await OpenAsync(pty, InlineUiDispatcher.Instance);

        var labelChanges = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TerminalViewModel.OutputLabel)) labelChanges++;
        };

        pty.Emit("a");
        pty.Emit("b");
        pty.Emit("c");
        Assert.Equal(1, labelChanges); // empty -> non-empty once

        vm.Clear();
        Assert.Equal(2, labelChanges); // non-empty -> empty once
    }

    [Fact]
    public async Task Dispose_unsubscribes_and_disposes_the_coalesce_timer()
    {
        var pty = new FakePty();
        var vm = await OpenAsync(pty, new RecordingUiDispatcher(), coalesceMs: 5_000);

        pty.Emit("x");
        vm.Dispose();
        vm.Dispose(); // idempotent

        Assert.Equal(string.Empty, vm.Output);

        // A late chunk after Dispose must not resurrect a flush on the disposed timer.
        pty.Emit("y");
        await Task.Delay(30);
        Assert.Equal(string.Empty, vm.Output);
    }
}
