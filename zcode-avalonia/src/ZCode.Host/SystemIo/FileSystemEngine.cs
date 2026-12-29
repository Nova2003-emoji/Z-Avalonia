using System.Buffers;
using System.Text;
using ZCode.Host.Host;

namespace ZCode.Host.SystemIo;

public sealed record FsEntryInfo(
    string Name,
    string Path,
    string RelativePath,
    string Kind,
    long Size,
    long MtimeMs,
    bool IsSymlink);

public sealed record FsListInfo(
    string Path,
    string RelativePath,
    List<FsEntryInfo> Entries,
    bool Truncated);

public sealed record FsReadInfo(
    string Path,
    string RelativePath,
    string Content,
    long Offset,
    long BytesRead,
    long TotalBytes,
    bool Truncated,
    bool IsBinary,
    long MtimeMs);

public sealed record FsWriteInfo(
    string Path,
    string RelativePath,
    long BytesWritten,
    long MtimeMs);

public sealed record FsSearchItemInfo(
    string Path,
    string RelativePath,
    long? Line,
    string Preview);

public sealed record FsSearchInfo(
    List<FsSearchItemInfo> Items,
    bool Truncated,
    string Query,
    string Mode);

/// <summary>
/// Pure .NET implementation of <c>zcode-core/src/fsservice.rs</c> and <c>files.rs</c>.
/// Provides workspace-jailed directory listing, binary-safe text reading, atomic writing,
/// and file/content search with <c>.zcodeignore</c>/<c>.gitignore</c> filtering.
/// </summary>
public sealed class FileSystemEngine
{
    public const int MaxTreeEntries = 5_000;
    public const int MaxTreeDepth = 8;
    public const int MaxSearchResults = 1_000;
    public const int MaxSearchFiles = 20_000;
    public const long MaxSearchFileBytes = 2 * 1024 * 1024;
    public const long MaxWriteBytes = 4 * 1024 * 1024;
    public const int DefaultTextReadBytes = 128 * 1024;
    public const int MaxTextReadBytes = 256 * 1024;
    private const int MaxPreviewChars = 240;

    private static readonly string[] BuiltinIgnoredDirs =
    [
        ".git", ".hg", ".svn", "node_modules", "target", "dist", "build", "out",
        ".next", ".nuxt", ".cache", "__pycache__", ".pytest_cache", ".mypy_cache",
        ".venv", "venv", "coverage", ".idea",
    ];

    /// <summary><c>SearchValues</c> for path-separator scanning: vectorised, allocation-free.</summary>
    private static readonly SearchValues<char> Separators = SearchValues.Create("/\\");

    public (string RootReal, string ResolvedPath, string RelativePath) ResolveInWorkspace(
        string workspacePath,
        string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
            throw FsError("fs.workspace-unavailable", $"workspace root does not exist: {workspacePath}");

        var rootReal = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(workspacePath)).TrimEnd('/');
        var trimmed = (rawPath ?? "").Trim();

        // Reject any ".." segment before joining
        if (ContainsParentDirComponent(trimmed))
            throw FsError("fs.path-traversal", "parent components are not allowed");

        if (IsBareRoot(trimmed))
            return (rootReal, rootReal, "");

        string candidate;
        if (IsFullyQualifiedPath(trimmed))
        {
            candidate = trimmed;
        }
        else if (trimmed.StartsWith('/') || trimmed.StartsWith('\\'))
        {
            var stripped = trimmed.TrimStart('/', '\\');
            candidate = string.IsNullOrEmpty(stripped) ? rootReal : Path.Combine(rootReal, stripped);
        }
        else
        {
            candidate = Path.Combine(rootReal, trimmed);
        }

        string resolved;
        if (File.Exists(candidate) || Directory.Exists(candidate))
        {
            resolved = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(candidate)).TrimEnd('/');
        }
        else
        {
            var full = Path.GetFullPath(candidate);
            var parent = Path.GetDirectoryName(full);
            var leaf = Path.GetFileName(full);
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(leaf))
                throw FsError("fs.invalid-path", $"invalid path: {rawPath}");

            var resolvedParent = Directory.Exists(parent)
                ? GitEngine.NormalizePath(GitEngine.RealPathOrSelf(parent)).TrimEnd('/')
                : GitEngine.NormalizePath(parent).TrimEnd('/');
            resolved = $"{resolvedParent}/{leaf}";
        }

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(resolved, rootReal, cmp)
            && !resolved.StartsWith(rootReal + "/", cmp))
        {
            throw FsError("fs.outside-workspace", "path escapes the workspace");
        }

        var rel = string.Equals(resolved, rootReal, cmp)
            ? ""
            : resolved[(rootReal.Length + 1)..];
        return (rootReal, resolved, rel);
    }

    public FsListInfo List(string workspacePath, string? path, int depth = 1)
    {
        var (rootReal, targetPath, relPath) = ResolveInWorkspace(workspacePath, path);
        if (GitEngine.HasEscapingAncestor(rootReal, targetPath))
            throw FsError("fs.outside-workspace", $"path escapes the workspace through a symlinked directory: {relPath}");
        if (!Directory.Exists(targetPath))
            throw FsError("fs.not-a-directory", $"not a directory: {relPath}");

        int clampedDepth = Math.Clamp(depth, 1, MaxTreeDepth);
        var ignores = IgnoreRules.Load(rootReal);
        var entries = new List<FsEntryInfo>();
        bool truncated = false;

        if (clampedDepth <= 1)
        {
            CollectSingleLevel(rootReal, targetPath, ignores, entries, ref truncated);
        }
        else
        {
            WalkRecursive(rootReal, targetPath, ignores, 0, clampedDepth, entries, ref truncated);
        }

        entries.Sort(static (a, b) =>
        {
            int dirCmp = (b.Kind == "directory" ? 1 : 0).CompareTo(a.Kind == "directory" ? 1 : 0);
            if (dirCmp != 0)
                return dirCmp;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        if (entries.Count >= MaxTreeEntries)
        {
            truncated = true;
            if (entries.Count > MaxTreeEntries)
                entries.RemoveRange(MaxTreeEntries, entries.Count - MaxTreeEntries);
        }

        return new FsListInfo(targetPath, relPath, entries, truncated);
    }

    public FsReadInfo Read(string workspacePath, string path, long? maxBytes = null)
    {
        var (rootReal, targetPath, relPath) = ResolveInWorkspace(workspacePath, path);
        // A symlinked ancestor directory inside the workspace may point outside it; refuse to read
        // through that escape even though the lexical path looked rooted.
        if (GitEngine.HasEscapingAncestor(rootReal, targetPath))
            throw FsError("fs.outside-workspace", $"path escapes the workspace through a symlinked directory: {relPath}");
        if (Directory.Exists(targetPath))
            throw FsError("fs.is-directory", $"path is a directory: {relPath}");
        if (!File.Exists(targetPath))
            throw FsError("fs.read", $"file not found: {relPath}");

        var fi = new FileInfo(targetPath);
        long totalBytes = fi.Length;
        long mtimeMs = ToUnixMs(fi.LastWriteTimeUtc);

        int limit = maxBytes.HasValue
            ? (int)Math.Clamp(maxBytes.Value, 1, MaxTextReadBytes)
            : MaxTextReadBytes;

        int toRead = (int)Math.Min(totalBytes, limit);
        // Pooled scratch buffer: it never escapes this method (content is materialised as a string).
        var buf = ArrayPool<byte>.Shared.Rent(Math.Max(toRead, 1));
        try
        {
            int bytesRead = 0;
            try
            {
                using var fs = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                while (bytesRead < toRead)
                {
                    int n = fs.Read(buf, bytesRead, toRead - bytesRead);
                    if (n <= 0) break;
                    bytesRead += n;
                }
            }
            catch (Exception ex)
            {
                throw FsError("fs.read", ex.Message);
            }

            bool truncated = bytesRead < totalBytes;
            var length = bytesRead;
            if (truncated && !IsProbablyBinary(new ReadOnlySpan<byte>(buf, 0, bytesRead)))
            {
                // The read stopped mid-sequence: back off over 0–3 continuation bytes so a truncated
                // CJK file never decodes its last character into U+FFFD.
                length -= SplitTrailingUtf8Tail(new ReadOnlySpan<byte>(buf, 0, bytesRead));
            }

            var bytes = new ReadOnlySpan<byte>(buf, 0, length);
            bool isBinary = IsProbablyBinary(bytes);
            string content = isBinary ? "" : Encoding.UTF8.GetString(bytes);

            return new FsReadInfo(targetPath, relPath, content, 0, bytesRead, totalBytes, truncated, isBinary, mtimeMs);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public FsWriteInfo Write(string workspacePath, string path, string content)
    {
        var (rootReal, targetPath, relPath) = ResolveInWorkspace(workspacePath, path);
        if (Directory.Exists(targetPath))
            throw FsError("fs.is-directory", $"path is a directory: {relPath}");

        var parentDir = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrEmpty(parentDir) || !Directory.Exists(parentDir))
            throw FsError("fs.parent-missing", "parent directory does not exist");

        EnsureNoSymlink(rootReal, targetPath);

        var bytes = Encoding.UTF8.GetBytes(content);
        if (bytes.LongLength > MaxWriteBytes)
            throw FsError("fs.too-large", $"file size {bytes.LongLength} exceeds max write limit ({MaxWriteBytes} bytes)");

        var fileName = Path.GetFileName(targetPath);
        var tempPath = Path.Combine(parentDir, $".{fileName}.{Environment.ProcessId}-{DateTimeOffset.UtcNow.Ticks}.tmp");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: false);
            }
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw FsError("fs.write", ex.Message);
        }

        var fi = new FileInfo(targetPath);
        return new FsWriteInfo(targetPath, relPath, bytes.LongLength, ToUnixMs(fi.LastWriteTimeUtc));
    }

    public FsSearchInfo Search(
        string workspacePath,
        string query,
        string? scopePath = null,
        string? mode = null,
        int? limit = null,
        bool caseSensitive = false)
    {
        var trimmedQuery = (query ?? "").Trim();
        if (string.IsNullOrEmpty(trimmedQuery))
            throw FsError("fs.search", "query is required");

        var (rootReal, scopeReal, scopeRel) = ResolveInWorkspace(workspacePath, scopePath);
        if (GitEngine.HasEscapingAncestor(rootReal, scopeReal))
            throw FsError("fs.outside-workspace", $"search scope escapes the workspace through a symlinked directory: {scopeRel}");
        if (!Directory.Exists(scopeReal))
            throw FsError("fs.search", "search scope is not a directory");

        var normalizedMode = string.Equals(mode, "file", StringComparison.Ordinal) ? "file" : "content";
        int clampedLimit = Math.Clamp(limit ?? 200, 1, MaxSearchResults);
        var cmp = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        var ignores = IgnoreRules.Load(rootReal);
        var items = new List<FsSearchItemInfo>();
        bool truncated = false;
        int filesSeen = 0;

        var stack = new Stack<string>();
        stack.Push(scopeReal);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateFileSystemEntries(dir);
            }
            catch
            {
                continue;
            }

            foreach (var child in children)
            {
                var normChild = GitEngine.NormalizePath(child);
                var name = Path.GetFileName(normChild);
                if (string.IsNullOrEmpty(name))
                    continue;

                var rel = normChild.Length > rootReal.Length + 1
                    ? normChild[(rootReal.Length + 1)..]
                    : name;

                FileSystemInfo fsi;
                bool isDir;
                bool isSymlink;
                try
                {
                    if (Directory.Exists(child))
                    {
                        var di = new DirectoryInfo(child);
                        isSymlink = di.LinkTarget is not null;
                        isDir = !isSymlink;
                        fsi = di;
                    }
                    else
                    {
                        var fi = new FileInfo(child);
                        isSymlink = fi.LinkTarget is not null;
                        isDir = false;
                        fsi = fi;
                    }
                }
                catch
                {
                    continue;
                }

                if (ignores.IsIgnored(rel, name, isDir))
                    continue;

                if (isDir)
                {
                    int depthCount = rel.Count(c => c == '/');
                    if (depthCount < MaxTreeDepth)
                        stack.Push(child);
                    continue;
                }

                if (isSymlink)
                    continue;

                filesSeen++;
                if (filesSeen > MaxSearchFiles)
                {
                    truncated = true;
                    break;
                }

                if (normalizedMode == "file")
                {
                    if (name.Contains(trimmedQuery, cmp) || rel.Contains(trimmedQuery, cmp))
                    {
                        items.Add(new FsSearchItemInfo(normChild, rel, null, name));
                        if (items.Count >= clampedLimit)
                        {
                            truncated = true;
                            break;
                        }
                    }
                }
                else
                {
                    if (fsi is FileInfo fi && fi.Length <= MaxSearchFileBytes && fi.Length > 0)
                    {
                        if (TrySearchFileContent(child, trimmedQuery, cmp, out long lineNo, out string preview))
                        {
                            items.Add(new FsSearchItemInfo(normChild, rel, lineNo, preview));
                            if (items.Count >= clampedLimit)
                            {
                                truncated = true;
                                break;
                            }
                        }
                    }
                }
            }

            if (truncated)
                break;
        }

        return new FsSearchInfo(items, truncated, trimmedQuery, normalizedMode);
    }

    private static bool TrySearchFileContent(
        string filePath,
        string query,
        StringComparison comparison,
        out long lineNo,
        out string preview)
    {
        lineNo = 0;
        preview = "";
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(filePath);
        }
        catch
        {
            return false;
        }

        if (Array.IndexOf(bytes, (byte)0) >= 0)
            return false;

        var text = Encoding.UTF8.GetString(bytes);
        int idx = 0;
        long currentLine = 1;
        while (idx <= text.Length)
        {
            int nl = text.IndexOf('\n', idx);
            string line = nl >= 0 ? text[idx..nl] : text[idx..];
            if (line.Contains(query, comparison))
            {
                var trimmed = line.Trim();
                if (trimmed.Length > MaxPreviewChars)
                    trimmed = trimmed[..MaxPreviewChars];
                lineNo = currentLine;
                preview = trimmed;
                return true;
            }
            if (nl < 0)
                break;
            idx = nl + 1;
            currentLine++;
        }

        return false;
    }

    private static void CollectSingleLevel(
        string rootReal,
        string dirPath,
        IgnoreRules ignores,
        List<FsEntryInfo> outEntries,
        ref bool truncated)
    {
        int rawCount = 0;
        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateFileSystemEntries(dirPath);
        }
        catch
        {
            return;
        }

        foreach (var child in children)
        {
            rawCount++;
            if (rawCount > MaxTreeEntries)
            {
                truncated = true;
                break;
            }

            if (TryBuildEntry(rootReal, child, ignores, out var entry))
                outEntries.Add(entry);
        }
    }

    private static void WalkRecursive(
        string rootReal,
        string dirPath,
        IgnoreRules ignores,
        int level,
        int maxDepth,
        List<FsEntryInfo> outEntries,
        ref bool truncated)
    {
        if (level >= maxDepth || outEntries.Count >= MaxTreeEntries)
        {
            if (outEntries.Count >= MaxTreeEntries)
                truncated = true;
            return;
        }

        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateFileSystemEntries(dirPath);
        }
        catch
        {
            return;
        }

        foreach (var child in children)
        {
            if (outEntries.Count >= MaxTreeEntries)
            {
                truncated = true;
                return;
            }

            if (!TryBuildEntry(rootReal, child, ignores, out var entry))
                continue;

            outEntries.Add(entry);
            if (entry.Kind == "directory" && !entry.IsSymlink && level + 1 < maxDepth)
            {
                WalkRecursive(rootReal, child, ignores, level + 1, maxDepth, outEntries, ref truncated);
            }
        }
    }

    private static bool TryBuildEntry(
        string rootReal,
        string fullPath,
        IgnoreRules ignores,
        out FsEntryInfo entry)
    {
        entry = default!;
        var norm = GitEngine.NormalizePath(fullPath);
        var name = Path.GetFileName(norm);
        if (string.IsNullOrEmpty(name))
            return false;

        var rel = norm.Length > rootReal.Length + 1
            ? norm[(rootReal.Length + 1)..]
            : name;

        try
        {
            bool isSymlink;
            bool isDir;
            long size;
            long mtimeMs;

            var attrs = File.GetAttributes(fullPath);
            isSymlink = (attrs & FileAttributes.ReparsePoint) != 0;
            if (!isSymlink && (attrs & FileAttributes.Directory) != 0)
            {
                var di = new DirectoryInfo(fullPath);
                isSymlink = di.LinkTarget is not null;
                isDir = !isSymlink;
                size = 0;
                mtimeMs = ToUnixMs(di.LastWriteTimeUtc);
            }
            else
            {
                var fi = new FileInfo(fullPath);
                if (fi.LinkTarget is not null)
                    isSymlink = true;
                isDir = false;
                size = isSymlink ? 0 : (fi.Exists ? fi.Length : 0);
                mtimeMs = fi.Exists ? ToUnixMs(fi.LastWriteTimeUtc) : 0;
            }

            if (ignores.IsIgnored(rel, name, isDir))
                return false;

            entry = new FsEntryInfo(name, norm, rel, isDir ? "directory" : "file", size, mtimeMs, isSymlink);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Number of trailing bytes (0–3) that form an incomplete UTF-8 sequence at the end of a
    /// truncated buffer, so they can be dropped before decoding.
    /// </summary>
    public static int SplitTrailingUtf8Tail(ReadOnlySpan<byte> bytes)
    {
        for (var back = 1; back <= 3 && back <= bytes.Length; back++)
        {
            var b = bytes[^back];
            if ((b & 0xC0) == 0x80) continue; // continuation byte, keep scanning backwards
            if ((b & 0x80) == 0) return 0;    // plain ASCII ends the sequence cleanly
            var expected = (b & 0xE0) == 0xC0 ? 2 : (b & 0xF0) == 0xE0 ? 3 : (b & 0xF8) == 0xF0 ? 4 : 0;
            if (expected == 0) return 0;      // invalid lead byte: leave the bytes as-is
            return back < expected ? back : 0; // dropped only when the sequence really is incomplete
        }

        return 0;
    }

    public static bool IsProbablyBinary(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return false;

        int suspicious = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (b == 0)
                return true;
            if ((b >= 1 && b <= 8) || (b >= 14 && b <= 31) || b == 127)
                suspicious++;
        }

        return suspicious * 10 > bytes.Length * 3;
    }

    private static void EnsureNoSymlink(string rootReal, string targetPath)
    {
        if (File.Exists(targetPath))
        {
            var fi = new FileInfo(targetPath);
            if (fi.LinkTarget is not null || (fi.Attributes & FileAttributes.ReparsePoint) != 0)
                throw FsError("fs.symlink", "refusing to write through symlink");
        }

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var cur = Path.GetDirectoryName(targetPath);
        while (!string.IsNullOrEmpty(cur))
        {
            var curNorm = GitEngine.NormalizePath(cur).TrimEnd('/');
            if (string.Equals(curNorm, rootReal, cmp))
                break;
            if (Directory.Exists(cur))
            {
                var di = new DirectoryInfo(cur);
                if (di.LinkTarget is not null || (di.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw FsError("fs.symlink", $"refusing to traverse symlink ancestor: {cur}");
            }
            cur = Path.GetDirectoryName(cur);
        }
    }

    private static bool ContainsParentDirComponent(string path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        // Zero-allocation segment scan (mirrors string.Split(['/', '\\']) without the array).
        foreach (var range in path.AsSpan().SplitAny(Separators))
        {
            if (path.AsSpan(range).SequenceEqual(".."))
                return true;
        }
        return false;
    }

    private static bool IsBareRoot(string path)
    {
        if (string.IsNullOrEmpty(path))
            return true;
        foreach (var c in path)
        {
            if (c != '/' && c != '\\')
                return false;
        }
        return true;
    }

    private static bool IsFullyQualifiedPath(string path)
    {
        if (OperatingSystem.IsWindows())
            return Path.IsPathFullyQualified(path);
        return path.StartsWith('/');
    }

    private static long ToUnixMs(DateTime utc)
    {
        try
        {
            return new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        }
        catch
        {
            return 0;
        }
    }

    public static HostRpcException FsError(string domainCode, string detail) =>
        new(HostErrorCodes.FsError, $"{domainCode}: {detail}", domainCode, retryable: false);

    private sealed class IgnoreRules
    {
        private readonly List<(string Pattern, bool DirOnly, bool HasSlash)> _rules = [];

        public static IgnoreRules Load(string rootReal)
        {
            var rules = new IgnoreRules();
            foreach (var dir in BuiltinIgnoredDirs)
                rules._rules.Add((dir, DirOnly: true, HasSlash: false));

            rules.LoadFile(Path.Combine(rootReal, ".zcodeignore"));
            rules.LoadFile(Path.Combine(rootReal, ".gitignore"));
            return rules;
        }

        private void LoadFile(string filePath)
        {
            if (!File.Exists(filePath))
                return;
            try
            {
                foreach (var raw in File.ReadLines(filePath))
                {
                    var line = raw.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith('!'))
                        continue;

                    bool dirOnly = line.EndsWith('/');
                    var pat = line.Trim('/');
                    if (string.IsNullOrEmpty(pat))
                        continue;

                    // Collapse "**" to "*"
                    while (pat.Contains("**", StringComparison.Ordinal))
                        pat = pat.Replace("**", "*", StringComparison.Ordinal);

                    _rules.Add((pat, dirOnly, pat.Contains('/')));
                }
            }
            catch
            {
            }
        }

        public bool IsIgnored(string relativePath, string name, bool isDir)
        {
            foreach (var (pat, dirOnly, hasSlash) in _rules)
            {
                if (dirOnly && !isDir)
                    continue;

                if (hasSlash)
                {
                    if (WildcardMatch(pat, relativePath)
                        || relativePath.StartsWith(pat + "/", StringComparison.Ordinal))
                        return true;
                }
                else
                {
                    if (WildcardMatch(pat, name))
                        return true;
                }
            }
            return false;
        }

        private static bool WildcardMatch(string pattern, string text)
        {
            int p = 0, t = 0, starIdx = -1, matchIdx = 0;
            while (t < text.Length)
            {
                if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]))
                {
                    p++;
                    t++;
                }
                else if (p < pattern.Length && pattern[p] == '*')
                {
                    starIdx = p++;
                    matchIdx = t;
                }
                else if (starIdx != -1)
                {
                    p = starIdx + 1;
                    t = ++matchIdx;
                }
                else
                {
                    return false;
                }
            }

            while (p < pattern.Length && pattern[p] == '*')
                p++;
            return p == pattern.Length;
        }
    }
}
