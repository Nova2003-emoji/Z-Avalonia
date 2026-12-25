using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Local crash reports and the redacted diagnostics export (M6.4). The export is written by hostd
/// under `~/.zcode/diagnostics` and never contains tokens or the raw home path.
/// </summary>
public interface IDiagnosticsService
{
    Task<DiagnosticsCrashesResult> ListCrashesAsync(CancellationToken ct = default);

    Task<DiagnosticsCrashReadResult> ReadCrashAsync(string file, CancellationToken ct = default);

    Task<DiagnosticsExportResult> ExportAsync(CancellationToken ct = default);
}

public sealed class RpcDiagnosticsService(RpcClient rpc) : IDiagnosticsService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public Task<DiagnosticsCrashesResult> ListCrashesAsync(CancellationToken ct = default) =>
        _rpc.RequestAsync(
            DomainProtocol.Methods.DiagnosticsCrashes,
            ZCodeJson.SerializeToElement(new DiagnosticsCrashesParams { Action = "list" }),
            ZCodeJson.Info<DiagnosticsCrashesResult>(),
            ct: ct);

    public Task<DiagnosticsCrashReadResult> ReadCrashAsync(string file, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(file);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.DiagnosticsCrashes,
            ZCodeJson.SerializeToElement(new DiagnosticsCrashesParams
            {
                Action = "read",
                File = file,
            }),
            ZCodeJson.Info<DiagnosticsCrashReadResult>(),
            ct: ct);
    }

    public Task<DiagnosticsExportResult> ExportAsync(CancellationToken ct = default) =>
        _rpc.RequestAsync(
            DomainProtocol.Methods.DiagnosticsExportLogs,
            null,
            ZCodeJson.Info<DiagnosticsExportResult>(),
            ct: ct);
}
