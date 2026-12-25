using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

public sealed record TaskPage(IReadOnlyList<TaskItem> Items, string? NextCursor, long Revision);

public interface ITaskService : IDisposable
{
    /// <summary><c>evt.task.index</c>: tasks-index writes (create/archive/delete/rename/group).</summary>
    event Action<TaskIndexChanged>? IndexChanged;

    Task<TaskPage> ListAsync(string? projectId = null, string? cursor = null, int limit = 50,
        CancellationToken ct = default);

    Task DeleteAsync(string taskId, string? workspacePath = null, CancellationToken ct = default);

    Task ArchiveAsync(string taskId, bool archived = true, string? workspacePath = null,
        CancellationToken ct = default);
}

public sealed class RpcTaskService : ITaskService
{
    private readonly RpcClient _rpc;
    private readonly IRpcLogger _log;
    private readonly IDisposable _indexSubscription;

    public RpcTaskService(RpcClient rpc, IRpcLogger? logger = null)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _log = logger ?? NullRpcLogger.Instance;
        _indexSubscription = _rpc.On(DomainProtocol.Events.TaskIndex, OnIndex);
    }

    public event Action<TaskIndexChanged>? IndexChanged;

    public async Task<TaskPage> ListAsync(string? projectId = null, string? cursor = null, int limit = 50,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new TaskListParams
        {
            ProjectId = projectId,
            Cursor = cursor,
            Limit = Math.Clamp(limit, 1, 200),
        });

        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.TaskList,
            parameters,
            ZCodeJson.Info<TaskListResult>(),
            ct: ct).ConfigureAwait(false);

        return new TaskPage(
            result.Items.Select(DtoMapping.ToTask).ToArray(),
            result.NextCursor,
            result.Revision);
    }

    public async Task DeleteAsync(string taskId, string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskId);
        var parameters = ZCodeJson.SerializeToElement(new TaskMutateParams
        {
            TaskId = taskId,
            WorkspacePath = workspacePath,
        });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.TaskDelete,
            parameters,
            ZCodeJson.Info<JsonElement>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task ArchiveAsync(string taskId, bool archived = true, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskId);
        var parameters = ZCodeJson.SerializeToElement(new TaskMutateParams
        {
            TaskId = taskId,
            WorkspacePath = workspacePath,
            Archived = archived,
        });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.TaskArchive,
            parameters,
            ZCodeJson.Info<JsonElement>(),
            ct: ct).ConfigureAwait(false);
    }

    private void OnIndex(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        TaskIndexParams? dto;
        try
        {
            dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<TaskIndexParams>());
        }
        catch (JsonException ex)
        {
            _log.Log(RpcLogLevel.Warning, "malformed evt.task.index ignored: " + ex.Message);
            return;
        }

        if (dto is null) return;
        IndexChanged?.Invoke(new TaskIndexChanged(dto.Revision, dto.ChangedTaskIds));
    }

    public void Dispose() => _indexSubscription.Dispose();
}
