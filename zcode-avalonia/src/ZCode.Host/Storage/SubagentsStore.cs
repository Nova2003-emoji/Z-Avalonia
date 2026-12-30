using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.SystemIo;

namespace ZCode.Host.Storage;

/// <summary>
/// Pure .NET 10 NativeAOT port of <c>zcode-core/src/subagents.rs</c>.
/// Manages built-in (<c>general-purpose</c>, <c>Explore</c>), user (<c>&lt;storage_root&gt;/agents/*.md</c>),
/// and workspace (<c>&lt;ws&gt;/.zcode/agents/*.md</c>) subagent profiles plus
/// <c>&lt;storage_root&gt;/v2/agents-state.json</c>.
/// </summary>
public sealed class SubagentsStore
{
    public const int MaxAgentFileBytes = 256 * 1024;

    private static readonly FrozenSet<string> BuiltInNames = new[]
    {
        "general-purpose",
        "Explore",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Case-insensitive projection of <see cref="BuiltInNames"/> used to reject shadowing: a
    /// workspace agent called <c>explore</c> must not be able to masquerade as built-in <c>Explore</c>.
    /// </summary>
    private static readonly FrozenSet<string> BuiltInNamesFold = new[]
    {
        "general-purpose",
        "Explore",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AllowedColors = new[]
    {
        "red", "blue", "green", "yellow", "purple", "orange", "pink", "cyan",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> AllowedPermissionModes = new[]
    {
        "acceptEdits", "auto", "bypassPermissions", "default", "dontAsk", "plan",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> AllowedMemoryScopes = new[]
    {
        "user", "project", "local",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly ZCodePaths _paths;

    public SubagentsStore(ZCodePaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    /// <summary>
    /// Builds the strict <c>SubagentRuntimeConfig</c> snapshot returned to <c>zcode-agent</c> in
    /// response to bidirectional <c>subagents/readRuntimeConfig</c> requests.
    /// Returns <c>{ "kind": "ready", ... }</c> matching official <c>subagentRuntimeConfigSchema</c>,
    /// or <c>{ "kind": "built-in-fallback" }</c> if reading fails unexpectedly.
    /// </summary>
    public JsonObject ReadRuntimeConfig(string? workspacePath)
    {
        try
        {
            var state = ReadState();
            var disabled = ReadStringSet(state["disabledAgentIds"] as JsonArray);

            var byName = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            var diagnostics = new JsonArray();

            var userDir = UserAgentsDir();
            LoadAgentsFromDir(userDir, userDir, "user", disabled, byName, diagnostics);

            if (!string.IsNullOrWhiteSpace(workspacePath))
            {
                var wsDir = WorkspaceAgentsDir(workspacePath);
                LoadAgentsFromDir(wsDir, Path.GetFullPath(workspacePath), "workspace", disabled, byName, diagnostics);
            }

            var profilesArr = new JsonArray();
            foreach (var raw in byName.Values)
            {
                var scope = raw["scope"]?.GetValue<string>();
                var enabled = raw["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var eb) && eb;
                if (string.Equals(scope, "user", StringComparison.Ordinal) && !enabled)
                    continue;

                var profile = ProjectRuntimeProfile(raw);
                if (profile is not null)
                    profilesArr.Add((JsonNode)profile);
            }

            var builtInOverrides = new JsonObject();
            if (state["builtInModelSelectionOverrides"] is JsonObject rawBuiltIn)
            {
                foreach (var key in BuiltInNames)
                {
                    if (rawBuiltIn[key] is JsonObject sel && IsValidModelSelection(sel))
                        builtInOverrides[key] = sel.DeepClone();
                }
            }

            var pluginOverrides = new JsonObject();
            if (state["pluginAgentModelSelectionOverrides"] is JsonObject rawPlugin)
            {
                foreach (var (key, node) in rawPlugin)
                {
                    if (!string.IsNullOrWhiteSpace(key) && node is JsonObject sel && IsValidModelSelection(sel))
                        pluginOverrides[key] = sel.DeepClone();
                }
            }

            return new JsonObject
            {
                ["kind"] = "ready",
                ["profiles"] = profilesArr,
                ["builtInModelSelectionOverrides"] = builtInOverrides,
                ["pluginAgentModelSelectionOverrides"] = pluginOverrides,
            };
        }
        catch
        {
            return new JsonObject { ["kind"] = "built-in-fallback" };
        }
    }

    private static JsonObject? ProjectRuntimeProfile(JsonObject raw)
    {
        var name = raw["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name)) return null;

        var scope = raw["scope"]?.GetValue<string>();
        var source = string.Equals(scope, "workspace", StringComparison.Ordinal) ? "project" : "user";

        var profile = new JsonObject
        {
            ["name"] = name,
            ["description"] = raw["description"]?.GetValue<string>() ?? string.Empty,
            ["source"] = source,
            ["systemPrompt"] = raw["systemPrompt"]?.GetValue<string>() ?? string.Empty,
        };

        if (raw["path"]?.GetValue<string>() is { Length: > 0 } path)
            profile["path"] = path;
        if (raw["modelSelection"] is JsonObject ms && IsValidModelSelection(ms))
            profile["modelSelection"] = ms.DeepClone();
        if (raw["background"] is JsonValue bg && bg.TryGetValue<bool>(out var bgVal))
            profile["background"] = bgVal;
        if (raw["injectAgentsMd"] is JsonValue iam && iam.TryGetValue<bool>(out var iamVal))
            profile["injectAgentsMd"] = iamVal;
        if (raw["color"]?.GetValue<string>() is { } color && AllowedColors.Contains(color))
            profile["color"] = color;
        if (raw["permissionMode"]?.GetValue<string>() is { } perm && AllowedPermissionModes.Contains(perm))
            profile["permissionMode"] = perm;
        if (raw["memory"]?.GetValue<string>() is { } mem && AllowedMemoryScopes.Contains(mem))
            profile["memory"] = mem;
        if (raw["maxTurns"] is JsonValue mt && mt.TryGetValue<int>(out var mtVal) && mtVal > 0)
            profile["maxTurns"] = mtVal;

        foreach (var listKey in new[] { "tools", "disallowedTools", "skills", "mcpServers" })
        {
            if (raw[listKey] is JsonArray arr && arr.Count > 0)
            {
                var copy = new JsonArray();
                foreach (var item in arr)
                {
                    if (item is JsonValue v && v.TryGetValue<string>(out var s))
                        copy.Add((JsonNode)JsonValue.Create(s)!);
                }
                if (copy.Count > 0)
                    profile[listKey] = copy;
            }
        }

        return profile;
    }

    private static bool IsValidModelSelection(JsonObject sel) =>
        !string.IsNullOrWhiteSpace(V4ProtocolTranslator.FindString(sel, "providerId")) &&
        !string.IsNullOrWhiteSpace(V4ProtocolTranslator.FindString(sel, "modelId"));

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
        LoadAgentsFromDir(userDir, userDir, "user", disabled, byName, diagnostics);

        // Workspace scope
        if (!settingsUserOnly && !string.IsNullOrWhiteSpace(workspacePath))
        {
            var wsDir = WorkspaceAgentsDir(workspacePath);
            LoadAgentsFromDir(wsDir, Path.GetFullPath(workspacePath), "workspace", disabled, byName, diagnostics);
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
        if (effScope == "workspace" && GitEngine.HasEscapingAncestor(Path.GetFullPath(workspacePath), targetDir))
            throw SubagentError("workspace subagent directory escapes the workspace root");

        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, $"{name.ToLowerInvariant()}.md");

        // Never write through a planted symlink (e.g. `<ws>/.zcode/agents/evil.md -> ~/.bashrc`).
        if (File.Exists(targetFile) && IsUnsafeAgentFile(Path.GetFullPath(workspacePath), targetFile))
            throw SubagentError($"subagent path is a symlink or escapes its scope: {targetFile}");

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

    /// <summary>
    /// Loads <c>*.md</c> profiles from one managed directory. Every entry is vetted before it is
    /// trusted: a symlinked directory (or a <c>.md</c> file that is itself a symlink / escapes
    /// <paramref name="jailRoot"/> through a symlinked ancestor) is refused, as is an oversized
    /// file, so a repository cannot redirect ZCode to read arbitrary host files.
    /// </summary>
    private static void LoadAgentsFromDir(
        string dir,
        string jailRoot,
        string scope,
        HashSet<string> disabled,
        Dictionary<string, JsonObject> byName,
        JsonArray diagnostics)
    {
        if (!Directory.Exists(dir)) return;

        if (PathHasReparsePoint(dir) || GitEngine.HasEscapingAncestor(jailRoot, dir))
        {
            diagnostics.Add((JsonNode)new JsonObject
            {
                ["code"] = "subagent.unsafe_path",
                ["message"] = "refusing symlinked subagent directory",
                ["path"] = dir,
            });
            return;
        }

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir); }
        catch (Exception ex)
        {
            diagnostics.Add((JsonNode)new JsonObject
            {
                ["code"] = "subagent.list_failed",
                ["message"] = ex.Message,
                ["path"] = dir,
            });
            return;
        }

        foreach (var file in files)
        {
            var ext = Path.GetExtension(file);
            if (!ext.Equals(".md", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                if (IsUnsafeAgentFile(jailRoot, file))
                {
                    diagnostics.Add((JsonNode)new JsonObject
                    {
                        ["code"] = "subagent.unsafe_path",
                        ["message"] = "refusing symlinked or escaping subagent file",
                        ["path"] = file,
                    });
                    continue;
                }

                var fi = new FileInfo(file);
                if (fi.Length > MaxAgentFileBytes)
                {
                    diagnostics.Add((JsonNode)new JsonObject
                    {
                        ["code"] = "subagent.too_large",
                        ["message"] = $"subagent file exceeds {MaxAgentFileBytes} bytes",
                        ["path"] = file,
                    });
                    continue;
                }

                var raw = File.ReadAllText(file, Encoding.UTF8);
                var parsed = ParseAgentMarkdown(raw, file, scope, disabled);
                if (parsed is null)
                    continue;

                var name = parsed["name"]!.GetValue<string>();
                if (BuiltInNamesFold.Contains(name))
                {
                    // A user/workspace profile may never replace a built-in agent.
                    diagnostics.Add((JsonNode)new JsonObject
                    {
                        ["code"] = "subagent.builtin_shadow_rejected",
                        ["message"] = $"subagent '{name}' may not shadow a built-in agent",
                        ["path"] = file,
                    });
                    continue;
                }

                byName[name] = parsed;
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

    /// <summary>True when <paramref name="path"/> or any existing ancestor below the filesystem root is a symlink.</summary>
    private static bool PathHasReparsePoint(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var current = full;
            while (!string.IsNullOrEmpty(current))
            {
                var info = Directory.Exists(current) ? (FileSystemInfo)new DirectoryInfo(current) : new FileInfo(current);
                if (info.Exists || info.LinkTarget is not null)
                {
                    if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        return true;
                }
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                    break;
                current = parent;
            }
        }
        catch
        {
            return true;
        }
        return false;
    }

    private static bool IsUnsafeAgentFile(string jailRoot, string file)
    {
        FileSystemInfo info = new FileInfo(file);
        if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return true;
        return GitEngine.HasEscapingAncestor(jailRoot, file);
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
        if (scalars.TryGetValue("memory", out var mem)) obj["memory"] = mem;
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

        foreach (var listKey in new[] { "tools", "disallowedTools", "skills", "mcpServers" })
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

    /// <summary>
    /// Resolves <paramref name="filePath"/> through every symlinked ancestor and demands that the
    /// real target still lives under a managed directory, so a symlink cannot redirect a delete or
    /// overwrite onto an arbitrary file.
    /// </summary>
    private void EnsureManagedAgentFile(string workspacePath, string filePath)
    {
        var full = Path.GetFullPath(filePath);
        var real = Path.GetFullPath(GitEngine.RealPathOrSelf(full));
        var userRoot = Path.GetFullPath(UserAgentsDir());
        var wsRoot = Path.GetFullPath(WorkspaceAgentsDir(workspacePath));
        var userRootReal = Path.GetFullPath(GitEngine.RealPathOrSelf(userRoot));
        var wsRootReal = Path.GetFullPath(GitEngine.RealPathOrSelf(wsRoot));

        bool managed =
            (ZCodePaths.PathWithin(full, userRoot) && ZCodePaths.PathWithin(real, userRootReal))
            || (ZCodePaths.PathWithin(full, wsRoot) && ZCodePaths.PathWithin(real, wsRootReal));

        if (!managed || GitEngine.HasEscapingAncestor(userRootReal, real) || GitEngine.HasEscapingAncestor(wsRootReal, real))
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
        // Unique temp name: a stale ".tmp" from a killed write must never be reused as scratch.
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        var json = state.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        try
        {
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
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
