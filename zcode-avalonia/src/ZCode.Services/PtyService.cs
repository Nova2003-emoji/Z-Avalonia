using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Terminal I/O over Domain RPC v1 (<c>pty.*</c>).
/// <para>
/// Hard rule: the client never spawns a shell. Bytes go
/// <c>pty.write</c> → hostd → <c>portable-pty</c> (Linux PTY / Windows ConPTY) and come back as
/// <c>evt.pty.data</c>; the exit is <c>evt.pty.exit</c>. Closing the terminal or shutting hostd
/// down reaps the child process.
/// </para>
/// </summary>
public interface IPtyService : IDisposable
{
    event Action<PtyOutput>? DataReceived;

    event Action<PtyExit>? Exited;

    Task<PtySession> OpenAsync(string? cwd = null, int cols = 120, int rows = 32, CancellationToken ct = default);

    Task WriteAsync(string ptyId, string data, CancellationToken ct = default);

    Task ResizeAsync(string ptyId, int cols, int rows, CancellationToken ct = default);

    Task CloseAsync(string ptyId, CancellationToken ct = default);
}

public sealed class RpcPtyService : IPtyService
{
    private readonly RpcClient _rpc;
    private readonly IRpcLogger _log;
    private readonly IDisposable _dataSubscription;
    private readonly IDisposable _exitSubscription;

    public RpcPtyService(RpcClient rpc, IRpcLogger? logger = null)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _log = logger ?? NullRpcLogger.Instance;
        _dataSubscription = _rpc.OnPtyData(OnData);
        _exitSubscription = _rpc.OnPtyExit(OnExit);
    }

    public event Action<PtyOutput>? DataReceived;
    public event Action<PtyExit>? Exited;

    public async Task<PtySession> OpenAsync(string? cwd = null, int cols = 120, int rows = 32,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new PtyOpenParams { Cwd = cwd, Cols = cols, Rows = rows });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.PtyOpen,
            parameters,
            ZCodeJson.Info<PtyOpenResult>(),
            ct: ct).ConfigureAwait(false);
        return new PtySession(result.PtyId, result.Shell, result.Cols, result.Rows, result.Cwd);
    }

    public async Task WriteAsync(string ptyId, string data, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(ptyId);
        if (data.Length == 0) return;
        var parameters = ZCodeJson.SerializeToElement(new PtyWriteParams { PtyId = ptyId, Data = data });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.PtyWrite,
            parameters,
            ZCodeJson.Info<PtyWriteResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task ResizeAsync(string ptyId, int cols, int rows, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(ptyId);
        var parameters = ZCodeJson.SerializeToElement(new PtyResizeParams { PtyId = ptyId, Cols = cols, Rows = rows });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.PtyResize,
            parameters,
            ZCodeJson.Info<AckResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task CloseAsync(string ptyId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(ptyId);
        var parameters = ZCodeJson.SerializeToElement(new PtyCloseParams { PtyId = ptyId });
        try
        {
            await _rpc.RequestAsync(
                DomainProtocol.Methods.PtyClose,
                parameters,
                ZCodeJson.Info<PtyCloseResult>(),
                ct: ct).ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.DomainCode == DomainErrorCodes.PtyNotFound)
        {
            // Already gone (child exited on its own): closing is idempotent from the UI's view.
            _log.Log(RpcLogLevel.Debug, $"pty.close {ptyId}: already gone");
        }
    }

    // Typed hot path: on InProcessHostTransport these arrive already decoded (no JSON per chunk);
    // over MockHostTransport / ReplayHostTransport RpcClient decodes the JSON before invoking us.
    private void OnData(PtyOutput output) => DataReceived?.Invoke(output);

    private void OnExit(PtyExit exit) => Exited?.Invoke(exit);

    public void Dispose()
    {
        _dataSubscription.Dispose();
        _exitSubscription.Dispose();
    }
}
