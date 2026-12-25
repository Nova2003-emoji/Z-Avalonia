using System.Text.Json;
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
        _dataSubscription = _rpc.On(DomainProtocol.Events.PtyData, OnData);
        _exitSubscription = _rpc.On(DomainProtocol.Events.PtyExit, OnExit);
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

    private void OnData(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        var dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<PtyDataParams>());
        if (dto is null || string.IsNullOrEmpty(dto.PtyId)) return;
        var text = dto.Data ?? (string.IsNullOrEmpty(dto.B64) ? null : TryDecodeBase64(dto.B64));
        if (text is null) return;
        DataReceived?.Invoke(new PtyOutput(dto.PtyId, dto.ChunkSeq, text));
    }

    private void OnExit(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        var dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<PtyExitParams>());
        if (dto is null || string.IsNullOrEmpty(dto.PtyId)) return;
        Exited?.Invoke(new PtyExit(dto.PtyId, dto.Code, dto.Signal));
    }

    private static string? TryDecodeBase64(string value)
    {
        try
        {
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _dataSubscription.Dispose();
        _exitSubscription.Dispose();
    }
}
