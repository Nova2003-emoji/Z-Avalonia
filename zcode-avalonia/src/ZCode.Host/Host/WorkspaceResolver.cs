using System.Text.Json;
using ZCode.Host.Storage;

namespace ZCode.Host.Host;

/// <summary>
/// Resolves a workspace path from RPC parameters (<c>workspacePath</c> -> <c>projectId</c> -> launch workspace),
/// matching <c>zcode-hostd/src/methods/mod.rs::workspace_from_params</c>.
/// </summary>
public sealed class WorkspaceResolver
{
    private readonly HostDatabase _db;
    private readonly string _launchWorkspace;

    public WorkspaceResolver(HostDatabase db, string? launchWorkspace = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _launchWorkspace = string.IsNullOrWhiteSpace(launchWorkspace)
            ? Environment.CurrentDirectory
            : launchWorkspace;
    }

    public string LaunchWorkspace => _launchWorkspace;

    public string Resolve(JsonElement? parameters)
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

            var primary = project.Roots.FirstOrDefault(r => r.IsPrimary)?.RootPath
                ?? (project.Roots.Count > 0 ? project.Roots[0].RootPath : null);
            if (string.IsNullOrWhiteSpace(primary))
                throw HostRpcException.InvalidParams($"project.primary-root-missing: {projectId}");

            return primary;
        }

        return _launchWorkspace;
    }
}
