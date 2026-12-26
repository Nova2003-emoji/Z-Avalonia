namespace ZCode.Rpc;

/// <summary>
/// A transport carries already-serialized NDJSON frames (one UTF-8 JSON document per frame,
/// no trailing newline) between the UI and <c>zcode-hostd</c>.
/// <para>
/// The stdio implementation is the only one we ship; a named-pipe transport can be added later
/// without touching the protocol layer (see architecture §3.1).
/// </para>
/// </summary>
public interface IHostTransport : IAsyncDisposable
{
    /// <summary>Diagnostic name, e.g. <c>stdio:zcode-hostd</c> or <c>mock:offline</c>.</summary>
    string Name { get; }

    /// <summary>True once the host side can no longer be reached (process exit, pipe EOF, mock stop).</summary>
    bool IsClosed { get; }

    ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct);

    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(CancellationToken ct);

    /// <summary>Diagnostics (hostd stderr, transport notes). Never used for RPC payloads.</summary>
    event Action<TransportLogEntry>? Log;

    /// <summary>Raised exactly once when the connection ends.</summary>
    event Action<TransportClosedInfo>? Closed;
}

/// <summary>
/// Optional transport capability for non-blocking concurrent request dispatch with
/// immediate per-request cancellation propagation (used by in-process transports).
/// </summary>
public interface IRequestCancellableTransport : IHostTransport
{
    ValueTask SendRequestAsync(string requestId, ReadOnlyMemory<byte> frame, CancellationToken requestCt);
}

public enum TransportLogLevel
{
    Trace,
    Info,
    Warning,
    Error,
}

public sealed record TransportLogEntry(TransportLogLevel Level, string Message);

public sealed record TransportClosedInfo(string Reason, int? ExitCode = null, Exception? Error = null);

/// <summary>A frame exceeded the negotiated maximum (1 MiB by default).</summary>
public sealed class TransportFrameTooLargeException(int maxBytes)
    : Exception($"RPC frame exceeded the {maxBytes} byte limit.")
{
    public int MaxBytes { get; } = maxBytes;
}

/// <summary>
/// Platform hook for child-process lifetime. Windows assigns the host to a kill-on-close
/// Job Object so a crashed UI cannot orphan <c>zcode-hostd</c>; Unix relies on stdin EOF plus
/// hostd's own <c>PR_SET_PDEATHSIG</c>. Both are platform files in ZCode.App/Platform.
/// </summary>
public interface IProcessJob : IDisposable
{
    string Name { get; }

    /// <summary>Attach a just-started process. Must be best-effort: failures are logged, never fatal.</summary>
    bool TryAssign(System.Diagnostics.Process process, out string? error);
}

/// <summary>No-op job used on Unix, in tests, and for transports that do not own a process.</summary>
public sealed class NullProcessJob : IProcessJob
{
    public static readonly NullProcessJob Instance = new();

    private NullProcessJob()
    {
    }

    public string Name => "none";

    public bool TryAssign(System.Diagnostics.Process process, out string? error)
    {
        error = null;
        return true;
    }

    public void Dispose()
    {
    }
}
