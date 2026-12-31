using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// M7.0b native telemetry: live <c>evt.session.turnMetrics</c> plus the local read-only
/// <c>usage.detail</c>/<c>usage.export</c> statistics. No Python process, no app.asar injection and
/// no separate telemetry daemon: hostd computes the metrics while it already forwards the turn.
/// </summary>
public interface ITelemetryService : IDisposable
{
    /// <summary>Throttled live snapshot (~500 ms) and the final snapshot for each turn.</summary>
    event Action<TurnMetricsDto>? TurnMetricsReceived;

    /// <summary><c>session.turnMetrics</c>: active turn, latest completed turn and recent rates.</summary>
    Task<SessionTurnMetricsResult> GetTurnMetricsAsync(string? sessionId = null,
        string? turnId = null, CancellationToken ct = default);

    /// <summary><c>usage.detail</c>: local SQLite overview, models, sessions, projects, daily, tools.</summary>
    Task<UsageDetailResult> GetUsageDetailAsync(UsageDetailParams parameters,
        CancellationToken ct = default);

    /// <summary><c>usage.export</c>: redacted CSV/JSON of the filtered per-request rows.</summary>
    Task<UsageExportResult> ExportUsageAsync(UsageExportParams parameters,
        CancellationToken ct = default);

    /// <summary>
    /// <c>usage.codingPlanQuota</c>: the official Coding Plan quota for the signed-in OAuth user.
    /// The default is <c>unauthenticated</c> so a service without the capability never claims usage.
    /// </summary>
    Task<CodingPlanQuotaResult> GetCodingPlanQuotaAsync(CancellationToken ct = default) =>
        Task.FromResult(new CodingPlanQuotaResult { Status = "unauthenticated" });
}

public sealed class RpcTelemetryService : ITelemetryService
{
    private readonly RpcClient _rpc;
    private readonly IRpcLogger _log;
    private readonly IDisposable _metricsSubscription;

    public RpcTelemetryService(RpcClient rpc, IRpcLogger? logger = null)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _log = logger ?? NullRpcLogger.Instance;
        _metricsSubscription = _rpc.On(DomainProtocol.Events.SessionTurnMetrics, OnMetrics);
    }

    public event Action<TurnMetricsDto>? TurnMetricsReceived;

    private void OnMetrics(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        try
        {
            // Accept both flattened TurnMetricsDto (standard) and legacy nested `{ metrics: { ... } }`.
            var target = json.ValueKind == JsonValueKind.Object &&
                         json.TryGetProperty("metrics", out var nested) &&
                         nested.ValueKind == JsonValueKind.Object
                ? nested
                : json;
            var dto = JsonSerializer.Deserialize(target, ZCodeJson.Info<TurnMetricsDto>());
            if (dto is not null) TurnMetricsReceived?.Invoke(dto);
        }
        catch (JsonException ex)
        {
            _log.Log(RpcLogLevel.Warning, "malformed evt.session.turnMetrics ignored: " + ex.Message);
        }
    }

    public async Task<SessionTurnMetricsResult> GetTurnMetricsAsync(string? sessionId = null,
        string? turnId = null, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new SessionTurnMetricsParams
        {
            SessionId = sessionId,
            TurnId = turnId,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.SessionTurnMetrics,
            parameters,
            ZCodeJson.Info<SessionTurnMetricsResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<UsageDetailResult> GetUsageDetailAsync(UsageDetailParams parameters,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var element = ZCodeJson.SerializeToElement(parameters);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.UsageDetail,
            element,
            ZCodeJson.Info<UsageDetailResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<UsageExportResult> ExportUsageAsync(UsageExportParams parameters,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var element = ZCodeJson.SerializeToElement(parameters);
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.UsageExport,
            element,
            ZCodeJson.Info<UsageExportResult>(),
            TimeSpan.FromSeconds(30),
            ct).ConfigureAwait(false);
    }

    public async Task<CodingPlanQuotaResult> GetCodingPlanQuotaAsync(CancellationToken ct = default)
    {
        try
        {
            return await _rpc.RequestAsync(
                DomainProtocol.Methods.UsageCodingPlanQuota,
                null,
                ZCodeJson.Info<CodingPlanQuotaResult>(),
                TimeSpan.FromSeconds(30),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Warning, "usage.codingPlanQuota failed: " + ex.Message);
            return new CodingPlanQuotaResult { Status = "unavailable", Message = ex.Message };
        }
    }

    public void Dispose() => _metricsSubscription.Dispose();
}
