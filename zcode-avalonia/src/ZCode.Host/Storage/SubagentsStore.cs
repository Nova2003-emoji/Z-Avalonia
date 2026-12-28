using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Agent;
using ZCode.Host.Host;

namespace ZCode.Host.Storage;

/// <summary>
/// Pure .NET 10 NativeAOT port of <c>zcode-core/src/subagents.rs</c>.
/// Manages built-in (<c>general-purpose</c>, <c>Explore</c>), user (<c>&lt;storage_root&gt;/agents/*.md</c>),
/// and workspace (<c>&lt;ws&gt;/.zcode/agents/*.md</c>) subagent profiles plus
/// <c>&lt;storage_root&gt;/v2/agents-state.json</c>.
/// </summary>
public sealed class SubagentsStore
{
    private static readonly FrozenSet<string> BuiltInNames = new[]
    {
        "general-purpose",
        "Explore",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly ZCodePaths _paths;

    public SubagentsStore(ZCodePaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    public JsonObject ListAgents(string workspacePath, string? mode)
    {
        var state = ReadState();
        var disabled = ReadStringSet(state["disabledAgentIds"] as JsonArray);
        var builtInOverrides = state["builtInModelSelectionOverrides"] as JsonObject ?? new JsonObject();

        var byName = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var diagnostics = new JsonArray();
        bool settingsUserOnly = string.Equals(mode, "settingsUserOnly", StringComparison.OrdinalIgnoreCase);

        if (!settingsUserOnly)
        {
            AddBuiltIn(byName, "general-purpose", "General-purpose autonomous subagent for multi-step tasks.", builtInOverrides);
            AddBuiltIn(byName, "Explore", "Fast read-only subagent for codebase exploration and search.", builtInOverrides);
        }

        // User scope
        var userDir = UserAgentsDir();
        LoadAgentsFromDir(userDir, "user", disabled, byName, diagnostics);

        // Workspace scope
        if (!settingsUserOnly && !string.IsNullOrWhiteSpace(workspacePath))
        {
            var wsDir = WorkspaceAgentsDir(workspacePath);
            LoadAgentsFromDir(wsDir, "workspace", disabled, byName, diagnostics);
        }

        var agentsArr = new JsonArray();
        foreach (var obj in byName.Values)
            agentsArr.Add((JsonNode)obj);

        return new JsonObject
        {
            ["agents"] = agentsArr,
            ["pluginAgents"] = new JsonArray(),
            ["capability"] = new JsonObject { ["userScopeAvailable"] = true },
            ["diagnostics"] = diagnostics,
        };
    }

    public JsonObject SaveAgent(
        string workspacePath,
        JsonObject config,
        string? scope,
        string? oldFilePath,
        string? agentId)
    {
        var name = V4ProtocolTranslator.FindString(config, "name")
            ?? throw SubagentError("name is required");
        var description = V4ProtocolTranslator.FindString(config, "description")
            ?? throw SubagentError("description is required");
        var systemPrompt = V4ProtocolTranslator.FindString(config, "systemPrompt")
            ?? throw SubagentError("systemPrompt is required");

        ValidateAgentName(name);

        var effScope = string.IsNullOrWhiteSpace(scope) ? "user" : scope.Trim().ToLowerInvariant();
        if (effScope is not ("user" or "workspace"))
            throw SubagentError($"invalid subagent scope: {scope}");

        var targetDir = effScope == "workspace" ? WorkspaceAgentsDir(workspacePath) : UserAgentsDir();
        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, $"{name.ToLowerInvariant()}.md");

        var md = SerializeAgentMarkdown(name, description, systemPrompt, config);

        if (string.IsNullOrWhiteSpace(oldFilePath))
        {
            if (File.Exists(targetFile))
                throw SubagentError($"subagent already exists: {name}");
            using var fs = new FileStream(targetFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var bytes = Encoding.UTF8.GetBytes(md);
            fs.Write(bytes);
        }
        else
        {
            EnsureManagedAgentFile(workspacePath, oldFilePath);
            File.WriteAllText(targetFile, md, new UTF8Encoding(false));

            if (!ZCodePaths.SamePath(oldFilePath, targetFile) && File.Exists(oldFilePath))
            {
                File.Delete(oldFilePath);
                var newId = MakeAgentId("user", effScope, name);
                if (!string.IsNullOrWhiteSpace(agentId) && !string.Equals(agentId, newId, StringComparison.Ordinal))
                {
                    MigrateDisabledId(agentId, newId);
                }
            }
        }

        return ListAgents(workspacePath, mode: null);
    }

    public JsonObject DeleteAgent(string workspacePath, string filePath, string? agentId)
    {
        EnsureManagedAgentFile(workspacePath, filePath);
        if (File.Exists(filePath))
            File.Delete(filePath);

        if (!string.IsNullOrWhiteSpace(agentId))
            RemoveDisabledId(agentId);

        return ListAgents(workspacePath, mode: null);
    }

    public JsonObject SetAgentEnabled(string workspacePath, string agentId, bool enabled)
    {
        var state = ReadState();
        var disabled = ReadStringSet(state["disabledAgentIds"] as JsonArray);
        if (enabled) disabled.Remove(agentId);
        else disabled.Add(agentId);

        var arr = new JsonArray();
        foreach (var id in disabled.OrderBy(x => x, StringComparer.Ordinal))
            arr.Add((JsonNode)JsonValue.Create(id)!);
        state["disabledAgentIds"] = arr;
        WriteState(state);

        return ListAgents(workspacePath, mode: null);
    }

    public JsonObject SetBuiltInModelOverride(string workspacePath, string agentName, JsonObject? modelSelection)
    {
        if (!BuiltInNames.Contains(agentName))
            throw SubagentError($"unknown built-in subagent: {agentName}");

        var state = ReadState();
        if (state["builtInModelSelectionOverrides"] is not JsonObject overrides)
        {
            overrides = new JsonObject();
            state["builtInModelSelectionOverrides"] = overrides;
        }

        if (modelSelection is null)
            overrides.Remove(agentName);
        else
            overrides[agentName] = modelSelection.DeepClone();

        WriteState(state);
        return ListAgents(workspacePath, mode: null);
    }

    private void AddBuiltIn(Dictionary<string, JsonObject> byName, string name, string desc, JsonObject overrides)
    {
        var obj = new JsonObject
        {
            ["id"] = MakeAgentId("built-in", "built-in", name),
            ["name"] = name,
            ["description"] = desc,
            ["systemPrompt"] = string.Empty,
            ["path"] = $"built-in:{name}",
            ["scope"] = "built-in",
            ["source"] = "built-in",
            ["enabled"] = true,
            ["readOnly"] = true,
        };
        if (overrides[name] is JsonObject ov)
            obj["modelSelection"] = ov.DeepClone();
        byName[name] = obj;
    }

    private static void LoadAgentsFromDir(
        string dir,
        string scope,
        HashSet<string> disabled,
        Dictionary<string, JsonObject> byName,
        JsonArray diagnostics)
    {
        if (!Directory.Exists(dir)) return;

        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var ext = Path.GetExtension(file);
            if (!ext.Equals(".md", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                var raw = File.ReadAllText(file, Encoding.UTF8);
                var parsed = ParseAgentMarkdown(raw, file, scope, disabled);
                if (parsed is not null)
                {
                    var name = parsed["name"]!.GetValue<string>();
                    byName[name] = parsed;
                }
            }
            catch (Exception ex)
            {
                diagnostics.Add((JsonNode)new JsonObject
                {
                    ["code"] = "subagent.parse_failed",
                    ["message"] = ex.Message,
                    ["path"] = file,
                });
            }
        }
    }

    private static JsonObject? ParseAgentMarkdown(string raw, string filePath, string scope, HashSet<string> disabled)
    {
        var normalized = raw.Replace("\r\n", "\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
            return null;
        int endIdx = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (endIdx < 0)
            return null;

        var header = normalized[4..endIdx];
        int bodyStart = endIdx + 4;
        if (bodyStart < normalized.Length && normalized[bodyStart] == '\n') bodyStart++;
        var systemPrompt = normalized[bodyStart..].Trim();

        var scalars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lists = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string? currentListKey = null;

        foreach (var line in header.Split('\n'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) && currentListKey is not null)
            {
                if (!lists.TryGetValue(currentListKey, out var lst))
                {
                    lst = [];
                    lists[currentListKey] = lst;
                }
                lst.Add(Unquote(trimmed[2..].Trim()));
                continue;
            }

            int colon = trimmed.IndexOf(':');
            if (colon <= 0) { currentListKey = null; continue; }
            var key = trimmed[..colon].Trim();
            var val = trimmed[(colon + 1)..].Trim();
            if (string.IsNullOrEmpty(val))
            {
                currentListKey = key;
                lists[key] = [];
            }
            else
            {
                currentListKey = null;
                scalars[key] = Unquote(val);
            }
        }

        if (!scalars.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name))
            return null;

        var desc = scalars.TryGetValue("description", out var d) ? d : string.Empty;
        var id = MakeAgentId("user", scope, name);
        bool enabled = scope != "user" || !disabled.Contains(id);

        var obj = new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["description"] = desc,
            ["systemPrompt"] = systemPrompt,
            ["path"] = ZCodePaths.Normalize(Path.GetFullPath(filePath)),
            ["scope"] = scope,
            ["source"] = "user",
            ["enabled"] = enabled,
            ["readOnly"] = false,
        };

        if (scalars.TryGetValue("color", out var color)) obj["color"] = color;
        if (scalars.TryGetValue("permissionMode", out var perm)) obj["permissionMode"] = perm;
        if (scalars.TryGetValue("maxTurns", out var mt) && int.TryParse(mt, out var mtVal) && mtVal > 0)
            obj["maxTurns"] = mtVal;
        if (scalars.TryGetValue("background", out var bg) && bool.TryParse(bg, out var bgVal))
            obj["background"] = bgVal;
        if (scalars.TryGetValue("injectAgentsMd", out var iam) && bool.TryParse(iam, out var iamVal))
            obj["injectAgentsMd"] = iamVal;

        if (scalars.TryGetValue("model", out var modelStr) && !string.IsNullOrWhiteSpace(modelStr))
        {
            var sel = ParseModelSelection(modelStr, scalars.TryGetValue("thoughtLevel", out var tl) ? tl : null);
            if (sel is not null) obj["modelSelection"] = sel;
        }

        foreach (var listKey in new[] { "tools", "disallowedTools", "skills" })
        {
            if (lists.TryGetValue(listKey, out var lst) && lst.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var item in lst) arr.Add((JsonNode)JsonValue.Create(item)!);
                obj[listKey] = arr;
            }
        }

        return obj;
    }

    private static JsonObject? ParseModelSelection(string rawModel, string? thoughtLevel)
    {
        var lower = rawModel.ToLowerInvariant();
        if (lower is "inherit" or "main" or "sonnet" or "opus" or "haiku")
            return null;

        string? pid = null, mid = null;
        if (rawModel.StartsWith("custom:", StringComparison.Ordinal))
        {
            var parts = rawModel.Split(':', 3);
            if (parts.Length == 3)
            {
                pid = Uri.UnescapeDataString(parts[1]);
                mid = Uri.UnescapeDataString(parts[2]);
            }
        }
        else
        {
            int slash = rawModel.IndexOf('/');
            if (slash > 0 && slash < rawModel.Length - 1)
            {
                pid = rawModel[..slash];
                mid = rawModel[(slash + 1)..];
            }
        }

        if (string.IsNullOrWhiteSpace(pid) || string.IsNullOrWhiteSpace(mid))
            return null;

        var sel = new JsonObject
        {
            ["providerId"] = pid,
            ["modelId"] = mid,
        };
        if (!string.IsNullOrWhiteSpace(thoughtLevel))
        {
            sel["options"] = new JsonObject { ["reasoningLevel"] = thoughtLevel };
        }
        return sel;
    }

    private static string SerializeAgentMarkdown(string name, string description, string systemPrompt, JsonObject config)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.Append("name: ").AppendLine(Quote(name));
        sb.Append("description: ").AppendLine(Quote(description));

        if (V4ProtocolTranslator.FindString(config, "color") is { } color)
            sb.Append("color: ").AppendLine(color);
        if (V4ProtocolTranslator.FindString(config, "permissionMode") is { } perm)
            sb.Append("permissionMode: ").AppendLine(perm);
        if (CasCommandRunner.TryGetInt64(config["maxTurns"], out var mt) && mt > 0)
            sb.Append("maxTurns: ").AppendLine(mt.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (config["background"] is JsonValue bg && bg.TryGetValue<bool>(out var bgVal))
            sb.Append("background: ").AppendLine(bgVal ? "true" : "false");
        if (config["injectAgentsMd"] is JsonValue iam && iam.TryGetValue<bool>(out var iamVal))
            sb.Append("injectAgentsMd: ").AppendLine(iamVal ? "true" : "false");

        if (config["modelSelection"] is JsonObject ms)
        {
            var pid = V4ProtocolTranslator.FindString(ms, "providerId");
            var mid = V4ProtocolTranslator.FindString(ms, "modelId");
            if (!string.IsNullOrWhiteSpace(pid) && !string.IsNullOrWhiteSpace(mid))
                sb.Append("model: ").Append(pid).Append('/').AppendLine(mid);
            var tl = V4ProtocolTranslator.FindString(ms["options"] as JsonObject, "reasoningLevel");
            if (!string.IsNullOrWhiteSpace(tl))
                sb.Append("thoughtLevel: ").AppendLine(tl);
        }

        foreach (var key in new[] { "tools", "disallowedTools", "skills" })
        {
            if (config[key] is JsonArray arr && arr.Count > 0)
            {
                sb.Append(key).AppendLine(":");
                foreach (var item in arr)
                {
                    if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                        sb.Append("  - ").AppendLine(s);
                }
            }
        }

        if (config["mcpServers"] is JsonArray mcpArr && mcpArr.Count > 0)
            sb.Append("mcpServers: ").AppendLine(mcpArr.ToJsonString());

        sb.AppendLine("---");
        sb.AppendLine(systemPrompt);
        return sb.ToString();
    }

    private void EnsureManagedAgentFile(string workspacePath, string filePath)
    {
        var full = Path.GetFullPath(filePath);
        var userRoot = Path.GetFullPath(UserAgentsDir());
        var wsRoot = Path.GetFullPath(WorkspaceAgentsDir(workspacePath));
        if (!ZCodePaths.PathWithin(full, userRoot) && !ZCodePaths.PathWithin(full, wsRoot))
            throw SubagentError($"subagent path is outside managed directories: {filePath}");
    }

    private string UserAgentsDir() => Path.Combine(ResolveStorageRoot(), "agents");
    private static string WorkspaceAgentsDir(string ws) => Path.Combine(ws, ".zcode", "agents");
    private string StateFilePath() => Path.Combine(ResolveStorageRoot(), "v2", "agents-state.json");

    private string ResolveStorageRoot()
    {
        var cfgPath = Path.Combine(_paths.HomeDir, ".zcode", "cli", "config.json");
        try
        {
            if (File.Exists(cfgPath))
            {
                var node = JsonNode.Parse(File.ReadAllText(cfgPath, Encoding.UTF8));
                var customDir = node?["storage"]?["dir"]?.GetValue<string>()?.Trim();
                if (!string.IsNullOrEmpty(customDir))
                {
                    if (customDir == "~") return _paths.HomeDir;
                    if (customDir.StartsWith("~/", StringComparison.Ordinal) || customDir.StartsWith("~\\", StringComparison.Ordinal))
                        return Path.Combine(_paths.HomeDir, customDir[2..]);
                    return Path.IsPathRooted(customDir) ? customDir : Path.Combine(_paths.HomeDir, customDir);
                }
            }
        }
        catch { }
        return Path.Combine(_paths.HomeDir, ".zcode");
    }

    private JsonObject ReadState()
    {
        var path = StateFilePath();
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private void WriteState(JsonObject state)
    {
        var path = StateFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        var json = state.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
        File.Move(tmp, path, overwrite: true);
    }

    private void MigrateDisabledId(string oldId, string newId)
    {
        var state = ReadState();
        var set = ReadStringSet(state["disabledAgentIds"] as JsonArray);
        if (!set.Remove(oldId)) return;
        set.Add(newId);
        var arr = new JsonArray();
        foreach (var id in set.OrderBy(x => x, StringComparer.Ordinal))
            arr.Add((JsonNode)JsonValue.Create(id)!);
        state["disabledAgentIds"] = arr;
        WriteState(state);
    }

    private void RemoveDisabledId(string agentId)
    {
        var state = ReadState();
        var set = ReadStringSet(state["disabledAgentIds"] as JsonArray);
        if (!set.Remove(agentId)) return;
        var arr = new JsonArray();
        foreach (var id in set.OrderBy(x => x, StringComparer.Ordinal))
            arr.Add((JsonNode)JsonValue.Create(id)!);
        state["disabledAgentIds"] = arr;
        WriteState(state);
    }

    private static HashSet<string> ReadStringSet(JsonArray? arr)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (arr is null) return set;
        foreach (var item in arr)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                set.Add(s);
        }
        return set;
    }

    private static void ValidateAgentName(string name)
    {
        if (name.Length is < 3 or > 50)
            throw SubagentError($"subagent name '{name}' must be 3..50 characters");
        if (BuiltInNames.Contains(name))
            throw SubagentError($"subagent name '{name}' is reserved for built-in agent");
        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-'))
                throw SubagentError($"subagent name '{name}' may only contain ASCII alphanumeric characters and '-'");
        }
    }

    private static string MakeAgentId(string source, string scope, string name) =>
        $"{source}:{scope}:{name.Trim().ToLowerInvariant()}";

    private static string Quote(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ") + "\"";

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        return s;
    }

    private static HostRpcException SubagentError(string message) =>
        new(HostErrorCodes.SubagentError, message, "subagents.error", retryable: false);
}
