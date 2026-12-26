using System.Collections.Concurrent;
using System.Text.Json;
using ZCode.Host.Storage;

namespace ZCode.Host.Host;

public sealed record SessionWorkspaceBinding(string WorkspacePath, string? ProjectId = null);

/// <summary>
/// Resolves a workspace path from RPC parameters (<c>workspacePath</c> -> <c>projectId</c> -> launch workspace)
/// and maintains authoritative <c>sessionId -&gt; workspacePath</c> bindings backed by <see cref="HostDatabase"/>.
/// Session-scoped RPCs never silently fall back to <see cref="LaunchWorkspace"/>.
/// </summary>
public sealed class WorkspaceResolver
{
    private readonly HostDatabase _db;
    private readonly string _launchWorkspace;
    private readonly ConcurrentDictionary<string, SessionWorkspaceBinding> _bindings = new(StringComparer.Ordinal);

    public WorkspaceResolver(HostDatabase db, string? launchWorkspace = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _launchWorkspace = string.IsNullOrWhiteSpace(launchWorkspace)
            ? Environment.CurrentDirectory
            : launchWorkspace;
    }

    public string LaunchWorkspace => _launchWorkspace;

    public void BindSession(string sessionId, string workspacePath, string? projectId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(workspacePath))
            return;

        var sid = sessionId.Trim();
        var ws = workspacePath.Trim();
        var pid = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();

        _bindings.AddOrUpdate(
            sid,
            _ => new SessionWorkspaceBinding(ws, pid),
            (_, existing) => new SessionWorkspaceBinding(ws, pid ?? existing.ProjectId));
    }

    public void UnbindSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return;

        _bindings.TryRemove(sessionId.Trim(), out _);
    }

    public bool TryGetBoundSession(string sessionId, out SessionWorkspaceBinding? binding)
    {
        binding = null;
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        var sid = sessionId.Trim();
        if (_bindings.TryGetValue(sid, out var cached))
        {
            binding = cached;
            return true;
        }

        var meta = _db.GetTaskMeta(sid);
        if (meta is not null && !string.IsNullOrWhiteSpace(meta.WorkspacePath))
        {
            binding = new SessionWorkspaceBinding(meta.WorkspacePath.Trim(), meta.ProjectId);
            _bindings[sid] = binding;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Updates cached session bindings after a project is saved.
    /// Display-name-only updates and root edits that preserve a session's bound path leave that
    /// binding intact; if a session's bound directory was explicitly removed from the project's
    /// roots, the stale cache entry is evicted rather than silently redirecting to primary root.
    /// </summary>
    public void OnProjectRootsUpdated(string projectId, IReadOnlyList<string> validRoots)
    {
        if (string.IsNullOrWhiteSpace(projectId) || validRoots is null || validRoots.Count == 0)
            return;

        foreach (var kv in _bindings)
        {
            if (!string.Equals(kv.Value.ProjectId, projectId, StringComparison.Ordinal))
                continue;

            bool stillValid = false;
            for (int i = 0; i < validRoots.Count; i++)
            {
                if (ZCodePaths.SamePath(kv.Value.WorkspacePath, validRoots[i]))
                {
                    stillValid = true;
                    break;
                }
            }

            if (!stillValid)
            {
                _bindings.TryRemove(kv.Key, out _);
            }
        }
    }

    public string? ResolveExplicitWorkspace(JsonElement? parameters)
    {
        var wsPath = HostDatabase.GetTrimmedString(parameters, "workspacePath");
        if (wsPath is not null)
            return wsPath;

        var projectId = HostDatabase.GetTrimmedString(parameters, "projectId");
        if (projectId is not null)
        {
            if (projectId.StartsWith("host-local-", StringComparison.Ordinal))
                return _launchWorkspace;

            var project = _db.GetProject(projectId)
                ?? throw HostRpcException.InvalidParams($"project.not-found: {projectId}");

            if (project.Deleted)
                throw HostRpcException.InvalidParams($"project.deleted: {projectId}. Please re-select a project.");

            var primary = project.Roots.FirstOrDefault(r => r.IsPrimary)?.RootPath
                ?? (project.Roots.Count > 0 ? project.Roots[0].RootPath : null);
            if (string.IsNullOrWhiteSpace(primary))
                throw HostRpcException.InvalidParams($"project.primary-root-missing: {projectId}");

            return primary;
        }

        return null;
    }

    /// <summary>
    /// Resolves a workspace path for non-session operations (falls back to <see cref="LaunchWorkspace"/>).
    /// </summary>
    public string Resolve(JsonElement? parameters) =>
        ResolveExplicitWorkspace(parameters) ?? _launchWorkspace;

    /// <summary>
    /// Authoritative resolution for session-scoped operations:
    /// in-memory binding -&gt; <see cref="HostDatabase"/> recovery -&gt; explicit workspace if unbound.
    /// Detects conflicts between explicit workspace/project and the session's bound workspace,
    /// validates the bound workspace directory still exists (falling back to the project's updated primary root if present),
    /// and never silently falls back to <see cref="LaunchWorkspace"/>.
    /// </summary>
    public string ResolveForSession(string sessionId, JsonElement? parameters, bool bindIfUnbound = true)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw HostRpcException.InvalidParams("sessionId is required");

        var sid = sessionId.Trim();
        var explicitWs = ResolveExplicitWorkspace(parameters);
        var explicitProjectId = HostDatabase.GetTrimmedString(parameters, "projectId");

        if (TryGetBoundSession(sid, out var binding) && binding is not null)
        {
            var boundWs = binding.WorkspacePath;

            // Check whether the owning project explicitly removed this directory from its roots.
            if (!string.IsNullOrWhiteSpace(binding.ProjectId))
            {
                var project = _db.GetProject(binding.ProjectId);
                if (project is not null && !project.Deleted && project.Roots.Count > 0)
                {
                    bool boundStillInProject = project.Roots.Any(r => ZCodePaths.SamePath(r.RootPath, boundWs));
                    if (!boundStillInProject)
                    {
                        // User explicitly confirmed a replacement directory belonging to the project -> sync DB & cache.
                        if (explicitWs is not null &&
                            project.Roots.Any(r => ZCodePaths.SamePath(r.RootPath, explicitWs)) &&
                            Directory.Exists(explicitWs))
                        {
                            boundWs = explicitWs.Trim();
                            _bindings[sid] = binding with { WorkspacePath = boundWs };
                            var existingMeta = _db.GetTaskMeta(sid);
                            if (existingMeta is not null)
                            {
                                var updJson = new System.Text.Json.Nodes.JsonObject
                                {
                                    ["taskId"] = sid,
                                    ["projectId"] = binding.ProjectId,
                                    ["workspacePath"] = boundWs,
                                }.ToJsonString();
                                using var upd = JsonDocument.Parse(updJson);
                                _db.UpsertTask(upd.RootElement);
                            }
                        }
                        else
                        {
                            throw HostRpcException.InvalidParams(
                                $"workspace.removed-from-project: workspace directory '{boundWs}' for session '{sid}' was removed from project '{binding.ProjectId}'. Please re-select a project directory.");
                        }
                    }
                }
            }

            if (explicitWs is not null && !ZCodePaths.SamePath(boundWs, explicitWs))
            {
                throw HostRpcException.InvalidParams(
                    $"session.workspace-conflict: session '{sid}' is bound to '{boundWs}', not '{explicitWs}'. Please re-select the project.");
            }

            if (!Directory.Exists(boundWs))
            {
                throw HostRpcException.InvalidParams(
                    $"workspace.missing: workspace directory '{boundWs}' for session '{sid}' no longer exists. Please re-select the project.");
            }

            return boundWs;
        }

        if (explicitWs is not null)
        {
            if (!Directory.Exists(explicitWs))
            {
                throw HostRpcException.InvalidParams(
                    $"workspace.missing: workspace directory '{explicitWs}' for session '{sid}' does not exist. Please re-select the project.");
            }

            if (bindIfUnbound)
                BindSession(sid, explicitWs, explicitProjectId);

            return explicitWs;
        }

        throw HostRpcException.InvalidParams(
            $"session.workspace-unbound: session '{sid}' has no bound workspace. Please re-select the project.");
    }
}
