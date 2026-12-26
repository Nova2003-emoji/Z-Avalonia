using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 3 <c>workspace.*</c> policy/preferences RPC handlers:
/// <c>workspace.updateDynamicWorkflowPolicy</c> and <c>workspace.updatePreferences</c>.
/// Mirrors <c>zcode-hostd/src/methods/workspace.rs</c>.
/// </summary>
public sealed class WorkspaceHandlers
{
    private readonly AgentSupervisor _supervisor;
    private readonly WorkspaceResolver _workspace;

    public WorkspaceHandlers(AgentSupervisor supervisor, WorkspaceResolver workspace)
    {
        _supervisor = supervisor;
        _workspace = workspace;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.WorkspaceUpdateDynamicWorkflowPolicy, HandleUpdateDynamicWorkflowPolicy);
        dispatcher.Register(DomainProtocol.Methods.WorkspaceUpdatePreferences, HandleUpdatePreferences);
    }

    private async ValueTask<byte[]> HandleUpdateDynamicWorkflowPolicy(JsonElement? p, CancellationToken ct)
    {
        var enabled = HostDatabase.GetBool(p, "enabled")
            ?? throw HostRpcException.InvalidParams("enabled (bool) is required");
        var mode = HostDatabase.GetTrimmedString(p, "mode");
        if (mode is not null && mode is not ("disabled" or "onDemand" or "alwaysOn"))
            throw HostRpcException.InvalidParams($"invalid dynamic workflow mode: {mode}");

        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["enabled"] = enabled,
        };
        if (mode is not null)
            req["mode"] = mode;

        var agentRes = await agent.RequestAsync("workspace/updateDynamicWorkflowPolicy", req, ct: ct).ConfigureAwait(false);
        var result = new JsonObject
        {
            ["enabled"] = enabled,
            ["mode"] = enabled && mode is not null ? JsonValue.Create(mode) : null,
            ["workspace"] = agentRes?["workspace"]?.DeepClone(),
        };
        return ModelHandlers.SerializeNode(result);
    }

    private async ValueTask<byte[]> HandleUpdatePreferences(JsonElement? p, CancellationToken ct)
    {
        var ws = _workspace.Resolve(p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
        var wsShape = CasCommandRunner.WorkspaceShape(ws);

        var applied = new JsonArray();
        var results = new JsonObject();

        var askAuto = HostDatabase.GetBool(p, "askUserQuestionAutoResolutionEnabled");
        if (askAuto.HasValue)
        {
            var r = await agent.RequestAsync("workspace/updateInteractionPreferences", new JsonObject
            {
                ["workspace"] = wsShape.DeepClone(),
                ["preferences"] = new JsonObject
                {
                    ["askUserQuestionAutoResolutionEnabled"] = askAuto.Value,
                },
            }, ct: ct).ConfigureAwait(false);
            results["interaction"] = r?.DeepClone();
            applied.Add((JsonNode)JsonValue.Create("interaction")!);
        }

        var fullRetention = HostDatabase.GetBool(p, "fullRetentionEnabled");
        if (fullRetention.HasValue)
        {
            var r = await agent.RequestAsync("workspace/updateModelIoPreferences", new JsonObject
            {
                ["workspace"] = wsShape.DeepClone(),
                ["preferences"] = new JsonObject
                {
                    ["fullRetentionEnabled"] = fullRetention.Value,
                },
            }, ct: ct).ConfigureAwait(false);
            results["modelIo"] = r?.DeepClone();
            applied.Add((JsonNode)JsonValue.Create("modelIo")!);
        }

        var offPeak = HostDatabase.GetBool(p, "offPeakToolEnabled");
        if (offPeak.HasValue)
        {
            var r = await agent.RequestAsync("workspace/updateOffPeakToolPolicy", new JsonObject
            {
                ["workspace"] = wsShape.DeepClone(),
                ["enabled"] = offPeak.Value,
            }, ct: ct).ConfigureAwait(false);
            results["offPeak"] = r?.DeepClone();
            applied.Add((JsonNode)JsonValue.Create("offPeak")!);
        }

        var dwfEnabled = HostDatabase.GetBool(p, "dynamicWorkflowEnabled");
        var dwfMode = HostDatabase.GetTrimmedString(p, "dynamicWorkflowMode");
        if (dwfMode is not null && dwfMode is not ("disabled" or "onDemand" or "alwaysOn"))
            throw HostRpcException.InvalidParams($"invalid dynamicWorkflowMode: {dwfMode}");

        if (dwfEnabled.HasValue)
        {
            var dwfReq = new JsonObject
            {
                ["workspace"] = wsShape.DeepClone(),
                ["enabled"] = dwfEnabled.Value,
            };
            if (dwfMode is not null)
                dwfReq["mode"] = dwfMode;
            var r = await agent.RequestAsync("workspace/updateDynamicWorkflowPolicy", dwfReq, ct: ct).ConfigureAwait(false);
            results["dynamicWorkflow"] = r?.DeepClone();
            applied.Add((JsonNode)JsonValue.Create("dynamicWorkflow")!);
        }

        JsonNode? replyLanguage = null;
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId");
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            try
            {
                var langRes = await agent.RequestAsync("session/readReplyLanguage", new JsonObject
                {
                    ["sessionId"] = sessionId,
                }, ct: ct).ConfigureAwait(false);
                replyLanguage = (langRes?["replyLanguage"] ?? langRes?["language"])?.DeepClone();
            }
            catch
            {
                // Best-effort.
            }
        }

        if (applied.Count == 0 && replyLanguage is null)
            throw HostRpcException.InvalidParams("at least one preference or sessionId is required");

        var response = new JsonObject
        {
            ["applied"] = applied,
            ["results"] = results,
            ["replyLanguage"] = replyLanguage,
        };
        return ModelHandlers.SerializeNode(response);
    }
}
