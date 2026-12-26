using System.Text;
using System.Text.Json.Nodes;
using ZCode.Host.Host;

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
        var path = ResolveSafePath(root, name, mustExist: true);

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
        var path = ResolveSafePath(root, name, mustExist: false);

        var tmpPath = Path.Combine(root, $".{name}.{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.tmp");
        using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes);
            fs.Flush();
        }
        File.Move(tmpPath, path, overwrite: true);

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
        var path = ResolveSafePath(root, name, mustExist: false);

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

    private static string ResolveSafePath(string root, string name, bool mustExist)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, name));
        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null || !ZCodePaths.SamePath(parent, fullRoot))
            throw MemoryError("memory.unsafe-path", $"memory path escapes root: {name}");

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
