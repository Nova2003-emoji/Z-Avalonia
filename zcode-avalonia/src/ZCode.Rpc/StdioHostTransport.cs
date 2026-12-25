using System.Diagnostics;
using System.Text;

namespace ZCode.Rpc;

/// <summary>How to start <c>zcode-hostd</c>. Resolved by ZCode.App/Platform — never hardcoded here.</summary>
public sealed record HostLaunchSpec
{
    public required string FileName { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string? WorkingDirectory { get; init; }
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
}

/// <summary>
/// stdio NDJSON transport (architecture §3.2).
/// <para>
/// Invariants:
/// hostd stdout carries RPC frames only — everything else on stdout is a protocol violation;
/// hostd stderr is diagnostics and is forwarded to <see cref="Log"/>;
/// process exit / stdout EOF closes the transport exactly once (<see cref="Closed"/>).
/// </para>
/// </summary>
public sealed class StdioHostTransport : IHostTransport
{
    private readonly HostLaunchSpec _spec;
    private readonly int _maxFrameBytes;
    private readonly IProcessJob _job;
    private readonly IRpcLogger _log;
    private readonly TimeSpan _exitGrace;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _startGate = new();
    private readonly Queue<string> _stderrTail = new();

    private Process? _process;
    private Stream? _stdin;
    private Task? _stderrPump;
    private bool _started;
    private int _closed;
    private int _disposed;

    public StdioHostTransport(
        HostLaunchSpec spec,
        IRpcLogger? logger = null,
        int maxFrameBytes = ZCode.Domain.Rpc.DomainProtocol.MaxFrameBytes,
        IProcessJob? processJob = null,
        TimeSpan? exitGrace = null)
    {
        _spec = spec;
        _log = logger ?? NullRpcLogger.Instance;
        _maxFrameBytes = maxFrameBytes;
        _job = processJob ?? NullProcessJob.Instance;
        _exitGrace = exitGrace ?? TimeSpan.FromSeconds(3);
    }

    public string Name => $"stdio:{Path.GetFileNameWithoutExtension(_spec.FileName)}";

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public event Action<TransportLogEntry>? Log;
    public event Action<TransportClosedInfo>? Closed;

    /// <summary>
    /// Start the process. Idempotent and thread-safe: the read pump and the first request can race,
    /// so the second caller must wait until <c>_stdin</c>/<c>_process</c> are fully published
    /// (holding the gate is cheap and only happens once).
    /// </summary>
    public void Start()
    {
        lock (_startGate)
        {
            if (_started) return;
            StartLocked();
            _started = true;
        }
    }

    private void StartLocked()
    {
        var psi = new ProcessStartInfo
        {
            FileName = _spec.FileName,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = _spec.WorkingDirectory ?? string.Empty,
        };

        foreach (var arg in _spec.Arguments) psi.ArgumentList.Add(arg);
        if (_spec.Environment is not null)
        {
            foreach (var (key, value) in _spec.Environment) psi.Environment[key] = value;
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.Exited += OnProcessExited;
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start host process: {_spec.FileName}");
        }

        _process = process;
        _stdin = process.StandardInput.BaseStream;

        if (!_job.TryAssign(process, out var jobError))
        {
            _log.Log(RpcLogLevel.Warning, $"process job assign failed: {jobError}");
        }

        Emit(TransportLogLevel.Info, $"started pid={process.Id} exe={_spec.FileName}");

        _stderrPump = Task.Run(() => PumpStderrAsync(process, _lifetime.Token));
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        Start();
        if (IsClosed) throw new RpcException(ZCode.Domain.Rpc.RpcErrorCodes.InternalError,
            ZCode.Domain.Rpc.DomainErrorCodes.TransportClosed, "transport is closed");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var stdin = _stdin ?? throw new RpcException(ZCode.Domain.Rpc.RpcErrorCodes.InternalError,
                ZCode.Domain.Rpc.DomainErrorCodes.TransportClosed, "host stdin is unavailable");

            await stdin.WriteAsync(frame, ct).ConfigureAwait(false);
            await stdin.WriteAsync(Newline, ct).ConfigureAwait(false);
            await stdin.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Close("write failed", null, ex);
            throw new RpcException(ZCode.Domain.Rpc.RpcErrorCodes.InternalError,
                ZCode.Domain.Rpc.DomainErrorCodes.TransportClosed, ex.Message, null, false, null, ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static readonly ReadOnlyMemory<byte> Newline = new([(byte)'\n']);

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        Start();
        var process = _process ?? throw new InvalidOperationException("host did not start");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var stdout = process.StandardOutput.BaseStream;

        await foreach (var frame in NdjsonFrameReader.ReadAsync(stdout, _maxFrameBytes, linked.Token)
                           .ConfigureAwait(false))
        {
            yield return frame;
        }

        // stdout EOF: the host is gone (graceful or not).
        Close("stdout eof", process.HasExited ? process.ExitCode : null, null);
    }

    private async Task PumpStderrAsync(Process process, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await process.StandardError.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;

                lock (_stderrTail)
                {
                    _stderrTail.Enqueue(line);
                    while (_stderrTail.Count > 64) _stderrTail.Dequeue();
                }

                if (line.Length != 0) Emit(TransportLogLevel.Trace, "stderr: " + line);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Emit(TransportLogLevel.Warning, "stderr pump ended: " + ex.Message);
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        int? code = null;
        try
        {
            code = ((Process?)sender)?.ExitCode;
        }
        catch (InvalidOperationException)
        {
        }

        Close("process exited", code, null);
    }

    private void Close(string reason, int? exitCode, Exception? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;

        var tail = string.Empty;
        lock (_stderrTail)
        {
            if (_stderrTail.Count > 0) tail = " | last stderr: " + _stderrTail.Last();
        }

        Emit(TransportLogLevel.Info, $"closed ({reason}{(exitCode is null ? "" : $", exit={exitCode}")}){tail}");
        try
        {
            Closed?.Invoke(new TransportClosedInfo(reason + tail, exitCode, error));
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Error, "Closed handler failed", ex);
        }
    }

    private void Emit(TransportLogLevel level, string message)
    {
        try
        {
            Log?.Invoke(new TransportLogEntry(level, message));
        }
        catch
        {
            // Diagnostics must never break the transport.
        }

        _log.Log(level switch
        {
            TransportLogLevel.Trace => RpcLogLevel.Trace,
            TransportLogLevel.Info => RpcLogLevel.Info,
            TransportLogLevel.Warning => RpcLogLevel.Warning,
            _ => RpcLogLevel.Error,
        }, message);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        Process? process;
        lock (_startGate) process = _process;

        if (process is not null)
        {
            // Graceful path: close stdin → hostd shuts agents down → exits.
            try
            {
                _stdin?.Close();
            }
            catch (Exception ex)
            {
                _log.Log(RpcLogLevel.Debug, "closing host stdin failed: " + ex.Message);
            }

            try
            {
                using var cts = new CancellationTokenSource(_exitGrace);
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _log.Log(RpcLogLevel.Warning, "host did not exit within grace period; killing tree");
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    _log.Log(RpcLogLevel.Warning, "kill failed: " + ex.Message);
                }
            }

            process.Exited -= OnProcessExited;
        }

        Close("disposed", process?.HasExited == true ? process.ExitCode : null, null);

        _lifetime.Cancel();
        if (_stderrPump is not null)
        {
            try
            {
                await _stderrPump.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _job.Dispose();
        _stdin?.Dispose();
        process?.Dispose();
        _writeLock.Dispose();
        _lifetime.Dispose();
    }
}
