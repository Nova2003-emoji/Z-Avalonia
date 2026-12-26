using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.SystemIo;

namespace ZCode.Host.Handlers;

/// <summary>
/// Handles <c>fs.list</c>, <c>fs.read</c>, <c>fs.write</c>, <c>fs.search</c>,
/// <c>fs.watch</c>, and <c>fs.unwatch</c>.
/// </summary>
public sealed class FsHandlers
{
    private readonly FileSystemEngine _fs;
    private readonly FileWatcherService _watcher;
    private readonly WorkspaceResolver _workspace;

    public FsHandlers(
        FileSystemEngine fs,
        FileWatcherService watcher,
        WorkspaceResolver workspace)
    {
        _fs = fs;
        _watcher = watcher;
        _workspace = workspace;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.FsList, HandleListAsync);
        dispatcher.Register(DomainProtocol.Methods.FsRead, HandleReadAsync);
        dispatcher.Register(DomainProtocol.Methods.FsWrite, HandleWriteAsync);
        dispatcher.Register(DomainProtocol.Methods.FsSearch, HandleSearchAsync);
        dispatcher.Register(DomainProtocol.Methods.FsWatch, HandleWatchAsync);
        dispatcher.Register(DomainProtocol.Methods.FsUnwatch, HandleUnwatchAsync);
    }

    private ValueTask<byte[]> HandleListAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var path = ReadString(parameters, "path");
        int depth = ReadInt(parameters, "depth", 1);

        var res = _fs.List(ws, path, depth);
        var entriesArr = new JsonArray();
        foreach (var e in res.Entries)
        {
            entriesArr.Add((JsonNode)new JsonObject
            {
                ["name"] = e.Name,
                ["path"] = e.Path,
                ["relativePath"] = e.RelativePath,
                ["kind"] = e.Kind,
                ["size"] = e.Size,
                ["mtimeMs"] = e.MtimeMs,
                ["isSymlink"] = e.IsSymlink,
            });
        }

        var obj = new JsonObject
        {
            ["path"] = res.Path,
            ["relativePath"] = res.RelativePath,
            ["entries"] = entriesArr,
            ["truncated"] = res.Truncated,
        };
        return ValueTask.FromResult(ModelHandlers.SerializeNode(obj));
    }

    private ValueTask<byte[]> HandleReadAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var path = ReadString(parameters, "path");
        if (string.IsNullOrEmpty(path))
            throw HostRpcException.InvalidParams("path is required");

        long? maxBytes = ReadNullableLong(parameters, "maxBytes");
        var res = _fs.Read(ws, path, maxBytes);

        var obj = new JsonObject
        {
            ["path"] = res.Path,
            ["relativePath"] = res.RelativePath,
            ["content"] = res.Content,
            ["offset"] = res.Offset,
            ["bytesRead"] = res.BytesRead,
            ["totalBytes"] = res.TotalBytes,
            ["truncated"] = res.Truncated,
            ["isBinary"] = res.IsBinary,
            ["mtimeMs"] = res.MtimeMs,
        };
        return ValueTask.FromResult(ModelHandlers.SerializeNode(obj));
    }

    private ValueTask<byte[]> HandleWriteAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var path = ReadString(parameters, "path");
        if (string.IsNullOrEmpty(path))
            throw HostRpcException.InvalidParams("path is required");

        // Empty string "" IS valid for content; only missing/non-string is invalid.
        if (parameters is not { ValueKind: JsonValueKind.Object } paramObj
            || !paramObj.TryGetProperty("content", out var contentProp)
            || contentProp.ValueKind != JsonValueKind.String)
        {
            throw HostRpcException.InvalidParams("content is required");
        }

        var content = contentProp.GetString() ?? "";
        var res = _fs.Write(ws, path, content);

        var obj = new JsonObject
        {
            ["path"] = res.Path,
            ["relativePath"] = res.RelativePath,
            ["bytesWritten"] = res.BytesWritten,
            ["mtimeMs"] = res.MtimeMs,
        };
        return ValueTask.FromResult(ModelHandlers.SerializeNode(obj));
    }

    private ValueTask<byte[]> HandleSearchAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var query = ReadString(parameters, "query");
        if (string.IsNullOrEmpty(query))
            throw HostRpcException.InvalidParams("query is required");

        var scopePath = ReadString(parameters, "path");
        var mode = ReadString(parameters, "mode");
        int? limit = ReadNullableInt(parameters, "limit");
        bool caseSensitive = ReadBool(parameters, "caseSensitive", defaultValue: false);

        var res = _fs.Search(ws, query, scopePath, mode, limit, caseSensitive);
        var itemsArr = new JsonArray();
        foreach (var item in res.Items)
        {
            var io = new JsonObject
            {
                ["path"] = item.Path,
                ["relativePath"] = item.RelativePath,
                ["preview"] = item.Preview,
            };
            if (item.Line.HasValue)
                io["line"] = item.Line.Value;
            itemsArr.Add((JsonNode)io);
        }

        var obj = new JsonObject
        {
            ["items"] = itemsArr,
            ["truncated"] = res.Truncated,
            ["query"] = res.Query,
            ["mode"] = res.Mode,
        };
        return ValueTask.FromResult(ModelHandlers.SerializeNode(obj));
    }

    private ValueTask<byte[]> HandleWatchAsync(JsonElement? parameters, CancellationToken ct)
    {
        var ws = _workspace.Resolve(parameters);
        var path = ReadString(parameters, "path");
        bool recursive = ReadBool(parameters, "recursive", defaultValue: true);

        var (rootReal, resolvedPath, _) = _fs.ResolveInWorkspace(ws, path);
        if (!Directory.Exists(resolvedPath))
            throw HostRpcException.InvalidParams($"fs.not-a-directory: {resolvedPath}");

        var watchId = _watcher.Watch(resolvedPath, recursive);
        var obj = new JsonObject
        {
            ["watchId"] = watchId,
            ["path"] = resolvedPath,
            ["recursive"] = recursive,
            ["workspaceRoot"] = rootReal,
        };
        return ValueTask.FromResult(ModelHandlers.SerializeNode(obj));
    }

    private ValueTask<byte[]> HandleUnwatchAsync(JsonElement? parameters, CancellationToken ct)
    {
        var watchId = ReadString(parameters, "watchId");
        if (string.IsNullOrEmpty(watchId))
            throw HostRpcException.InvalidParams("watchId is required");

        _watcher.Unwatch(watchId);
        return ValueTask.FromResult(ModelHandlers.SerializeNode(new JsonObject
        {
            ["ok"] = true,
            ["watchId"] = watchId,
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

    private static int ReadInt(JsonElement? parameters, string name, int defaultValue)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out int v))
        {
            return v;
        }
        return defaultValue;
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

    private static long? ReadNullableLong(JsonElement? parameters, string name)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt64(out long v))
        {
            return v;
        }
        return null;
    }
}
