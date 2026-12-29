using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Git panel data over Domain RPC v1 (<c>git.*</c>). Every shape is normalized by hostd from the
/// audited <c>zcode_core::git</c> module; the client never shells out to <c>git</c>.
/// </summary>
public interface IGitService
{
    Task<GitRepoStatus> GetStatusAsync(string? workspacePath = null, CancellationToken ct = default);

    Task<GitDiff> GetDiffAsync(string path, bool staged, string? workspacePath = null, CancellationToken ct = default);

    Task StageAsync(IReadOnlyList<string> paths, string? workspacePath = null, CancellationToken ct = default);

    Task UnstageAsync(IReadOnlyList<string> paths, string? workspacePath = null, CancellationToken ct = default);

    Task DiscardAsync(IReadOnlyList<string> paths, bool staged, string? workspacePath = null, CancellationToken ct = default);

    Task<GitCommitReceipt> CommitAsync(string message, IReadOnlyList<string>? paths = null,
        bool stagedOnly = false, string? workspacePath = null, CancellationToken ct = default);

    Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string? workspacePath = null, CancellationToken ct = default);

    Task<string> GenerateCommitMessageAsync(string? workspacePath = null, string? locale = null,
        bool includeUnstaged = true, CancellationToken ct = default);
}

public sealed class RpcGitService(RpcClient rpc) : IGitService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<GitRepoStatus> GetStatusAsync(string? workspacePath = null, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new GitStatusParams { WorkspacePath = workspacePath });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.GitStatus,
            parameters,
            ZCodeJson.Info<GitStatusResult>(),
            ct: ct).ConfigureAwait(false);
        return DtoMapping.ToGitStatus(result);
    }

    public async Task<GitDiff> GetDiffAsync(string path, bool staged, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var parameters = ZCodeJson.SerializeToElement(new GitDiffParams
        {
            Path = path,
            Staged = staged,
            WorkspacePath = workspacePath,
        });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.GitDiff,
            parameters,
            ZCodeJson.Info<GitDiffResult>(),
            ct: ct).ConfigureAwait(false);
        return new GitDiff(result.Path, result.Availability, result.Patch, result.Summary, result.Truncated);
    }

    public Task StageAsync(IReadOnlyList<string> paths, string? workspacePath = null, CancellationToken ct = default) =>
        WriteAsync(DomainProtocol.Methods.GitStage, paths, staged: false, workspacePath, ct);

    public Task UnstageAsync(IReadOnlyList<string> paths, string? workspacePath = null, CancellationToken ct = default) =>
        WriteAsync(DomainProtocol.Methods.GitUnstage, paths, staged: false, workspacePath, ct);

    public Task DiscardAsync(IReadOnlyList<string> paths, bool staged, string? workspacePath = null,
        CancellationToken ct = default) =>
        WriteAsync(DomainProtocol.Methods.GitDiscard, paths, staged, workspacePath, ct);

    public async Task<GitCommitReceipt> CommitAsync(string message, IReadOnlyList<string>? paths = null,
        bool stagedOnly = false, string? workspacePath = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(message)) throw new ArgumentException("message is required", nameof(message));

        var parameters = ZCodeJson.SerializeToElement(new GitCommitParams
        {
            Message = message.Trim(),
            Paths = paths is { Count: > 0 } ? paths.ToArray() : null,
            StagedOnly = stagedOnly,
            WorkspacePath = workspacePath,
        });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.GitCommit,
            parameters,
            ZCodeJson.Info<GitCommitResult>(),
            TimeSpan.FromMinutes(2),
            ct).ConfigureAwait(false);
        return new GitCommitReceipt(result.CommitHash, result.Message, DtoMapping.ToGitStatus(
            new GitStatusResult { Status = result.Status }));
    }

    public async Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string? workspacePath = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new GitBranchesParams { WorkspacePath = workspacePath });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.GitBranches,
            parameters,
            ZCodeJson.Info<GitBranchesResult>(),
            ct: ct).ConfigureAwait(false);
        return result.Branches
            .Select(branch => new GitBranch(branch.Name, branch.IsCurrent, branch.UpstreamName))
            .ToArray();
    }

    public async Task<string> GenerateCommitMessageAsync(string? workspacePath = null, string? locale = null,
        bool includeUnstaged = true, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new GitCommitMessageParams
        {
            WorkspacePath = workspacePath,
            IncludeUnstaged = includeUnstaged,
            Locale = locale,
        });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.GitGenerateCommitMessage,
            parameters,
            ZCodeJson.Info<GitCommitMessageResult>(),
            TimeSpan.FromMinutes(3),
            ct).ConfigureAwait(false);
        return result.Message;
    }

    private async Task WriteAsync(string method, IReadOnlyList<string> paths, bool staged,
        string? workspacePath, CancellationToken ct)
    {
        if (paths.Count == 0) throw new ArgumentException("paths must not be empty", nameof(paths));

        var parameters = ZCodeJson.SerializeToElement(new GitPathsParams
        {
            Paths = paths.ToArray(),
            Staged = staged,
            WorkspacePath = workspacePath,
        });
        await _rpc.RequestAsync(
            method,
            parameters,
            ZCodeJson.Info<AckResult>(),
            ct: ct).ConfigureAwait(false);
    }
}
