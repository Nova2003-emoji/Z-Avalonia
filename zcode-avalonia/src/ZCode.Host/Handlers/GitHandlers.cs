using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.SystemIo;

namespace ZCode.Host.Handlers;

/// <summary>
/// Handles <c>git.*</c> Domain RPC v1 methods:
/// <c>git.status</c>, <c>git.changes</c>, <c>git.diff</c>, <c>git.stage</c>,
/// <c>git.unstage</c>, <c>git.discard</c>, <c>git.commit</c>, <c>git.branches</c>,
/// and <c>git.generateCommitMessage</c>.
/// </summary>
public sealed class GitHandlers
{
    private readonly GitEngine _git;
    private readonly AgentSupervisor _supervisor;
    private readonly ModelHandlers _modelHandlers;
    private readonly WorkspaceResolver _workspace;
    private long _gitRevision = 1;

    public GitHandlers(
        GitEngine git,
        AgentSupervisor supervisor,
        ModelHandlers modelHandlers,
        WorkspaceResolver workspace)
    {
        _git = git;
        _supervisor = supervisor;
        _modelHandlers = modelHandlers;
        _workspace = workspace;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.GitStatus, HandleStatusAsync);
        dispatcher.Register(DomainProtocol.Methods.GitChanges, HandleStatusAsync);
        dispatcher.Register(DomainProtocol.Methods.GitDiff, HandleDiffAsync);
        dispatcher.Register(DomainProtocol.Methods.GitStage, HandleStageAsync);
        dispatcher.Register(DomainProtocol.Methods.GitUnstage, HandleUnstageAsync);
        dispatcher.Register(DomainProtocol.Methods.GitDiscard, HandleDiscardAsync);
        dispatcher.Register(DomainProtocol.Methods.GitCommit, HandleCommitAsync);
        dispatcher.Register(DomainProtocol.Methods.GitBranches, HandleBranchesAsync);
        dispatcher.Register(DomainProtocol.Methods.GitGenerateCommitMessage, HandleGenerateCommitMessageAsync);
    }

    private async ValueTask<byte[]> HandleStatusAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var (status, changes) = await _git.GetStatusAndChangesAsync(ws, ct).ConfigureAwait(false);
        var rev = Interlocked.Read(ref _gitRevision);

        var changesArr = new JsonArray();
        foreach (var c in changes)
            changesArr.Add((JsonNode)ToChangeJson(c));

        var result = new JsonObject
        {
            ["status"] = ToStatusJson(status),
            ["changes"] = changesArr,
            ["revision"] = rev,
        };
        return ModelHandlers.SerializeNode(result);
    }

    private async ValueTask<byte[]> HandleDiffAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var path = ReadString(parameters, "path");
        if (string.IsNullOrEmpty(path))
            throw HostRpcException.InvalidParams("path is required");
        bool staged = ReadBool(parameters, "staged", defaultValue: false);

        var diff = await _git.GetDiffAsync(ws, path, staged, ct).ConfigureAwait(false);
        var obj = new JsonObject
        {
            ["path"] = diff.Path,
            ["availability"] = diff.Availability,
            ["truncated"] = diff.Truncated,
        };
        if (diff.Patch is not null)
            obj["patch"] = diff.Patch;
        if (diff.Summary is not null)
            obj["summary"] = diff.Summary;

        return ModelHandlers.SerializeNode(obj);
    }

    private async ValueTask<byte[]> HandleStageAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var paths = ReadPaths(parameters);
        if (paths.Count == 0)
            throw HostRpcException.InvalidParams("paths is required");

        await _git.StagePathsAsync(ws, paths, ct).ConfigureAwait(false);
        var rev = Interlocked.Increment(ref _gitRevision);
        return ModelHandlers.SerializeNode(new JsonObject { ["ok"] = true, ["revision"] = rev });
    }

    private async ValueTask<byte[]> HandleUnstageAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var paths = ReadPaths(parameters);
        if (paths.Count == 0)
            throw HostRpcException.InvalidParams("paths is required");

        await _git.UnstagePathsAsync(ws, paths, ct).ConfigureAwait(false);
        var rev = Interlocked.Increment(ref _gitRevision);
        return ModelHandlers.SerializeNode(new JsonObject { ["ok"] = true, ["revision"] = rev });
    }

    private async ValueTask<byte[]> HandleDiscardAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var paths = ReadPaths(parameters);
        if (paths.Count == 0)
            throw HostRpcException.InvalidParams("paths is required");
        bool staged = ReadBool(parameters, "staged", defaultValue: false);

        await _git.DiscardPathsAsync(ws, paths, staged, ct).ConfigureAwait(false);
        var rev = Interlocked.Increment(ref _gitRevision);
        return ModelHandlers.SerializeNode(new JsonObject { ["ok"] = true, ["revision"] = rev });
    }

    private async ValueTask<byte[]> HandleCommitAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var message = ReadString(parameters, "message");
        if (string.IsNullOrEmpty(message))
            throw HostRpcException.InvalidParams("message is required");
        var paths = ReadPaths(parameters);
        bool stagedOnly = ReadBool(parameters, "stagedOnly", defaultValue: false);

        var commit = await _git.CommitAsync(ws, message, paths.Count > 0 ? paths : null, stagedOnly, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _gitRevision);

        var obj = new JsonObject
        {
            ["commitHash"] = commit.CommitHash,
            ["status"] = ToStatusJson(commit.Status),
            ["message"] = commit.Message,
        };
        return ModelHandlers.SerializeNode(obj);
    }

    private async ValueTask<byte[]> HandleBranchesAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var (headRefType, currentBranch, branches) = await _git.GetLocalBranchesAsync(ws, ct).ConfigureAwait(false);

        var arr = new JsonArray();
        foreach (var b in branches)
        {
            var bo = new JsonObject
            {
                ["name"] = b.Name,
                ["isCurrent"] = b.IsCurrent,
            };
            if (b.UpstreamName is not null)
                bo["upstreamName"] = b.UpstreamName;
            if (b.CommitHash is not null)
                bo["commitHash"] = b.CommitHash;
            if (b.CommitTimestampMs.HasValue)
                bo["commitTimestampMs"] = b.CommitTimestampMs.Value;
            arr.Add((JsonNode)bo);
        }

        var obj = new JsonObject
        {
            ["headRefType"] = headRefType,
            ["branches"] = arr,
        };
        if (currentBranch is not null)
            obj["currentBranchName"] = currentBranch;

        return ModelHandlers.SerializeNode(obj);
    }

    private async ValueTask<byte[]> HandleGenerateCommitMessageAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        bool includeUnstaged = ReadBool(parameters, "includeUnstaged", defaultValue: true);
        var locale = ReadString(parameters, "locale");

        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var effectiveSelection = _modelHandlers.DefaultModelSelection(agent);
        if (effectiveSelection is null)
            throw HostRpcException.AgentUnavailable("No effective model selection available for commit message generation.");

        var wsKey = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(ws));
        var result = await _git.GenerateCommitMessageAsync(ws, includeUnstaged, locale, agent, effectiveSelection, wsKey, ct).ConfigureAwait(false);

        var obj = new JsonObject
        {
            ["message"] = result.Message,
        };
        if (!string.IsNullOrEmpty(result.ProviderId))
            obj["providerId"] = result.ProviderId;
        if (!string.IsNullOrEmpty(result.Model))
            obj["model"] = result.Model;

        return ModelHandlers.SerializeNode(obj);
    }

    private static JsonObject ToStatusJson(GitStatusInfo s)
    {
        var obj = new JsonObject
        {
            ["workspacePath"] = s.WorkspacePath,
            ["repoRoot"] = s.RepoRoot,
            ["headRefType"] = s.HeadRefType,
            ["ahead"] = s.Ahead,
            ["behind"] = s.Behind,
            ["isDirty"] = s.IsDirty,
            ["isGitAvailable"] = s.IsGitAvailable,
            ["isRepository"] = s.IsRepository,
        };
        if (s.BranchName is not null)
            obj["branchName"] = s.BranchName;
        if (s.TrackingBranchName is not null)
            obj["trackingBranchName"] = s.TrackingBranchName;
        return obj;
    }

    private static JsonObject ToChangeJson(GitChangeInfo c) => new()
    {
        ["path"] = c.Path,
        ["repoRelativePath"] = c.RepoRelativePath,
        ["section"] = c.Section,
        ["kind"] = c.Kind,
        ["x"] = c.X,
        ["y"] = c.Y,
        ["added"] = c.Added,
        ["removed"] = c.Removed,
        ["isStaged"] = c.IsStaged,
        ["isUntracked"] = c.IsUntracked,
        ["isConflicted"] = c.IsConflicted,
    };

    private static List<string> ReadPaths(JsonElement? parameters)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (parameters is not { ValueKind: JsonValueKind.Object } obj)
            return list;

        if (obj.TryGetProperty("paths", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s) && seen.Add(s))
                        list.Add(s);
                }
            }
        }

        if (obj.TryGetProperty("path", out var single) && single.ValueKind == JsonValueKind.String)
        {
            var s = single.GetString()?.Trim();
            if (!string.IsNullOrEmpty(s) && seen.Add(s))
                list.Add(s);
        }

        return list;
    }

    private static string? ReadString(JsonElement? parameters, string name)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString()?.Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }
        return null;
    }

    private static bool ReadBool(JsonElement? parameters, string name, bool defaultValue)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty(name, out var prop)
            && prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return prop.GetBoolean();
        }
        return defaultValue;
    }
}
