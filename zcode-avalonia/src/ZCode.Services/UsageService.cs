using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// App Usage reads the agent's own usage database through <c>usage.stats</c>. There is no local
/// off-line fallback: an unavailable agent surfaces as an RPC error instead of fabricated zeros.
/// </summary>
public interface IUsageService
{
    Task<UsageStatsResult> GetStatsAsync(string range = "7d", string? timeZone = null,
        CancellationToken ct = default);
}

public sealed class RpcUsageService : IUsageService
{
    private readonly RpcClient _rpc;

    public RpcUsageService(RpcClient rpc)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
    }

    public async Task<UsageStatsResult> GetStatsAsync(string range = "7d", string? timeZone = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(range);

        var parameters = ZCodeJson.SerializeToElement(new UsageStatsParams
        {
            Range = range,
            TimeZone = timeZone,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.UsageStats,
            parameters,
            ZCodeJson.Info<UsageStatsResult>(),
            ct: ct).ConfigureAwait(false);
    }
}
