using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Host;

namespace ZCode.Host.Agent;

/// <summary>
/// Sends v4 agent commands with:
/// <list type="bullet">
/// <item>Transient guard retry (<c>guard.runtimeInitializing</c> / <c>guard.runtimePaused</c> / <c>guard.runtimeStopping</c>, 30s deadline, 200ms→1500ms backoff).</item>
/// <item>Optimistic CAS retry (<c>baseRevision</c>, up to 4 retries on <c>status == "stale"</c> or <c>reasonCode == "proto.staleRevision"</c>, updating <c>baseRevision</c> from <c>revisionAtDecision</c> and regenerating <c>commandId</c>).</item>
/// <item>ACK validation (<c>accepted</c>/<c>noop</c>/<c>duplicate</c>) and humanized Zod error flattening.</item>
/// </list>
/// Mirrors <c>zcode-hostd/src/host.rs::{command_envelope,command_retry,command_cas,command_ack}</c>.
/// </summary>
public static class CasCommandRunner
{
    public const int MaxStaleRetries = 4;
    public static readonly TimeSpan DefaultTransientDeadline = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMilliseconds(1500);

    public static string FreshCommandId() =>
        $"hostd-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}";

    public static JsonObject WorkspaceShape(string workspacePath) => new()
    {
        ["workspacePath"] = workspacePath,
        ["workspaceKey"] = workspacePath,
    };

    public static JsonObject BuildEnvelope(
        IAgentClient agent,
        string? sessionId,
        string commandType,
        JsonObject payload,
        string workspacePath)
    {
        var env = new JsonObject
        {
            ["commandId"] = FreshCommandId(),
            ["clientId"] = agent.ClientId,
            ["connectionId"] = agent.ConnectionId,
            ["inputOrigin"] = "desktop",
            ["type"] = commandType,
            ["payload"] = payload,
            ["workspace"] = WorkspaceShape(workspacePath),
            ["issuedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        env["sessionId"] = sessionId is null ? null : JsonValue.Create(sessionId);
        return env;
    }

    public static bool IsTransientReason(string? reasonCode) => reasonCode is
        "guard.runtimeInitializing" or
        "guard.runtimePaused" or
        "guard.runtimeStopping";

    public static bool IsStaleAck(JsonNode? ack)
    {
        var status = ack?["status"]?.GetValue<string>();
        var reason = ack?["reasonCode"]?.GetValue<string>();
        return string.Equals(status, "stale", StringComparison.Ordinal)
            || string.Equals(reason, "proto.staleRevision", StringComparison.Ordinal);
    }

    /// <summary>
    /// Sends a v4 command retrying transient runtime guard rejections up to <paramref name="transientDeadline"/>.
    /// Does not regenerate <c>commandId</c> (matching Rust <c>command_retry</c>).
    /// </summary>
    public static async Task<JsonNode?> SendWithRetryAsync(
        IAgentClient agent,
        JsonObject envelope,
        CancellationToken ct = default,
        TimeSpan? transientDeadline = null,
        TimeSpan? initialBackoff = null)
    {
        var deadline = DateTimeOffset.UtcNow + (transientDeadline ?? DefaultTransientDeadline);
        var delay = initialBackoff ?? InitialBackoff;

        while (true)
        {
            JsonNode? ack;
            try
            {
                ack = await agent.SendCommandAsync(envelope, ct: ct).ConfigureAwait(false);
            }
            catch (HostRpcException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw HostRpcException.AgentError(ex.Message);
            }

            var reason = ack?["reasonCode"]?.GetValue<string>();
            if (IsTransientReason(reason) && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, MaxBackoff.TotalMilliseconds));
                continue;
            }

            return ValidateAck(ack);
        }
    }

    /// <summary>
    /// Sends a v4 command with <c>baseRevision</c> CAS retry (up to 4 stale retries, immediate retry with
    /// <c>revisionAtDecision</c> and fresh <c>commandId</c>) plus transient guard retry.
    /// </summary>
    public static async Task<JsonNode?> SendCasAsync(
        IAgentClient agent,
        JsonObject envelope,
        long baseRevision,
        CancellationToken ct = default,
        TimeSpan? transientDeadline = null,
        TimeSpan? initialBackoff = null)
    {
        envelope["baseRevision"] = Math.Max(0, baseRevision);

        var deadline = DateTimeOffset.UtcNow + (transientDeadline ?? DefaultTransientDeadline);
        var delay = initialBackoff ?? InitialBackoff;
        int staleRetries = 0;

        while (true)
        {
            JsonNode? ack;
            try
            {
                ack = await agent.SendCommandAsync(envelope, ct: ct).ConfigureAwait(false);
            }
            catch (HostRpcException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw HostRpcException.AgentError(ex.Message);
            }

            if (IsStaleAck(ack) && staleRetries < MaxStaleRetries)
            {
                staleRetries++;
                if (TryGetInt64(ack?["revisionAtDecision"], out var rev))
                {
                    envelope["baseRevision"] = Math.Max(0, rev);
                }
                envelope["commandId"] = FreshCommandId();
                continue;
            }

            var reason = ack?["reasonCode"]?.GetValue<string>();
            if (IsTransientReason(reason) && DateTimeOffset.UtcNow < deadline)
            {
                envelope["commandId"] = FreshCommandId();
                await Task.Delay(delay, ct).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, MaxBackoff.TotalMilliseconds));
                continue;
            }

            return ValidateAck(ack);
        }
    }

    public static JsonNode? ValidateAck(JsonNode? ack)
    {
        var status = ack?["status"]?.GetValue<string>();
        if (status is "accepted" or "noop" or "duplicate")
            return ack;

        var reason = ack?["reasonCode"]?.GetValue<string>() ?? "agent.command.rejected";
        var rawMsg = ack?["message"]?.GetValue<string>()
            ?? ack?["error"]?["message"]?.GetValue<string>()
            ?? ack?["reason"]?.GetValue<string>()
            ?? $"agent rejected command ({status ?? "unknown"}: {reason})";

        var humanized = HumanizeAgentMessage(rawMsg);
        throw HostRpcException.AgentRejected(humanized, reason, retryable: IsTransientReason(reason));
    }

    public static string HumanizeAgentMessage(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return raw;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('['))
        {
            var flattened = TryFlattenZodIssues(trimmed);
            if (!string.IsNullOrWhiteSpace(flattened))
                return $"参数校验失败：{flattened}";
        }

        return trimmed;
    }

    private static string? TryFlattenZodIssues(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            var parts = new List<string>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                string? msg = item.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(msg))
                    continue;

                string? pathStr = null;
                if (item.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.Array)
                {
                    var segs = new List<string>();
                    foreach (var s in p.EnumerateArray())
                    {
                        if (s.ValueKind == JsonValueKind.String) segs.Add(s.GetString()!);
                        else if (s.ValueKind == JsonValueKind.Number) segs.Add(s.GetRawText());
                    }
                    if (segs.Count > 0) pathStr = string.Join('.', segs);
                }

                parts.Add(pathStr is not null ? $"{pathStr}: {msg}" : msg);
            }

            return parts.Count > 0 ? string.Join("; ", parts) : null;
        }
        catch
        {
            return null;
        }
    }

    internal static bool TryGetInt64(JsonNode? node, out long value)
    {
        value = 0;
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<long>(out var l)) { value = l; return true; }
            if (jv.TryGetValue<int>(out var i)) { value = i; return true; }
            if (jv.TryGetValue<double>(out var d) && double.IsFinite(d)) { value = (long)d; return true; }
        }
        return false;
    }
}
