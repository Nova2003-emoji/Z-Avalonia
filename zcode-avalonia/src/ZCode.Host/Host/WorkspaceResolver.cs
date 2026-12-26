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

    public void OnProjectRootChanged(string projectId, string? newPrimaryRoot)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(newPrimaryRoot))
            return;

        var normalizedRoot = newPrimaryRoot.Trim();
        foreach (var kv in _bindings)
        {
            if (string.Equals(kv.Value.ProjectId, projectId, StringComparison.Ordinal)
                && !ZCodePaths.SamePath(kv.Value.WorkspacePath, normalizedRoot))
            {
                _bindings[kv.Key] = kv.Value with { WorkspacePath = normalizedRoot };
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

            // If the bound path no longer exists, check whether the owning project's primary root moved.
            if (!Directory.Exists(boundWs) && !string.IsNullOrWhiteSpace(binding.ProjectId))
            {
                var project = _db.GetProject(binding.ProjectId);
                if (project is not null && !project.Deleted)
                {
                    var currentPrimary = project.Roots.FirstOrDefault(r => r.IsPrimary)?.RootPath
                        ?? (project.Roots.Count > 0 ? project.Roots[0].RootPath : null);
                    if (!string.IsNullOrWhiteSpace(currentPrimary) && Directory.Exists(currentPrimary))
                    {
                        boundWs = currentPrimary.Trim();
                        _bindings[sid] = binding with { WorkspacePath = boundWs };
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
