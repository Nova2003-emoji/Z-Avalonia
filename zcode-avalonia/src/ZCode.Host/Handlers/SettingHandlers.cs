using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers <c>setting.get</c>, <c>setting.update</c>, <c>setting.getUserInstructions</c>,
/// and <c>setting.saveUserInstructions</c>.
/// </summary>
public sealed class SettingHandlers
{
    private readonly SettingsStore _store;

    public SettingHandlers(SettingsStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.SettingGet, HandleGet);
        dispatcher.Register(DomainProtocol.Methods.SettingUpdate, HandleUpdate);
        dispatcher.Register(DomainProtocol.Methods.SettingGetUserInstructions, HandleGetUserInstructions);
        dispatcher.Register(DomainProtocol.Methods.SettingSaveUserInstructions, HandleSaveUserInstructions);
    }

    private ValueTask<byte[]> HandleGet(JsonElement? p, CancellationToken ct)
    {
        var settings = _store.ReadSettings();
        return ValueTask.FromResult(BuildSettingResult(settings, _store.Revision));
    }

    private ValueTask<byte[]> HandleUpdate(JsonElement? p, CancellationToken ct)
    {
        if (p is not { ValueKind: JsonValueKind.Object } obj)
            throw HostRpcException.InvalidParams("patch must be an object");

        JsonElement patchElem;
        if (obj.TryGetProperty("patch", out var explicitPatch))
        {
            if (explicitPatch.ValueKind != JsonValueKind.Object)
                throw HostRpcException.InvalidParams("patch must be an object");
            patchElem = explicitPatch;
        }
        else
        {
            // Convenience fallback: strip transport-only keys workspacePath and projectId.
            var stripped = new JsonObject();
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name is "workspacePath" or "projectId") continue;
                stripped[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
            }
            using var doc = JsonDocument.Parse(stripped.ToJsonString());
            var updatedFallback = _store.UpdateSettings(doc.RootElement);
            return ValueTask.FromResult(BuildSettingResult(updatedFallback, _store.Revision));
        }

        var updated = _store.UpdateSettings(patchElem);
        return ValueTask.FromResult(BuildSettingResult(updated, _store.Revision));
    }

    private ValueTask<byte[]> HandleGetUserInstructions(JsonElement? p, CancellationToken ct)
    {
        var (content, path, exists) = _store.GetUserInstructions();
        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteString("content", content);
            w.WriteString("path", path);
            w.WriteBoolean("exists", exists);
        });
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleSaveUserInstructions(JsonElement? p, CancellationToken ct)
    {
        if (p is not { ValueKind: JsonValueKind.Object } obj
            || !obj.TryGetProperty("content", out var contentElem)
            || contentElem.ValueKind != JsonValueKind.String)
        {
            throw HostRpcException.InvalidParams("content is required");
        }

        var (content, path, exists) = _store.SaveUserInstructions(contentElem.GetString() ?? string.Empty);
        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteString("content", content);
            w.WriteString("path", path);
            w.WriteBoolean("exists", exists);
        });
        return ValueTask.FromResult(bytes);
    }

    private static byte[] BuildSettingResult(JsonObject settings, long revision)
    {
        var raw = Encoding.UTF8.GetBytes(settings.ToJsonString());
        return InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("settings");
            w.WriteRawValue(raw, skipInputValidation: true);
            w.WriteNumber("revision", revision);
        });
    }
}
