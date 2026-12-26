using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.SystemIo;

namespace ZCode.Host.Handlers;

/// <summary>
/// Handles <c>pty.open</c> (alias <c>pty.create</c>), <c>pty.write</c>,
/// <c>pty.resize</c>, and <c>pty.close</c> (alias <c>pty.dispose</c>).
/// </summary>
public sealed class PtyHandlers
{
    private readonly PtyManager _pty;
    private readonly WorkspaceResolver _workspace;

    public PtyHandlers(PtyManager pty, WorkspaceResolver workspace)
    {
        _pty = pty;
        _workspace = workspace;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.PtyOpen, HandleOpenAsync);
        dispatcher.Register("pty.create", HandleOpenAsync);
        dispatcher.Register(DomainProtocol.Methods.PtyWrite, HandleWriteAsync);
        dispatcher.Register(DomainProtocol.Methods.PtyResize, HandleResizeAsync);
        dispatcher.Register(DomainProtocol.Methods.PtyClose, HandleCloseAsync);
        dispatcher.Register("pty.dispose", HandleCloseAsync);
    }

    private ValueTask<byte[]> HandleOpenAsync(JsonElement? parameters, CancellationToken ct)
    {
        var cwd = ReadString(parameters, "cwd")
            ?? ReadString(parameters, "workspacePath")
            ?? _workspace.Resolve(parameters);
        int? cols = ReadNullableInt(parameters, "cols");
        int? rows = ReadNullableInt(parameters, "rows");

        var opened = _pty.Open(cwd, cols, rows);
        var obj = new JsonObject
        {
            ["ptyId"] = opened.PtyId,
            ["shell"] = opened.Shell,
            ["cols"] = opened.Cols,
            ["rows"] = opened.Rows,
            ["cwd"] = opened.Cwd,
        };
        return ValueTask.FromResult(ModelHandlers.SerializeNode(obj));
    }

    private ValueTask<byte[]> HandleWriteAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ptyId = ReadString(parameters, "ptyId");
        if (string.IsNullOrEmpty(ptyId))
            throw HostRpcException.InvalidParams("ptyId is required");

        if (parameters is not { ValueKind: JsonValueKind.Object } paramObj
            || !paramObj.TryGetProperty("data", out var dataProp)
            || dataProp.ValueKind != JsonValueKind.String)
        {
            throw HostRpcException.InvalidParams("data is required");
        }

        var data = dataProp.GetString() ?? "";
        int bytes = _pty.Write(ptyId, data);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject
        {
            ["ok"] = true,
            ["bytes"] = bytes,
        }));
    }

    private ValueTask<byte[]> HandleResizeAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ptyId = ReadString(parameters, "ptyId");
        if (string.IsNullOrEmpty(ptyId))
            throw HostRpcException.InvalidParams("ptyId is required");

        int? cols = ReadNullableInt(parameters, "cols");
        int? rows = ReadNullableInt(parameters, "rows");
        var (c, r) = _pty.Resize(ptyId, cols, rows);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject
        {
            ["ok"] = true,
            ["cols"] = c,
            ["rows"] = r,
        }));
    }

    private ValueTask<byte[]> HandleCloseAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ptyId = ReadString(parameters, "ptyId");
        if (string.IsNullOrEmpty(ptyId))
            throw HostRpcException.InvalidParams("ptyId is required");

        bool closed = _pty.Close(ptyId);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject
        {
            ["ok"] = true,
            ["closed"] = closed,
        }));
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

    private static int? ReadNullableInt(JsonElement? parameters, string name)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out int v))
        {
            return v;
        }
        return null;
    }
}
