using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>One <c>evt.fs.changed</c> notification from a workspace watcher.</summary>
public sealed record FsChange(string WatchId, string DirPath, string? ChangedPath, string[] Paths);

/// <summary>
/// Workspace filesystem over Domain RPC v1 (<c>fs.*</c>).
/// <para>
/// Every path is resolved by hostd inside the active workspace; the client never touches the
/// disk directly, so preview/save cannot escape the project. Watchers push
/// <c>evt.fs.changed</c> and are released by <c>fs.unwatch</c> or <c>host.shutdown</c>.
/// </para>
/// </summary>
public interface IFsService : IDisposable
{
    event Action<FsChange>? Changed;

    Task<FsListResult> ListAsync(string? path = null, int depth = 1,
        string? workspacePath = null, CancellationToken ct = default);

    Task<FsReadResult> ReadAsync(string path, long? maxBytes = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<FsWriteResult> WriteAsync(string path, string content,
        string? workspacePath = null, CancellationToken ct = default);

    Task<FsSearchResult> SearchAsync(string query, string mode = "content", string? path = null,
        int limit = 200, bool caseSensitive = false, string? workspacePath = null,
        CancellationToken ct = default);

    Task<FsWatchResult> WatchAsync(string? path = null, bool recursive = true,
        string? workspacePath = null, CancellationToken ct = default);

    Task UnwatchAsync(string watchId, CancellationToken ct = default);
}

public sealed class RpcFsService : IFsService
{
    private readonly RpcClient _rpc;
    private readonly IDisposable _subscription;

    public RpcFsService(RpcClient rpc)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _subscription = _rpc.On(DomainProtocol.Events.FsChanged, OnChanged);
    }

    public event Action<FsChange>? Changed;

    public async Task<FsListResult> ListAsync(string? path = null, int depth = 1,
        string? workspacePath = null, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new FsListParams
        {
            Path = path,
            Depth = depth,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.FsList,
            parameters,
            ZCodeJson.Info<FsListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<FsReadResult> ReadAsync(string path, long? maxBytes = null,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var parameters = ZCodeJson.SerializeToElement(new FsReadParams
        {
            Path = path,
            MaxBytes = maxBytes,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.FsRead,
            parameters,
            ZCodeJson.Info<FsReadResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<FsWriteResult> WriteAsync(string path, string content,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var parameters = ZCodeJson.SerializeToElement(new FsWriteParams
        {
            Path = path,
            Content = content ?? string.Empty,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.FsWrite,
            parameters,
            ZCodeJson.Info<FsWriteResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<FsSearchResult> SearchAsync(string query, string mode = "content",
        string? path = null, int limit = 200, bool caseSensitive = false,
        string? workspacePath = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("query is required", nameof(query));
        var parameters = ZCodeJson.SerializeToElement(new FsSearchParams
        {
            Query = query.Trim(),
            Mode = mode == "file" ? "file" : "content",
            Path = path,
            Limit = Math.Clamp(limit, 1, 1000),
            CaseSensitive = caseSensitive,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.FsSearch,
            parameters,
            ZCodeJson.Info<FsSearchResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<FsWatchResult> WatchAsync(string? path = null, bool recursive = true,
        string? workspacePath = null, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new FsWatchParams
        {
            Path = path,
            Recursive = recursive,
            WorkspacePath = workspacePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.FsWatch,
            parameters,
            ZCodeJson.Info<FsWatchResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task UnwatchAsync(string watchId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(watchId);
        var parameters = ZCodeJson.SerializeToElement(new FsUnwatchParams { WatchId = watchId });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.FsUnwatch,
            parameters,
            ZCodeJson.Info<AckResult>(),
            ct: ct).ConfigureAwait(false);
    }

    private void OnChanged(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        var dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<FsChangedParams>());
        if (dto is null || string.IsNullOrEmpty(dto.WatchId)) return;
        Changed?.Invoke(new FsChange(
            dto.WatchId,
            dto.DirPath ?? string.Empty,
            dto.ChangedPath,
            dto.Paths ?? []));
    }

    public void Dispose() => _subscription.Dispose();
}
