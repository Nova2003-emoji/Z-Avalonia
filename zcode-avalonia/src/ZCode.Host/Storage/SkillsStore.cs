using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Host;
using ZCode.Host.SystemIo;

namespace ZCode.Host.Storage;

/// <summary>
/// Pure .NET 10 NativeAOT port of <c>zcode-core/src/skills.rs</c>.
/// Discovers <c>SKILL.md</c> across workspace (<c>.zcode/skills</c>, <c>.agents/skills</c> up to <c>.git</c>)
/// and user (<c>&lt;storage_dir&gt;/skills</c>, <c>~/.agents/skills</c>), parses YAML-like frontmatter,
/// generates <c>glm:&lt;scope&gt;:&lt;name&gt;:&lt;sha256[..12]&gt;</c> IDs, and persists enable overrides
/// in <c>&lt;home&gt;/.zcode/cli/config.json</c>.
/// </summary>
public sealed class SkillsStore
{
    public const int MaxScanDepth = 8;
    public const int MaxSkillBytes = 2 * 1024 * 1024;
    public const int MaxDescriptionChars = 1024;

    private static readonly FrozenSet<string> ExcludedDirs = new[]
    {
        "node_modules", ".git", "target", "bin", "obj", "dist", "build", "__pycache__",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly ZCodePaths _paths;

    public SkillsStore(ZCodePaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    public sealed record SkillItem(
        string Id,
        string Name,
        string Description,
        string Path,
        string Scope,
        bool Enabled,
        bool ReadOnly,
        string? SourcePath,
        string Body);

    public JsonObject ListSkills(string workspacePath)
    {
        var (items, diagnostics) = ScanAll(workspacePath);
        var arr = new JsonArray();
        foreach (var s in items)
        {
            var obj = new JsonObject
            {
                ["id"] = s.Id,
                ["name"] = s.Name,
                ["description"] = s.Description,
                ["path"] = s.Path,
                ["scope"] = s.Scope,
                ["enabled"] = s.Enabled,
                ["readOnly"] = s.ReadOnly,
            };
            if (!string.IsNullOrEmpty(s.SourcePath)) obj["sourcePath"] = s.SourcePath;
            if (!string.IsNullOrEmpty(s.Body)) obj["body"] = s.Body;
            arr.Add((JsonNode)obj);
        }

        return new JsonObject
        {
            ["skills"] = arr,
            ["capability"] = new JsonObject { ["userScopeAvailable"] = true },
            ["diagnostics"] = diagnostics,
        };
    }

    public JsonObject ReadSkill(string workspacePath, string skillId)
    {
        var (items, _) = ScanAll(workspacePath);
        var skill = items.FirstOrDefault(s => string.Equals(s.Id, skillId, StringComparison.Ordinal))
            ?? throw SkillsError($"skill not found: {skillId}");

        var filePath = skill.SourcePath ?? skill.Path;
        if (!File.Exists(filePath))
            throw SkillsError($"skill file missing: {filePath}");

        EnsureUnderManagedRoots(workspacePath, filePath);

        var fi = new FileInfo(filePath);
        if (fi.Length > MaxSkillBytes)
            throw SkillsError($"skill exceeds {MaxSkillBytes} bytes");

        var content = File.ReadAllText(filePath, Encoding.UTF8);
        return new JsonObject
        {
            ["id"] = skill.Id,
            ["name"] = skill.Name,
            ["description"] = skill.Description,
            ["path"] = skill.Path,
            ["scope"] = skill.Scope,
            ["readOnly"] = skill.ReadOnly,
            ["content"] = content,
        };
    }

    public JsonObject SaveSkill(
        string workspacePath,
        string? skillId,
        string? name,
        string? scope,
        string? content,
        string? description,
        string? body)
    {
        var effectiveScope = string.IsNullOrWhiteSpace(scope) ? "user" : scope.Trim().ToLowerInvariant();
        if (effectiveScope is not ("user" or "workspace"))
            throw SkillsError($"invalid skill scope: {scope}");

        var (existingItems, _) = ScanAll(workspacePath);
        string targetFile;

        if (!string.IsNullOrWhiteSpace(skillId))
        {
            var existing = existingItems.FirstOrDefault(s => string.Equals(s.Id, skillId, StringComparison.Ordinal))
                ?? throw SkillsError($"skill not found: {skillId}");
            if (existing.Scope == "plugin" || existing.ReadOnly)
                throw SkillsError("plugin skills are read-only");
            targetFile = existing.SourcePath ?? existing.Path;
            EnsureUnderManagedRoots(workspacePath, targetFile);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(name))
                throw SkillsError("name is required to create a skill");
            ValidateSkillName(name);

            if (existingItems.Any(s => s.Scope == effectiveScope && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw SkillsError($"skill '{name}' already exists in {effectiveScope} scope");

            var baseDir = effectiveScope == "workspace"
                ? Path.Combine(workspacePath, ".zcode", "skills", name)
                : Path.Combine(ResolveStorageDir(), "skills", name);
            if (effectiveScope == "workspace" && GitEngine.HasEscapingAncestor(Path.GetFullPath(workspacePath), baseDir))
                throw SkillsError("workspace skill directory escapes the workspace root");
            Directory.CreateDirectory(baseDir);
            targetFile = Path.Combine(baseDir, "SKILL.md");
            EnsureUnderManagedRoots(workspacePath, targetFile);
        }

        string finalContent;
        if (content is not null)
        {
            finalContent = content;
        }
        else
        {
            var effName = name ?? Path.GetFileName(Path.GetDirectoryName(targetFile) ?? "skill");
            var effDesc = (description ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ");
            var effBody = body ?? string.Empty;
            finalContent = $"---\nname: {effName}\ndescription: \"{effDesc}\"\n---\n{effBody}";
        }

        if (finalContent.Contains('\0'))
            throw SkillsError("skill content must not contain NUL bytes");
        var bytes = Encoding.UTF8.GetBytes(finalContent);
        if (bytes.Length > MaxSkillBytes)
            throw SkillsError($"skill content exceeds {MaxSkillBytes} bytes");

        var parentDir = Path.GetDirectoryName(targetFile)!;
        Directory.CreateDirectory(parentDir);
        var tmpPath = Path.Combine(parentDir, $".SKILL.md.{Environment.ProcessId}-{DateTimeOffset.UtcNow.Ticks}.tmp");
        try
        {
            // Re-check right before the rename: the containing directory may have been swapped for a
            // symlink between the earlier check and now (TOCTOU).
            EnsureUnderManagedRoots(workspacePath, targetFile);
            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, targetFile, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }

        return ListSkills(workspacePath);
    }

    public JsonObject DeleteSkill(string workspacePath, string skillId)
    {
        var (items, _) = ScanAll(workspacePath);
        var skill = items.FirstOrDefault(s => string.Equals(s.Id, skillId, StringComparison.Ordinal))
            ?? throw SkillsError($"skill not found: {skillId}");
        if (skill.Scope == "plugin" || skill.ReadOnly)
            throw SkillsError("plugin skills cannot be deleted");

        var filePath = skill.SourcePath ?? skill.Path;
        EnsureUnderManagedRoots(workspacePath, filePath);

        var skillDir = Path.GetDirectoryName(filePath);
        if (skillDir is not null && Directory.Exists(skillDir))
        {
            var di = new DirectoryInfo(skillDir);
            if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(skillDir, recursive: false);
            else
                Directory.Delete(skillDir, recursive: true);
        }

        return ListSkills(workspacePath);
    }

    public JsonObject SetSkillEnabled(string workspacePath, string skillId, bool enabled)
    {
        var (items, _) = ScanAll(workspacePath);
        var skill = items.FirstOrDefault(s => string.Equals(s.Id, skillId, StringComparison.Ordinal))
            ?? throw SkillsError($"skill not found: {skillId}");

        var normPath = ZCodePaths.Normalize(skill.SourcePath ?? skill.Path);
        UpdateCliConfigSkillsOverride(normPath, enabled);
        return ListSkills(workspacePath);
    }

    private (List<SkillItem> Items, JsonArray Diagnostics) ScanAll(string workspacePath)
    {
        var items = new List<SkillItem>();
        var diagnostics = new JsonArray();
        var disabledPaths = ReadDisabledSkillPaths();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        // 1. Workspace roots (walk up to .git)
        foreach (var wsRoot in CollectWorkspaceSkillRoots(workspacePath))
        {
            ScanRoot(wsRoot, Path.GetFullPath(workspacePath), "workspace", readOnly: false, disabledPaths, items, seenIds, diagnostics);
        }

        // 2. User roots (<storage_dir>/skills wins over ~/.agents/skills by folder name)
        var storageSkills = Path.Combine(ResolveStorageDir(), "skills");
        var zcodeFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(storageSkills))
        {
            var before = items.Count;
            ScanRoot(storageSkills, Path.GetFullPath(storageSkills), "user", readOnly: false, disabledPaths, items, seenIds, diagnostics);
            for (int i = before; i < items.Count; i++)
            {
                var folder = Path.GetFileName(Path.GetDirectoryName(items[i].Path) ?? string.Empty);
                if (!string.IsNullOrEmpty(folder)) zcodeFolderNames.Add(folder);
            }
        }

        var agentsSkills = Path.Combine(_paths.HomeDir, ".agents", "skills");
        if (Directory.Exists(agentsSkills))
        {
            var temp = new List<SkillItem>();
            ScanRoot(agentsSkills, Path.GetFullPath(agentsSkills), "user", readOnly: false, disabledPaths, temp, seenIds, diagnostics);
            foreach (var s in temp)
            {
                var folder = Path.GetFileName(Path.GetDirectoryName(s.Path) ?? string.Empty);
                if (!zcodeFolderNames.Contains(folder))
                    items.Add(s);
            }
        }

        return (items, diagnostics);
    }

    private void ScanRoot(
        string rootDir,
        string jailRoot,
        string scope,
        bool readOnly,
        HashSet<string> disabledPaths,
        List<SkillItem> target,
        HashSet<string> seenIds,
        JsonArray diagnostics)
    {
        if (!Directory.Exists(rootDir)) return;
        ScanDirRecursive(rootDir, jailRoot, 0, scope, readOnly, disabledPaths, target, seenIds, diagnostics);
    }

    private void ScanDirRecursive(
        string dir,
        string jailRoot,
        int depth,
        string scope,
        bool readOnly,
        HashSet<string> disabledPaths,
        List<SkillItem> target,
        HashSet<string> seenIds,
        JsonArray diagnostics)
    {
        if (depth > MaxScanDepth) return;

        var skillFile = Path.Combine(dir, "SKILL.md");
        if (File.Exists(skillFile))
        {
            try
            {
                // A SKILL.md that is a symlink, or reached through a symlinked ancestor that leaves
                // the workspace/user jail, is never read (it could point at any host file).
                if (IsUnsafeSkillFile(jailRoot, skillFile))
                {
                    diagnostics.Add((JsonNode)new JsonObject
                    {
                        ["code"] = "skill.unsafe_path",
                        ["message"] = "refusing symlinked or escaping SKILL.md",
                        ["path"] = skillFile,
                    });
                }
                else
                {
                    var fi = new FileInfo(skillFile);
                    if (fi.Length > MaxSkillBytes)
                    {
                        diagnostics.Add((JsonNode)new JsonObject
                        {
                            ["code"] = "skill.too_large",
                            ["message"] = $"skill exceeds {MaxSkillBytes} bytes",
                            ["path"] = skillFile,
                        });
                    }
                    else
                    {
                        var raw = File.ReadAllText(skillFile, Encoding.UTF8);
                        var (fmName, fmDesc, body) = ParseFrontmatter(raw);
                        var folderName = Path.GetFileName(dir);
                        var finalName = !string.IsNullOrWhiteSpace(fmName) ? fmName : folderName;
                        var finalDesc = fmDesc.Length > MaxDescriptionChars ? fmDesc[..MaxDescriptionChars] : fmDesc;
                        var normPath = ZCodePaths.Normalize(Path.GetFullPath(skillFile));
                        var id = ComputeSkillId(scope, finalName, normPath);
                        if (seenIds.Add(id))
                        {
                            bool enabled = !disabledPaths.Contains(normPath);
                            target.Add(new SkillItem(id, finalName, finalDesc, normPath, scope, enabled, readOnly, normPath, body));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                diagnostics.Add((JsonNode)new JsonObject
                {
                    ["code"] = "skill.read_failed",
                    ["message"] = ex.Message,
                    ["path"] = skillFile,
                });
            }
        }

        IEnumerable<string> subDirs;
        try { subDirs = Directory.EnumerateDirectories(dir); }
        catch { return; }

        foreach (var sub in subDirs)
        {
            var name = Path.GetFileName(sub);
            if (ExcludedDirs.Contains(name)) continue;
            if (name.StartsWith('.') && !string.Equals(name, ".system", StringComparison.Ordinal)) continue;
            // Never descend into a symlinked directory: it can reintroduce escape/loops.
            if (IsSymlinkedDirectory(sub)) continue;
            ScanDirRecursive(sub, jailRoot, depth + 1, scope, readOnly, disabledPaths, target, seenIds, diagnostics);
        }
    }

    private static bool IsSymlinkedDirectory(string dir)
    {
        try
        {
            var info = new DirectoryInfo(dir);
            return info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return true;
        }
    }

    private static bool IsUnsafeSkillFile(string jailRoot, string file)
    {
        try
        {
            FileSystemInfo info = new FileInfo(file);
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return true;
            return GitEngine.HasEscapingAncestor(jailRoot, file);
        }
        catch
        {
            return true;
        }
    }

    private List<string> CollectWorkspaceSkillRoots(string workspacePath)
    {
        var roots = new List<string>();
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
            return roots;

        var cur = Path.GetFullPath(workspacePath);
        while (!string.IsNullOrEmpty(cur))
        {
            if (ZCodePaths.SamePath(cur, _paths.HomeDir))
                break;
            roots.Add(Path.Combine(cur, ".zcode", "skills"));
            roots.Add(Path.Combine(cur, ".agents", "skills"));
            if (Directory.Exists(Path.Combine(cur, ".git")) || File.Exists(Path.Combine(cur, ".git")))
                break;
            var parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.Ordinal))
                break;
            cur = parent;
        }
        return roots;
    }

    /// <summary>
    /// Demands that <paramref name="filePath"/>, both lexically and after resolving every symlinked
    /// ancestor, lives under one of the managed skill roots and does not escape that root through a
    /// symlink. Workspace roots are additionally jailed to the workspace itself.
    /// </summary>
    private void EnsureUnderManagedRoots(string workspacePath, string filePath)
    {
        var fullFile = Path.GetFullPath(filePath);
        var realFile = Path.GetFullPath(GitEngine.RealPathOrSelf(fullFile));

        var roots = new List<(string Lexical, string Real)>();
        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            var wsReal = Path.GetFullPath(workspacePath);
            foreach (var r in CollectWorkspaceSkillRoots(workspacePath))
                roots.Add((Path.GetFullPath(r), wsReal));
        }
        foreach (var r in new[] { Path.Combine(ResolveStorageDir(), "skills"), Path.Combine(_paths.HomeDir, ".agents", "skills") })
        {
            var full = Path.GetFullPath(r);
            roots.Add((full, Path.GetFullPath(GitEngine.RealPathOrSelf(full))));
        }

        foreach (var (lexical, jail) in roots)
        {
            var realRoot = Path.GetFullPath(GitEngine.RealPathOrSelf(lexical));
            if (!ZCodePaths.PathWithin(fullFile, lexical) || !ZCodePaths.PathWithin(realFile, realRoot))
                continue;
            if (GitEngine.HasEscapingAncestor(jail, realFile) || GitEngine.HasEscapingAncestor(realRoot, realFile))
                continue;
            return;
        }

        throw SkillsError($"skill path is outside managed roots: {filePath}");
    }

    private string ResolveStorageDir()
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
        catch
        {
            // Fall back to default.
        }
        return Path.Combine(_paths.HomeDir, ".zcode");
    }

    private HashSet<string> ReadDisabledSkillPaths()
    {
        var set = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var cfgPath = Path.Combine(_paths.HomeDir, ".zcode", "cli", "config.json");
        if (!File.Exists(cfgPath)) return set;

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(cfgPath, Encoding.UTF8)) as JsonObject;
            if (root?["skills"] is JsonObject skillsObj)
            {
                foreach (var kv in skillsObj)
                {
                    if (kv.Value is JsonObject entry &&
                        entry["enable"] is JsonValue ev && ev.TryGetValue<bool>(out var b) && !b)
                    {
                        set.Add(ZCodePaths.Normalize(kv.Key));
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed config on read.
        }
        return set;
    }

    private void UpdateCliConfigSkillsOverride(string normPath, bool enabled)
    {
        var cfgPath = Path.Combine(_paths.HomeDir, ".zcode", "cli", "config.json");
        JsonObject root = new();
        if (File.Exists(cfgPath))
        {
            var text = File.ReadAllText(cfgPath, Encoding.UTF8);
            if (!string.IsNullOrWhiteSpace(text))
            {
                root = JsonNode.Parse(text) as JsonObject
                    ?? throw SkillsError("cli/config.json root must be a JSON object");
            }
        }

        if (enabled)
        {
            if (root["skills"] is JsonObject skillsObj)
            {
                skillsObj.Remove(normPath);
                if (skillsObj.Count == 0)
                    root.Remove("skills");
            }
        }
        else
        {
            if (root["skills"] is not JsonObject skillsObj)
            {
                skillsObj = new JsonObject();
                root["skills"] = skillsObj;
            }
            skillsObj[normPath] = new JsonObject { ["enable"] = false };
        }

        var dir = Path.GetDirectoryName(cfgPath)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".config.json.tmp-{Environment.ProcessId}-{DateTimeOffset.UtcNow.Ticks}");
        var bytes = Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            File.Move(tmp, cfgPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public static (string Name, string Description, string Body) ParseFrontmatter(string raw)
    {
        var normalized = raw.Replace("\r\n", "\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
            return (string.Empty, string.Empty, normalized.Trim());

        int endIdx = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (endIdx < 0)
            return (string.Empty, string.Empty, normalized.Trim());

        var header = normalized[4..endIdx];
        var afterFence = endIdx + 4;
        if (afterFence < normalized.Length && normalized[afterFence] == '\n') afterFence++;
        var body = normalized[afterFence..].Trim();

        string name = string.Empty;
        string description = string.Empty;
        string? activeKey = null;

        foreach (var line in header.Split('\n'))
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t') && activeKey == "description")
            {
                description = string.IsNullOrEmpty(description) ? line.Trim() : description + " " + line.Trim();
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0) { activeKey = null; continue; }
            var key = line[..colon].Trim().ToLowerInvariant();
            var val = Unquote(line[(colon + 1)..].Trim());
            activeKey = key;

            if (key == "name") name = val;
            else if (key == "description") description = val;
        }

        return (name, description, body);
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s[1..^1].Replace("\\n", "\n").Replace("\\\"", "\"").Replace("\\\\", "\\");
        return s;
    }

    private static void ValidateSkillName(string name)
    {
        if (name.Length is < 1 or > 64 || name.StartsWith('-') || name.EndsWith('-'))
            throw SkillsError($"invalid skill name '{name}': must match [a-z0-9-]{{1,64}}");
        foreach (char c in name)
        {
            if (!(c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
                throw SkillsError($"invalid skill name '{name}': must match [a-z0-9-]{{1,64}}");
        }
    }

    public static string ComputeSkillId(string scope, string name, string normalizedPath)
    {
        var hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath))).ToLowerInvariant();
        return $"glm:{scope}:{name}:{hex[..12]}";
    }

    private static HostRpcException SkillsError(string message) =>
        new(HostErrorCodes.SkillsError, message, "skills.error", retryable: false);
}
