using System.Text.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

public sealed class ProjectTreeErrorTests
{
    [Fact]
    public async Task Malformed_project_payload_sets_error_and_logs_instead_of_looking_empty()
    {
        var logger = new RecordingLogger();
        var tree = new ProjectTreeViewModel(
            new ThrowingProjectService(new JsonException("roots must be an array")),
            logger);

        await tree.LoadAsync();

        Assert.Empty(tree.Projects);
        Assert.False(string.IsNullOrWhiteSpace(tree.Error));
        Assert.Contains("roots must be an array", tree.Error);
        Assert.Contains(logger.Messages, message => message.Contains("project.list failed", StringComparison.Ordinal));
        Assert.False(tree.IsLoading);
    }

    private sealed class ThrowingProjectService(Exception error) : IProjectService
    {
        public Task<IReadOnlyList<Project>> ListAsync(CancellationToken ct = default) =>
            Task.FromException<IReadOnlyList<Project>>(error);

        public Task<Project> CreateAsync(string name, IReadOnlyList<string> roots,
            CancellationToken ct = default) => Task.FromException<Project>(error);

        public Task<ProjectTree> GetTreeAsync(string projectId, CancellationToken ct = default) =>
            Task.FromResult(new ProjectTree(projectId, []));

        public Task DeleteAsync(string projectId, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<ProjectSetIconResult> SetIconAsync(string projectId, string? icon,
            CancellationToken ct = default) =>
            Task.FromResult(new ProjectSetIconResult { ProjectId = projectId, Icon = icon });

        public Task<ProjectIconsResult> GetIconsAsync(CancellationToken ct = default) =>
            Task.FromResult(new ProjectIconsResult());
    }

    private sealed class RecordingLogger : IRpcLogger
    {
        public List<string> Messages { get; } = [];

        public void Log(RpcLogLevel level, string message, Exception? error = null) =>
            Messages.Add(message);
    }
}
