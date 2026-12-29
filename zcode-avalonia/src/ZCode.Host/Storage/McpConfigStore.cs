using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Host;

namespace ZCode.Host.Storage;

/// <summary>
/// Pure .NET 10 NativeAOT port of <c>zcode-core/src/mcp.rs</c>.
/// Manages <c>zcode</c> (<c>.zcode/cli/config.json</c> / <c>&lt;ws&gt;/.zcode/config.json</c> → <c>mcp.servers</c>)
/// and <c>agents</c> (<c>.agents/mcp.json</c> → <c>mcpServers</c>) with workspace-then-user precedence,
/// legacy <c>enable</c> auto-migration, atomic <c>0600</c> writes, and user-only <c>.bak</c> backups.
/// </summary>
public sealed class McpConfigStore
{
    private readonly ZCodePaths _paths;

    public McpConfigStore(ZCodePaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    private sealed record Descriptor(string Source, string Scope, string FilePath, string? ProjectPath, bool IsZCode);

    public JsonArray ListServers(string? workspacePath)
    {
        var result = new JsonArray();

        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            var wsZcode = MakeDescriptor("zcode", "project", workspacePath);
            var wsItems = ReadDescriptor(wsZcode);
            if (wsItems.Count > 0)
            {
                foreach (var item in wsItems) result.Add((JsonNode)item);
            }
            else
            {
                var wsAgents = MakeDescriptor("agents", "project", workspacePath);
                foreach (var item in ReadDescriptor(wsAgents)) result.Add((JsonNode)item);
            }
        }

        var userZcode = MakeDescriptor("zcode", "user", null);
        var userItems = ReadDescriptor(userZcode);
        if (userItems.Count > 0)
        {
            foreach (var item in userItems) result.Add((JsonNode)item);
        }
        else
        {
            var userAgents = MakeDescriptor("agents", "user", null);
            foreach (var item in ReadDescriptor(userAgents)) result.Add((JsonNode)item);
        }

        return result;
    }

    public JsonArray UpsertServer(string name, JsonObject config, string source, string? projectPath, string? workspacePath)
    {
        var desc = MakeDescriptor(NormalizeSource(source), projectPath is not null ? "project" : "user", projectPath);
        MutateFile(desc, servers =>
        {
            servers[name] = config.DeepClone();
        });
        return ListServers(workspacePath);
    }

    public JsonArray DeleteServer(string name, string source, string? projectPath, string? workspacePath)
    {
        var desc = MakeDescriptor(NormalizeSource(source), projectPath is not null ? "project" : "user", projectPath);
        if (File.Exists(desc.FilePath))
        {
            MutateFile(desc, servers =>
            {
                servers.Remove(name);
            });
        }
        return ListServers(workspacePath);
    }

    public JsonArray SetServerEnabled(string name, bool enabled, string source, string? projectPath, string? workspacePath)
    {
        var desc = MakeDescriptor(NormalizeSource(source), projectPath is not null ? "project" : "user", projectPath);
        if (!File.Exists(desc.FilePath))
            return ListServers(workspacePath);

        MutateFile(desc, servers =>
        {
            if (servers[name] is not JsonObject entry)
                return;
            entry.Remove("enable");
            entry.Remove("enabled");
            if (!enabled)
                entry["enabled"] = false;
        });
        return ListServers(workspacePath);
    }

    private Descriptor MakeDescriptor(string source, string scope, string? projectPath)
    {
        bool isZcode = source == "zcode";
        string path;
        if (scope == "project")
        {
            if (string.IsNullOrWhiteSpace(projectPath))
                throw new HostRpcException(HostErrorCodes.McpError, "projectPath is required for project scope", "mcp.error");
            path = isZcode
                ? Path.Combine(projectPath, ".zcode", "config.json")
                : Path.Combine(projectPath, ".agents", "mcp.json");
        }
        else
        {
            path = isZcode
                ? Path.Combine(_paths.HomeDir, ".zcode", "cli", "config.json")
                : Path.Combine(_paths.HomeDir, ".agents", "mcp.json");
        }
        return new Descriptor(source, scope, path, scope == "project" ? projectPath : null, isZcode);
    }

    private static string NormalizeSource(string? source)
    {
        var s = string.IsNullOrWhiteSpace(source) ? "zcode" : source.Trim().ToLowerInvariant();
        if (s is not ("zcode" or "agents"))
            throw new HostRpcException(HostErrorCodes.McpError, $"invalid mcp source: {source}", "mcp.error");
        return s;
    }

    private List<JsonObject> ReadDescriptor(Descriptor desc)
    {
        var items = new List<JsonObject>();
        if (!File.Exists(desc.FilePath))
            return items;

        JsonObject? root;
        try
        {
            root = ReadJsonObjectOrNull(desc.FilePath);
        }
        catch
        {
            return items;
        }
        if (root is null) return items;

        var serversObj = GetServersObject(root, desc.IsZCode, createIfMissing: false);
        if (serversObj is null || serversObj.Count == 0)
            return items;

        // Reading is side-effect free: a workspace config lives inside a (possibly untrusted)
        // repository, so legacy `enable` keys are normalised *in memory* only. Rewriting repo files
        // merely because they were listed would mutate the user's working tree. The user-scope
        // store is ours to migrate on disk.
        bool migratedOnDisk = false;
        foreach (var kv in serversObj)
        {
            if (kv.Value is not JsonObject entry) continue;

            var config = (JsonObject)entry.DeepClone();
            bool hasLegacy = config.ContainsKey("enable");
            bool legacyVal = !hasLegacy || (config["enable"] is JsonValue lv && lv.TryGetValue<bool>(out var lb) ? lb : true);
            bool modernVal = !config.ContainsKey("enabled") || (config["enabled"] is JsonValue mv && mv.TryGetValue<bool>(out var mb) ? mb : true);
            bool effectiveEnabled = legacyVal && modernVal;

            if (hasLegacy)
            {
                config.Remove("enable");
                config.Remove("enabled");
                if (!effectiveEnabled)
                    config["enabled"] = false;
            }

            // Only the user-scope store is forward-migrated on disk; project files stay untouched.
            if (hasLegacy && desc.Scope == "user")
            {
                entry.Remove("enable");
                entry.Remove("enabled");
                if (!effectiveEnabled)
                    entry["enabled"] = false;
                migratedOnDisk = true;
            }

            var item = new JsonObject
            {
                ["name"] = kv.Key,
                ["enabled"] = effectiveEnabled,
                ["scope"] = desc.Scope,
                ["source"] = desc.Source,
                ["config"] = config,
                ["filePath"] = desc.FilePath,
                ["readOnly"] = desc.Scope != "user" && desc.Scope != "project",
            };
            if (desc.ProjectPath is not null)
                item["projectPath"] = desc.ProjectPath;
            items.Add(item);
        }

        if (migratedOnDisk)
        {
            try
            {
                WriteAtomic(desc.FilePath, root, backup: true);
            }
            catch
            {
                // Best-effort migration write-back of the user store.
            }
        }

        return items;
    }

    private void MutateFile(Descriptor desc, Action<JsonObject> mutator)
    {
        JsonObject root;
        try
        {
            root = ReadJsonObjectOrNull(desc.FilePath) ?? new JsonObject();
        }
        catch (Exception ex)
        {
            throw new HostRpcException(HostErrorCodes.McpError, $"failed to read {desc.FilePath}: {ex.Message}", "mcp.error");
        }

        var servers = GetServersObject(root, desc.IsZCode, createIfMissing: true)!;
        mutator(servers);

        try
        {
            WriteAtomic(desc.FilePath, root, backup: desc.Scope == "user");
        }
        catch (Exception ex)
        {
            throw new HostRpcException(HostErrorCodes.McpError, $"failed to write {desc.FilePath}: {ex.Message}", "mcp.error");
        }
    }

    private static JsonObject? ReadJsonObjectOrNull(string path)
    {
        if (!File.Exists(path)) return null;
        var text = File.ReadAllText(path, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(text)) return null;
        var node = JsonNode.Parse(text);
        if (node is null) return null;
        if (node is not JsonObject obj)
            throw new InvalidDataException("MCP config root must be a JSON object");
        return obj;
    }

    private static JsonObject? GetServersObject(JsonObject root, bool isZCode, bool createIfMissing)
    {
        if (isZCode)
        {
            if (root["mcp"] is not JsonObject mcpObj)
            {
                if (!createIfMissing) return null;
                mcpObj = new JsonObject();
                root["mcp"] = mcpObj;
            }
            if (mcpObj["servers"] is not JsonObject srvObj)
            {
                if (!createIfMissing) return null;
                srvObj = new JsonObject();
                mcpObj["servers"] = srvObj;
            }
            return srvObj;
        }
        else
        {
            if (root["mcpServers"] is not JsonObject srvObj)
            {
                if (!createIfMissing) return null;
                srvObj = new JsonObject();
                root["mcpServers"] = srvObj;
            }
            return srvObj;
        }
    }

    private static void WriteAtomic(string filePath, JsonObject root, bool backup)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        if (backup && File.Exists(filePath))
        {
            try
            {
                var fi = new FileInfo(filePath);
                if (!fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    var bakPath = filePath + ".bak";
                    File.Copy(filePath, bakPath, overwrite: true);
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(bakPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch
            {
                // Best-effort backup.
            }
        }

        var fileName = Path.GetFileName(filePath);
        var tmpPath = Path.Combine(dir ?? ".", $".{fileName}.tmp-{Environment.ProcessId}-{DateTimeOffset.UtcNow.Ticks}");
        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            File.Move(tmpPath, filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }
}
