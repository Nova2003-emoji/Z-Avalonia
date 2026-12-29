using System.Text;
using System.Text.Json.Nodes;
using ZCode.Host.Host;
using ZCode.Host.SystemIo;

namespace ZCode.Host.Storage;

/// <summary>
/// Pure .NET 10 NativeAOT port of <c>zcode-core/src/memory.rs</c>.
/// Manages plain Markdown memory files under <c>&lt;home&gt;/.zcode/memories/*.md</c> (<c>global</c>)
/// and <c>&lt;workspace&gt;/.zcode/memories/*.md</c> (<c>workspace</c>/<c>project</c>) with strict
/// name validation, 1 MiB cap, symlink refusal, and atomic writes.
/// </summary>
public sealed class MemoryStore
{
    public const int MaxMemoryBytes = 1_048_576;
    public const int MaxNameBytes = 128;
    public const int MaxPreviewChars = 240;

    private readonly ZCodePaths _paths;

    public MemoryStore(ZCodePaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    public JsonObject List(string workspacePath, string? scopeFilter)
    {
        var scopes = ResolveScopeList(scopeFilter);
        var entries = new List<(string Scope, string Name, JsonObject Obj)>();
        var warnings = new JsonArray();

        foreach (var scope in scopes)
        {
            var dir = RootDir(workspacePath, scope, createIfMissing: false);
            if (!Directory.Exists(dir)) continue;

            // A symlinked `<ws>/.zcode` or `<ws>/.zcode/memories` must not be enumerated: it could
            // point at any directory on the host.
            if (IsUnsafeScopeRoot(ScopeJail(workspacePath, scope), dir, out var reason))
            {
                warnings.Add((JsonNode)JsonValue.Create($"memory: skipped {scope} root: {reason}")!);
                continue;
            }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly); }
            catch (Exception ex)
            {
                warnings.Add((JsonNode)JsonValue.Create($"memory: list {scope}: {ex.Message}")!);
                continue;
            }

            foreach (var file in files)
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        warnings.Add((JsonNode)JsonValue.Create($"memory: skipped symlink {fi.Name}")!);
                        continue;
                    }
                    if (fi.Length > MaxMemoryBytes)
                    {
                        warnings.Add((JsonNode)JsonValue.Create($"memory: skipped oversized {fi.Name}")!);
                        continue;
                    }

                    var content = File.ReadAllText(file, Encoding.UTF8);
                    var preview = content.Length > MaxPreviewChars ? content[..MaxPreviewChars] : content;
                    long updatedAt = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();

                    entries.Add((scope, fi.Name, new JsonObject
                    {
                        ["scope"] = scope,
                        ["name"] = fi.Name,
                        ["sizeBytes"] = fi.Length,
                        ["updatedAt"] = updatedAt,
                        ["preview"] = preview,
                    }));
                }
                catch (Exception ex)
                {
                    warnings.Add((JsonNode)JsonValue.Create($"memory: read {Path.GetFileName(file)}: {ex.Message}")!);
                }
            }
        }

        entries.Sort((a, b) =>
        {
            int c = string.Compare(a.Scope, b.Scope, StringComparison.Ordinal);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
        });

        var memoriesArr = new JsonArray();
        foreach (var e in entries) memoriesArr.Add((JsonNode)e.Obj);

        return new JsonObject
        {
            ["memories"] = memoriesArr,
            ["warnings"] = warnings,
        };
    }

    public JsonObject Read(string workspacePath, string rawScope, string rawName)
    {
        var scope = NormalizeScope(rawScope);
        var name = NormalizeName(rawName);
        var root = RootDir(workspacePath, scope, createIfMissing: false);
        var path = ResolveSafePath(root, name, mustExist: true, ScopeJail(workspacePath, scope));

        var fi = new FileInfo(path);
        if (fi.Length > MaxMemoryBytes)
            throw MemoryError("memory.too-large", $"memory exceeds {MaxMemoryBytes} bytes");

        var content = File.ReadAllText(path, Encoding.UTF8);
        long updatedAt = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        return new JsonObject
        {
            ["scope"] = scope,
            ["name"] = name,
            ["sizeBytes"] = fi.Length,
            ["updatedAt"] = updatedAt,
            ["content"] = content,
        };
    }

    public JsonObject Save(string workspacePath, string rawScope, string rawName, string content)
    {
        var scope = NormalizeScope(rawScope);
        var name = NormalizeName(rawName);
        var bytes = Encoding.UTF8.GetBytes(content);
        if (bytes.Length > MaxMemoryBytes)
            throw MemoryError("memory.too-large", $"memory content exceeds {MaxMemoryBytes} bytes");

        var root = RootDir(workspacePath, scope, createIfMissing: true);
        var path = ResolveSafePath(root, name, mustExist: false, ScopeJail(workspacePath, scope));

        var tmpPath = Path.Combine(root, $".{name}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush();
            }
            File.Move(tmpPath, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }

        var fi = new FileInfo(path);
        long updatedAt = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        return new JsonObject
        {
            ["saved"] = true,
            ["memory"] = new JsonObject
            {
                ["scope"] = scope,
                ["name"] = name,
                ["sizeBytes"] = fi.Length,
                ["updatedAt"] = updatedAt,
            },
        };
    }

    public JsonObject Delete(string workspacePath, string rawScope, string rawName)
    {
        var scope = NormalizeScope(rawScope);
        var name = NormalizeName(rawName);
        var root = RootDir(workspacePath, scope, createIfMissing: false);
        var path = ResolveSafePath(root, name, mustExist: false, ScopeJail(workspacePath, scope));

        if (!File.Exists(path))
            throw MemoryError("memory.not-found", $"memory: not found ({name})");

        File.Delete(path);
        return new JsonObject
        {
            ["deleted"] = true,
            ["scope"] = scope,
            ["name"] = name,
        };
    }

    public JsonObject Clear(string workspacePath, string rawScope)
    {
        var scope = NormalizeScope(rawScope);
        var root = RootDir(workspacePath, scope, createIfMissing: false);
        long cleared = 0, skipped = 0;

        if (Directory.Exists(root))
        {
            foreach (var file in Directory.EnumerateFiles(root, "*.md", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        skipped++;
                        continue;
                    }
                    File.Delete(file);
                    cleared++;
                }
                catch
                {
                    skipped++;
                }
            }
        }

        return new JsonObject
        {
            ["cleared"] = cleared,
            ["skipped"] = skipped,
            ["scope"] = scope,
        };
    }

    private string RootDir(string workspacePath, string scope, bool createIfMissing)
    {
        var dir = scope == "global"
            ? Path.Combine(_paths.HomeDir, ".zcode", "memories")
            : Path.Combine(workspacePath, ".zcode", "memories");
        if (createIfMissing) Directory.CreateDirectory(dir);
        return Path.GetFullPath(dir);
    }

    /// <summary>
    /// Jail root for a scope: <c>&lt;ws&gt;/.zcode</c> for workspace memories, <c>&lt;home&gt;/.zcode</c>
    /// for global ones. Every component from here down to the memory file must stay real.
    /// </summary>
    private string ScopeJail(string workspacePath, string scope) =>
        scope == "global"
            ? Path.GetFullPath(Path.Combine(_paths.HomeDir, ".zcode"))
            : Path.GetFullPath(Path.Combine(workspacePath, ".zcode"));

    /// <summary>
    /// True when the scope root (or any ancestor between the jail and the root) is a symlink, or
    /// the root resolves outside the jail. Used before enumerating a directory.
    /// </summary>
    private static bool IsUnsafeScopeRoot(string jail, string root, out string reason)
    {
        reason = string.Empty;
        try
        {
            var fullJail = Path.GetFullPath(jail);

            // The jail itself (`<ws>/.zcode`) is normally created by us: if it is a symlink or is
            // hidden behind a symlinked ancestor that leaves the jail, nothing below it is trusted.
            if (IsSymlink(fullJail) || GitEngine.HasEscapingAncestor(fullJail, root))
            {
                reason = "symlinked ancestor directory";
                return true;
            }

            var realJail = Path.GetFullPath(GitEngine.RealPathOrSelf(fullJail));
            var realRoot = Path.GetFullPath(GitEngine.RealPathOrSelf(root));
            if (!ZCodePaths.PathWithin(realRoot, realJail))
            {
                reason = "root resolves outside the workspace jail";
                return true;
            }

            // Any remaining component between the jail and the root must also be a real directory.
            if (HasSymlinkedComponent(Path.GetFullPath(root), fullJail))
            {
                reason = "symlinked ancestor directory";
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return true;
        }
    }

    private static bool IsSymlink(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (!info.Exists && info.LinkTarget is null)
                return false;
            return info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Walks from <paramref name="fromJail"/> down to <paramref name="target"/> (lexical paths) and
    /// returns true when any existing component along the way is a symlink / reparse point. The
    /// loop compares full path strings so a lexical path that equals the jail is handled uniformly.
    /// </summary>
    private static bool HasSymlinkedComponent(string target, string fromJail)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normJail = GitEngine.NormalizePath(Path.GetFullPath(fromJail)).TrimEnd('/');
        var normTarget = GitEngine.NormalizePath(Path.GetFullPath(target)).TrimEnd('/');
        if (!normTarget.StartsWith(normJail, cmp))
            return false;

        var current = normJail;
        foreach (var segment in normTarget[(normJail.Length == 0 ? 0 : normJail.Length + 1)..]
                     .Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + segment;
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return true;
        }
        return false;
    }

    private static string ResolveSafePath(string root, string name, bool mustExist, string? jail = null)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, name));
        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null || !ZCodePaths.SamePath(parent, fullRoot))
            throw MemoryError("memory.unsafe-path", $"memory path escapes root: {name}");

        // The scope root must not be reached through a symlinked `.zcode` ancestor, and the root
        // itself must resolve back inside the jail.
        if (jail is not null && IsUnsafeScopeRoot(jail, fullRoot, out var why))
            throw MemoryError("memory.unsafe-path", $"memory refuses unsafe root: {why}");

        if (File.Exists(fullPath))
        {
            var fi = new FileInfo(fullPath);
            if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw MemoryError("memory.unsafe-path", $"memory refuses symlink: {name}");
        }
        else if (mustExist)
        {
            throw MemoryError("memory.invalid", $"memory: stat {name}: file does not exist");
        }

        return fullPath;
    }

    private static string[] ResolveScopeList(string? scopeFilter) =>
        string.IsNullOrWhiteSpace(scopeFilter)
            ? ["global", "workspace"]
            : [NormalizeScope(scopeFilter)];

    private static string NormalizeScope(string raw)
    {
        return raw.Trim().ToLowerInvariant() switch
        {
            "global" => "global",
            "workspace" or "project" => "workspace",
            _ => throw MemoryError("memory.invalid", $"invalid memory scope: {raw}"),
        };
    }

    private static string NormalizeName(string raw)
    {
        if (raw.Any(char.IsControl))
            throw MemoryError("memory.invalid", "memory name contains control characters");
        var trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw MemoryError("memory.invalid", "memory name is empty");
        if (trimmed.StartsWith('.') || trimmed.Contains("..", StringComparison.Ordinal))
            throw MemoryError("memory.unsafe-path", $"invalid memory name: {trimmed}");

        foreach (char c in trimmed)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                throw MemoryError("memory.invalid", $"invalid character in memory name: {trimmed}");
        }

        if (!trimmed.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            trimmed += ".md";

        if (Encoding.UTF8.GetByteCount(trimmed) > MaxNameBytes)
            throw MemoryError("memory.invalid", $"memory name exceeds {MaxNameBytes} bytes");

        return trimmed;
    }

    private static HostRpcException MemoryError(string subCode, string message) =>
        new(HostErrorCodes.MemoryError, message, subCode, retryable: false);
}
