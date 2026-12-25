using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Composer completion over Domain RPC v1: <c>commands.query</c> (the agent's <c>/</c> catalog and
/// command-status probes) and <c>mentions.query</c> (workspace files + skills + plugins). hostd
/// aggregates and ranks; this client only names the session so session-owned catalogs resolve.
/// </summary>
public interface ICommandsMentionsService
{
    /// <summary>Slash-command catalog for one session (empty until the session snapshot arrives).</summary>
    Task<CommandsQueryResult> QueryCommandsAsync(string? sessionId, string? query = null,
        int? limit = null, string? workspacePath = null, CancellationToken ct = default);

    /// <summary>
    /// Idempotency probe: ask the agent what happened to previously issued command ids.
    /// <paramref name="clock"/> is a latency probe and only valid for global (session-less) keys.
    /// </summary>
    Task<CommandsQueryResult> QueryCommandStatusAsync(IReadOnlyList<CommandKeyDto> keys,
        bool clock = false, string? workspacePath = null, CancellationToken ct = default);

    /// <summary><c>@</c> candidates: workspace files, skills and plugin references.</summary>
    Task<MentionsQueryResult> QueryMentionsAsync(string? sessionId, string query, int? limit = null,
        string? workspacePath = null, CancellationToken ct = default);
}

public sealed class RpcCommandsMentionsService(RpcClient rpc) : ICommandsMentionsService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<CommandsQueryResult> QueryCommandsAsync(string? sessionId, string? query = null,
        int? limit = null, string? workspacePath = null, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new CommandsQueryParams
        {
            SessionId = sessionId,
            Query = query,
            Limit = limit,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.CommandsQuery,
            parameters,
            ZCodeJson.Info<CommandsQueryResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<CommandsQueryResult> QueryCommandStatusAsync(IReadOnlyList<CommandKeyDto> keys,
        bool clock = false, string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0) throw new ArgumentException("at least one command key is required", nameof(keys));
        var parameters = ZCodeJson.SerializeToElement(new CommandsQueryParams
        {
            Commands = keys.ToArray(),
            Clock = clock ? true : null,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.CommandsQuery,
            parameters,
            ZCodeJson.Info<CommandsQueryResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<MentionsQueryResult> QueryMentionsAsync(string? sessionId, string query,
        int? limit = null, string? workspacePath = null, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new MentionsQueryParams
        {
            SessionId = sessionId,
            Query = query ?? string.Empty,
            Limit = limit,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.MentionsQuery,
            parameters,
            ZCodeJson.Info<MentionsQueryResult>(),
            ct: ct).ConfigureAwait(false);
    }
}
