using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Domain.Json;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Security;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 4 <c>usage.*</c> RPC handlers:
/// <c>usage.stats</c> (agent-proxied), <c>usage.detail</c>, and <c>usage.export</c>.
/// Mirrors <c>zcode-hostd/src/methods/usage.rs</c>.
/// </summary>
public sealed class UsageHandlers
{
    private readonly UsageDetailStore _store;
    private readonly AgentSupervisor _supervisor;
    private readonly WorkspaceResolver _workspace;
    private readonly CodingPlanQuotaClient? _quotaClient;

    public UsageHandlers(
        UsageDetailStore store,
        AgentSupervisor supervisor,
        WorkspaceResolver workspace,
        CodingPlanQuotaClient? quotaClient = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _quotaClient = quotaClient;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.UsageStats, HandleStats);
        dispatcher.Register(DomainProtocol.Methods.UsageDetail, HandleDetail);
        dispatcher.Register(DomainProtocol.Methods.UsageExport, HandleExport);
        dispatcher.Register(DomainProtocol.Methods.UsageCodingPlanQuota, HandleCodingPlanQuota);
    }

    /// <summary>
    /// <c>usage.codingPlanQuota</c>: the official Coding Plan quota for the signed-in OAuth user.
    /// Without a client (hosts that did not wire one) the answer is <c>unauthenticated</c>, so a
    /// client never mistakes "not wired" for "zero quota".
    /// </summary>
    private async ValueTask<byte[]> HandleCodingPlanQuota(JsonElement? p, CancellationToken ct)
    {
        if (_quotaClient is null)
        {
            return SerializeQuota(new CodingPlanQuotaResult
            {
                Status = CodingPlanQuotaClient.StatusUnauthenticated,
            });
        }

        CodingPlanQuotaResult result;
        try
        {
            result = await _quotaClient.GetQuotaAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = new CodingPlanQuotaResult
            {
                Status = CodingPlanQuotaClient.StatusUnavailable,
                Message = ex.Message,
            };
        }

        return SerializeQuota(result);
    }

    /// <summary>AOT-safe serialization through the single Domain JSON context.</summary>
    private static byte[] SerializeQuota(CodingPlanQuotaResult result) =>
        ZCodeJson.SerializeToUtf8Bytes(result);

    private async ValueTask<byte[]> HandleStats(JsonElement? p, CancellationToken ct)
    {
        var range = HostDatabase.GetTrimmedString(p, "range") ?? "7d";
        if (range is not ("all" or "7d" or "30d"))
            throw HostRpcException.InvalidParams($"range must be all, 7d, or 30d (got '{range}')");

        var timeZone = HostDatabase.GetTrimmedString(p, "timeZone");
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var req = new JsonObject { ["range"] = range };
        if (timeZone is not null) req["timeZone"] = timeZone;

        var res = await agent.RequestAsync("v4/usage/stats", req, ct: ct).ConfigureAwait(false);
        var result = new JsonObject
        {
            ["range"] = V4ProtocolTranslator.FindString(res as JsonObject, "range") ?? range,
            ["generatedAt"] = res?["generatedAt"]?.DeepClone() ?? JsonValue.Create(0L),
            ["timeZone"] = res?["timeZone"]?.DeepClone() ?? JsonValue.Create(timeZone ?? string.Empty),
            ["source"] = "agent-db",
            ["summary"] = res?["summary"]?.DeepClone() ?? new JsonObject(),
            ["heatmap"] = res?["heatmap"]?.DeepClone() ?? new JsonObject
            {
                ["startDate"] = null,
                ["endDate"] = null,
                ["maxTokens"] = 0,
                ["weeks"] = new JsonArray(),
            },
            ["dailyModelUsage"] = res?["dailyModelUsage"]?.DeepClone() ?? new JsonArray(),
            ["models"] = res?["models"]?.DeepClone() ?? new JsonArray(),
            ["tools"] = res?["tools"]?.DeepClone() ?? new JsonArray(),
        };
        return ModelHandlers.SerializeNode(result);
    }

    private ValueTask<byte[]> HandleDetail(JsonElement? p, CancellationToken ct)
    {
        var query = ParseQueryFromParams(p);
        try
        {
            var detail = _store.QueryDetail(query);
            return ValueTask.FromResult(ModelHandlers.SerializeNode(detail));
        }
        catch (HostRpcException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw HostRpcException.InternalError($"usage.detail failed: {ex.Message}");
        }
    }

    private ValueTask<byte[]> HandleExport(JsonElement? p, CancellationToken ct)
    {
        var query = ParseQueryFromParams(p);
        var format = HostDatabase.GetTrimmedString(p, "format");
        var path = HostDatabase.GetTrimmedString(p, "path");
        try
        {
            var res = _store.Export(query, format, path);
            return ValueTask.FromResult(ModelHandlers.SerializeNode(res));
        }
        catch (HostRpcException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw HostRpcException.InternalError($"usage.export failed: {ex.Message}");
        }
    }

    private static UsageQuery ParseQueryFromParams(JsonElement? p) =>
        UsageDetailStore.ParseQuery(
            HostDatabase.GetTrimmedString(p, "scope"),
            HostDatabase.GetTrimmedString(p, "window"),
            HostDatabase.GetTrimmedString(p, "currency"),
            HostDatabase.GetInt64(p, "tzOffsetMinutes"),
            HostDatabase.GetTrimmedString(p, "sessionId"),
            HostDatabase.GetTrimmedString(p, "turnId"),
            HostDatabase.GetTrimmedString(p, "projectId"));
}
