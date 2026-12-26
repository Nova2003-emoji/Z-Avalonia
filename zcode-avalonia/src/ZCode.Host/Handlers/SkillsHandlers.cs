using System.Text.Json;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 4 <c>skills.*</c> RPC handlers:
/// <c>skills.list</c>, <c>skills.read</c>, <c>skills.save</c>, <c>skills.delete</c>, <c>skills.setEnabled</c>.
/// Mirrors <c>zcode-hostd/src/methods/skills.rs</c>.
/// </summary>
public sealed class SkillsHandlers
{
    private readonly SkillsStore _store;
    private readonly WorkspaceResolver _workspace;

    public SkillsHandlers(SkillsStore store, WorkspaceResolver workspace)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.SkillsList, HandleList);
        dispatcher.Register(DomainProtocol.Methods.SkillsRead, HandleRead);
        dispatcher.Register(DomainProtocol.Methods.SkillsSave, HandleSave);
        dispatcher.Register(DomainProtocol.Methods.SkillsDelete, HandleDelete);
        dispatcher.Register(DomainProtocol.Methods.SkillsSetEnabled, HandleSetEnabled);
    }

    private ValueTask<byte[]> HandleList(JsonElement? p, CancellationToken ct)
    {
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;
        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.ListSkills(ws)));
    }

    private ValueTask<byte[]> HandleRead(JsonElement? p, CancellationToken ct)
    {
        var skillId = HostDatabase.GetTrimmedString(p, "skillId")
            ?? throw HostRpcException.InvalidParams("skillId is required");
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;
        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.ReadSkill(ws, skillId)));
    }

    private ValueTask<byte[]> HandleSave(JsonElement? p, CancellationToken ct)
    {
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;
        var skillId = HostDatabase.GetTrimmedString(p, "skillId");
        var name = HostDatabase.GetTrimmedString(p, "name");
        var scope = HostDatabase.GetTrimmedString(p, "scope");
        string? content = null;
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("content", out var cProp) && cProp.ValueKind == JsonValueKind.String)
        {
            content = cProp.GetString();
        }
        var description = HostDatabase.GetTrimmedString(p, "description");
        string? body = null;
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("body", out var bProp) && bProp.ValueKind == JsonValueKind.String)
        {
            body = bProp.GetString();
        }

        return ValueTask.FromResult(ModelHandlers.SerializeNode(
            _store.SaveSkill(ws, skillId, name, scope, content, description, body)));
    }

    private ValueTask<byte[]> HandleDelete(JsonElement? p, CancellationToken ct)
    {
        var skillId = HostDatabase.GetTrimmedString(p, "skillId")
            ?? throw HostRpcException.InvalidParams("skillId is required");
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;
        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.DeleteSkill(ws, skillId)));
    }

    private ValueTask<byte[]> HandleSetEnabled(JsonElement? p, CancellationToken ct)
    {
        var skillId = HostDatabase.GetTrimmedString(p, "skillId")
            ?? throw HostRpcException.InvalidParams("skillId is required");
        var enabled = HostDatabase.GetBool(p, "enabled")
            ?? throw HostRpcException.InvalidParams("enabled (bool) is required");
        var ws = HostDatabase.GetTrimmedString(p, "workspacePath") ?? _workspace.LaunchWorkspace;
        return ValueTask.FromResult(ModelHandlers.SerializeNode(_store.SetSkillEnabled(ws, skillId, enabled)));
    }
}
