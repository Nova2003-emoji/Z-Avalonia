using ZCode.Domain.Models;
using ZCode.Domain.Rpc;

namespace ZCode.Rpc;

/// <summary>
/// A transport carries already-serialized NDJSON frames (one UTF-8 JSON document per frame,
/// no trailing newline) between the UI and the Domain RPC host (<c>ZCode.Host</c>, mock, or replay).
/// </summary>
public interface IHostTransport : IAsyncDisposable
{
    /// <summary>Diagnostic name, e.g. <c>inproc:ZCode.Host</c> or <c>mock:offline</c>.</summary>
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

/// <summary>
/// Either a raw UTF-8 JSON-RPC frame or a typed in-process hot-path event carried in the same
/// FIFO stream so hot events avoid JSON round-trips without reordering relative to RPC responses.
/// </summary>
public readonly record struct TransportFrame(
    ReadOnlyMemory<byte> RawJson,
    PtyOutput? PtyData = null,
    PtyExit? PtyExit = null,
    SessionFrameParams? SessionFrame = null,
    string? Epoch = null,
    long Seq = 0,
    string? DeliveryKind = null)
{
    public bool IsTyped => PtyData is not null || PtyExit is not null || SessionFrame is not null;
}

/// <summary>
/// Optional transport capability for zero-JSON in-process hot-path event delivery alongside
/// raw JSON-RPC frames in strict FIFO order.
/// </summary>
public interface ITypedFrameTransport : IHostTransport
{
    IAsyncEnumerable<TransportFrame> ReadTypedFramesAsync(CancellationToken ct);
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

