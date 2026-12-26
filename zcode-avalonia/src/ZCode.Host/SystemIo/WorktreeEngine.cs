using System.Security.Cryptography;
using System.Text;
using ZCode.Host.Host;

namespace ZCode.Host.SystemIo;

public sealed record WorktreeEntryInfo(
    string Path,
    string Bucket,
    string SourceRoot,
    string? Head,
    string? BranchName,
    string State,
    bool? Dirty,
    bool? OnlyIgnored);

public sealed record WorktreeErrorInfo(string Code, string? Detail = null);

public sealed record WorktreeListInfo(string? SourceRoot, List<WorktreeEntryInfo> Worktrees);

public sealed record WorktreeCreateInfo(
    bool Ok,
    WorktreeEntryInfo? Worktree,
    string? Cwd,
    WorktreeErrorInfo? Error);

public sealed record WorktreeRemoveInfo(bool Ok, WorktreeErrorInfo? Error);

/// <summary>
/// Pure .NET implementation of <c>zcode-core/src/worktree.rs</c>.
/// Manages linked worktrees under <c>&lt;home&gt;/.zcode/worktrees/&lt;4-hex&gt;/&lt;repo-name&gt;</c>.
/// </summary>
public sealed class WorktreeEngine
{
    private const int GitTimeoutMs = 15_000;
    private const int AddTimeoutMs = 600_000;
    private const int RemoveTimeoutMs = 300_000;
    private const int MaxBucketAttempts = 64;
    private const int MaxCarryPatchBytes = 64 * 1024 * 1024;
    private const int MaxErrorDetailChars = 2_000;

    private readonly ZCodePaths _paths;
    private readonly GitEngine _git;

    public WorktreeEngine(ZCodePaths paths, GitEngine git)
    {
        _paths = paths;
        _git = git;
    }

    public string ManagedRoot => Path.Combine(_paths.ZCodeHome, "worktrees");

    public async Task<WorktreeListInfo> ListAsync(string workspacePath, CancellationToken ct)
    {
        var source = await ResolveOrdinarySourceAsync(workspacePath, ct).ConfigureAwait(false);
        if (source is null)
            return new WorktreeListInfo(null, []);

        if (!Directory.Exists(ManagedRoot))
            return new WorktreeListInfo(source.SourceRoot, []);

        var records = await ListGitWorktreesAsync(source.SourceRoot, ct).ConfigureAwait(false);
        var entries = new List<WorktreeEntryInfo>();

        foreach (var rec in records)
        {
            if (rec.Bare)
                continue;
            if (!TryParseManagedParts(rec.Path, out var bucket, out _))
                continue;

            bool exists = Directory.Exists(rec.Path);
            if (!rec.Prunable && exists && File.Exists(Path.Combine(rec.Path, ".git")))
            {
                var probe = await ProbeDirtyAsync(rec.Path, ct).ConfigureAwait(false);
                entries.Add(new WorktreeEntryInfo(
                    GitEngine.NormalizePath(rec.Path),
                    bucket,
                    source.SourceRoot,
                    rec.Head,
                    rec.BranchName,
                    "ok",
                    probe?.Dirty,
                    probe?.OnlyIgnored));
            }
            else
            {
                entries.Add(new WorktreeEntryInfo(
                    GitEngine.NormalizePath(rec.Path),
                    bucket,
                    source.SourceRoot,
                    null,
                    null,
                    "missing",
                    null,
                    null));
            }
        }

        return new WorktreeListInfo(source.SourceRoot, entries);
    }

    public async Task<WorktreeCreateInfo> CreateAsync(
        string sourcePath,
        string? startRef,
        bool carryChanges,
        CancellationToken ct)
    {
        var source = await ResolveOrdinarySourceAsync(sourcePath, ct).ConfigureAwait(false);
        if (source is null)
            return FailCreate("not-repository", "The workspace is not an ordinary Git repository.");

        var refSpec = string.IsNullOrWhiteSpace(startRef) ? "HEAD" : startRef.Trim();
        var endOfOpts = await _git.SupportsEndOfOptionsAsync(ct).ConfigureAwait(false);
        List<string> verifyArgs = ["rev-parse", "--verify", "--quiet"];
        if (endOfOpts)
            verifyArgs.Add("--end-of-options");
        verifyArgs.Add($"{refSpec}^{{commit}}");

        var verifyRes = await _git.RunGitAsync(source.SourceRoot, verifyArgs, GitTimeoutMs, 4096, null, ct).ConfigureAwait(false);
        if (verifyRes.ExitCode != 0)
            return FailCreate("invalid-start-ref", TruncateDetail(verifyRes.Stderr));

        var commitHash = Encoding.UTF8.GetString(verifyRes.Stdout).Trim();

        if (!string.IsNullOrEmpty(source.RelativeCwd))
        {
            var treeCheck = await _git.RunGitAsync(
                source.SourceRoot,
                ["cat-file", "-t", $"{commitHash}:{source.RelativeCwd}"],
                GitTimeoutMs,
                4096,
                null,
                ct).ConfigureAwait(false);
            if (treeCheck.ExitCode != 0 || Encoding.UTF8.GetString(treeCheck.Stdout).Trim() != "tree")
                return FailCreate("start-ref-missing-subdir", $"Subdirectory '{source.RelativeCwd}' does not exist at {refSpec}.");
        }

        byte[]? stagedPatch = null;
        byte[]? unstagedPatch = null;
        List<string>? untrackedFiles = null;

        if (carryChanges)
        {
            var stagedRes = await _git.RunGitAsync(source.SourceRoot, ["diff", "--cached", "--binary", commitHash], GitTimeoutMs, MaxCarryPatchBytes + 1, null, ct).ConfigureAwait(false);
            if (stagedRes.ExitCode != 0 || stagedRes.StdoutTruncated || stagedRes.Stdout.Length > MaxCarryPatchBytes)
                return FailCreate("carry-failed", "Failed to capture staged changes or patch exceeded 64 MiB.");
            stagedPatch = stagedRes.Stdout;

            var unstagedRes = await _git.RunGitAsync(source.SourceRoot, ["diff", "--binary"], GitTimeoutMs, MaxCarryPatchBytes + 1, null, ct).ConfigureAwait(false);
            if (unstagedRes.ExitCode != 0 || unstagedRes.StdoutTruncated || unstagedRes.Stdout.Length > MaxCarryPatchBytes)
                return FailCreate("carry-failed", "Failed to capture unstaged changes or patch exceeded 64 MiB.");
            unstagedPatch = unstagedRes.Stdout;

            var untrackedRes = await _git.RunGitAsync(source.SourceRoot, ["ls-files", "--others", "--exclude-standard", "-z"], GitTimeoutMs, 16 * 1024 * 1024, null, ct).ConfigureAwait(false);
            if (untrackedRes.ExitCode != 0)
                return FailCreate("carry-failed", TruncateDetail(untrackedRes.Stderr));
            untrackedFiles = SplitNullNonEmpty(untrackedRes.Stdout);
        }

        Directory.CreateDirectory(ManagedRoot);
        var (bucket, bucketDir) = AllocateBucket();
        if (bucket is null || bucketDir is null)
            return FailCreate("bucket-exhausted", "Unable to allocate a unique worktree bucket.");

        var repoName = Path.GetFileName(source.SourceRoot.TrimEnd('/', '\\'));
        if (string.IsNullOrEmpty(repoName))
            repoName = "repo";
        var worktreeRoot = Path.Combine(bucketDir, repoName);

        var addRes = await _git.RunGitAsync(
            source.SourceRoot,
            ["worktree", "add", "--detach", worktreeRoot, commitHash],
            AddTimeoutMs,
            256 * 1024,
            null,
            ct).ConfigureAwait(false);

        if (addRes.ExitCode != 0)
        {
            await CleanupFailedCreateAsync(source.SourceRoot, bucketDir, ct).ConfigureAwait(false);
            return FailCreate("git-failed", TruncateDetail(addRes.Stderr));
        }

        bool carriedDirty = false;
        try
        {
            if (carryChanges)
            {
                if (stagedPatch is { Length: > 0 })
                {
                    var patchPath = Path.Combine(bucketDir, "zcode-carry-staged.patch");
                    await File.WriteAllBytesAsync(patchPath, stagedPatch, ct).ConfigureAwait(false);
                    try
                    {
                        var ap = await _git.RunGitAsync(worktreeRoot, ["apply", "--index", "--binary", patchPath], GitTimeoutMs, 64 * 1024, null, ct).ConfigureAwait(false);
                        if (ap.ExitCode != 0)
                            throw new InvalidOperationException($"carry-failed:{ap.Stderr}");
                        carriedDirty = true;
                    }
                    finally
                    {
                        try { File.Delete(patchPath); } catch { }
                    }
                }

                if (unstagedPatch is { Length: > 0 })
                {
                    var patchPath = Path.Combine(bucketDir, "zcode-carry-unstaged.patch");
                    await File.WriteAllBytesAsync(patchPath, unstagedPatch, ct).ConfigureAwait(false);
                    try
                    {
                        var ap = await _git.RunGitAsync(worktreeRoot, ["apply", "--binary", patchPath], GitTimeoutMs, 64 * 1024, null, ct).ConfigureAwait(false);
                        if (ap.ExitCode != 0)
                            throw new InvalidOperationException($"carry-failed:{ap.Stderr}");
                        carriedDirty = true;
                    }
                    finally
                    {
                        try { File.Delete(patchPath); } catch { }
                    }
                }

                if (untrackedFiles is { Count: > 0 })
                {
                    foreach (var rel in untrackedFiles)
                    {
                        if (CopySafeRegularFile(source.SourceRoot, worktreeRoot, rel, overwrite: false))
                            carriedDirty = true;
                    }
                }
            }

            await ApplyWorktreeIncludeAsync(source.SourceRoot, worktreeRoot, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await CleanupFailedCreateAsync(source.SourceRoot, bucketDir, ct).ConfigureAwait(false);
            var idx = ex.Message.IndexOf(':');
            var code = idx > 0 ? ex.Message[..idx] : "copy-failed";
            var detail = idx > 0 ? ex.Message[(idx + 1)..] : ex.Message;
            return FailCreate(code, TruncateDetail(detail));
        }
        catch (Exception ex)
        {
            await CleanupFailedCreateAsync(source.SourceRoot, bucketDir, ct).ConfigureAwait(false);
            return FailCreate("copy-failed", TruncateDetail(ex.Message));
        }

        var realWorktree = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(worktreeRoot));
        var cwd = string.IsNullOrEmpty(source.RelativeCwd)
            ? realWorktree
            : GitEngine.NormalizePath(Path.Combine(realWorktree, source.RelativeCwd));
        var probe = await ProbeDirtyAsync(worktreeRoot, ct).ConfigureAwait(false);
        bool dirty = carriedDirty || (probe?.Dirty ?? false);
        bool onlyIgnored = !carriedDirty && (probe?.OnlyIgnored ?? false);

        var entry = new WorktreeEntryInfo(
            realWorktree,
            bucket,
            source.SourceRoot,
            commitHash,
            BranchName: null,
            State: "ok",
            Dirty: dirty,
            OnlyIgnored: onlyIgnored);

        return new WorktreeCreateInfo(true, entry, cwd, null);
    }

    public async Task<WorktreeRemoveInfo> RemoveAsync(
        string path,
        bool force,
        Func<string, bool>? hasTerminalUnderPath,
        Func<string, bool>? hasRunningSessionUnderPath,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new WorktreeRemoveInfo(false, new WorktreeErrorInfo("not-managed", "Worktree path is empty."));

        if (!TryParseManagedParts(path, out _, out var bucketDir))
            return new WorktreeRemoveInfo(false, new WorktreeErrorInfo("not-managed", "Path is not under managed worktrees root."));

        var source = await ResolveSourceFromLinkedWorktreeAsync(path, ct).ConfigureAwait(false);
        if (source is null)
            return new WorktreeRemoveInfo(false, new WorktreeErrorInfo("not-managed", "Worktree is not registered with Git."));

        var records = await ListGitWorktreesAsync(source, ct).ConfigureAwait(false);
        var match = records.FirstOrDefault(r => !r.Bare && GitEngine.SamePath(r.Path, path));
        if (match is null)
            return new WorktreeRemoveInfo(false, new WorktreeErrorInfo("not-managed", "Worktree is not registered in git worktree list."));

        var normalizedWt = GitEngine.NormalizePath(match.Path);
        if (hasTerminalUnderPath is not null && hasTerminalUnderPath(normalizedWt))
            return new WorktreeRemoveInfo(false, new WorktreeErrorInfo("worktree-in-use", "terminal"));

        if (hasRunningSessionUnderPath is not null && hasRunningSessionUnderPath(normalizedWt))
            return new WorktreeRemoveInfo(false, new WorktreeErrorInfo("worktree-in-use", "running"));

        if (Directory.Exists(match.Path))
        {
            var probe = await ProbeDirtyAsync(match.Path, ct).ConfigureAwait(false);
            if (probe is null)
                return new WorktreeRemoveInfo(false, new WorktreeErrorInfo("git-failed", "Failed to probe worktree status."));

            if (force)
            {
                if (probe.Dirty && !probe.OnlyIgnored)
                    return new WorktreeRemoveInfo(false, new WorktreeErrorInfo("worktree-dirty", "Worktree has uncommitted changes."));
            }
            else if (probe.Dirty)
            {
                return new WorktreeRemoveInfo(false, new WorktreeErrorInfo("worktree-dirty", "Worktree is dirty."));
            }
        }

        List<string> args = force
            ? ["worktree", "remove", "--force", normalizedWt]
            : ["worktree", "remove", normalizedWt];

        var rmRes = await _git.RunGitAsync(source, args, RemoveTimeoutMs, 64 * 1024, null, ct).ConfigureAwait(false);
        if (rmRes.ExitCode != 0)
            return new WorktreeRemoveInfo(false, new WorktreeErrorInfo("git-failed", TruncateDetail(rmRes.Stderr)));

        try
        {
            if (Directory.Exists(bucketDir) && !Directory.EnumerateFileSystemEntries(bucketDir).Any())
                Directory.Delete(bucketDir, recursive: false);
        }
        catch
        {
        }

        return new WorktreeRemoveInfo(true, null);
    }

    private sealed record OrdinarySource(string SourceRoot, string RelativeCwd);

    private async Task<OrdinarySource?> ResolveOrdinarySourceAsync(string workspacePath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
            return null;

        var res = await _git.RunGitAsync(
            workspacePath,
            ["rev-parse", "--path-format=absolute", "--show-toplevel", "--git-common-dir"],
            GitTimeoutMs,
            64 * 1024,
            null,
            ct).ConfigureAwait(false);

        if (res.ExitCode != 0)
            return null;

        var lines = Encoding.UTF8.GetString(res.Stdout)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2)
            return null;

        var toplevel = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(lines[0].Trim()));
        var commonDir = GitEngine.NormalizePath(lines[1].Trim()).TrimEnd('/');

        // Only ordinary repositories where common_dir basename is ".git"
        var commonName = Path.GetFileName(commonDir);
        if (!string.Equals(commonName, ".git", StringComparison.Ordinal))
            return null;

        // Ensure workspace is not itself a linked worktree
        if (File.Exists(Path.Combine(toplevel, ".git")))
            return null;

        var realWs = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(workspacePath)).TrimEnd('/');
        var rootTrim = toplevel.TrimEnd('/');
        string relCwd = "";
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (realWs.Length > rootTrim.Length && realWs.StartsWith(rootTrim + "/", cmp))
            relCwd = realWs[(rootTrim.Length + 1)..];

        return new OrdinarySource(rootTrim, relCwd);
    }

    private async Task<string?> ResolveSourceFromLinkedWorktreeAsync(string worktreePath, CancellationToken ct)
    {
        if (!Directory.Exists(worktreePath))
            return null;

        var res = await _git.RunGitAsync(
            worktreePath,
            ["rev-parse", "--path-format=absolute", "--git-common-dir"],
            GitTimeoutMs,
            64 * 1024,
            null,
            ct).ConfigureAwait(false);

        if (res.ExitCode != 0)
            return null;

        var commonDir = Encoding.UTF8.GetString(res.Stdout).Trim();
        var parent = Path.GetDirectoryName(commonDir.TrimEnd('/', '\\'));
        return string.IsNullOrEmpty(parent) ? null : GitEngine.NormalizePath(parent);
    }

    private sealed record GitWorktreeRecord(string Path, string? Head, string? BranchName, bool Prunable, bool Bare);

    private async Task<List<GitWorktreeRecord>> ListGitWorktreesAsync(string repoRoot, CancellationToken ct)
    {
        var res = await _git.RunGitAsync(repoRoot, ["worktree", "list", "--porcelain", "-z"], GitTimeoutMs, 4 * 1024 * 1024, null, ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
            return [];

        var list = new List<GitWorktreeRecord>();
        string? curPath = null;
        string? curHead = null;
        string? curBranch = null;
        bool curPrunable = false;
        bool curBare = false;

        foreach (var rec in SplitNullKeepEmpty(res.Stdout))
        {
            if (string.IsNullOrEmpty(rec))
            {
                if (curPath is not null)
                {
                    list.Add(new GitWorktreeRecord(curPath, curHead, curBranch, curPrunable, curBare));
                    curPath = null;
                    curHead = null;
                    curBranch = null;
                    curPrunable = false;
                    curBare = false;
                }
                continue;
            }

            if (rec.StartsWith("worktree ", StringComparison.Ordinal))
                curPath = rec["worktree ".Length..];
            else if (rec.StartsWith("HEAD ", StringComparison.Ordinal))
                curHead = rec["HEAD ".Length..];
            else if (rec.StartsWith("branch ", StringComparison.Ordinal))
            {
                var b = rec["branch ".Length..];
                curBranch = b.StartsWith("refs/heads/", StringComparison.Ordinal) ? b["refs/heads/".Length..] : b;
            }
            else if (rec == "prunable" || rec.StartsWith("prunable ", StringComparison.Ordinal))
                curPrunable = true;
            else if (rec == "bare")
                curBare = true;
        }

        if (curPath is not null)
            list.Add(new GitWorktreeRecord(curPath, curHead, curBranch, curPrunable, curBare));

        return list;
    }

    private sealed record DirtyProbe(bool Dirty, bool OnlyIgnored);

    private async Task<DirtyProbe?> ProbeDirtyAsync(string worktreePath, CancellationToken ct)
    {
        var res = await _git.RunGitAsync(
            worktreePath,
            ["status", "--porcelain", "-z", "--ignored", "--untracked-files=normal"],
            GitTimeoutMs,
            4 * 1024 * 1024,
            null,
            ct).ConfigureAwait(false);

        if (res.ExitCode != 0)
            return null;

        int total = 0;
        int ignored = 0;
        var records = SplitNullNonEmpty(res.Stdout);
        for (int i = 0; i < records.Count; i++)
        {
            var rec = records[i];
            if (rec.Length < 2)
                continue;
            total++;
            if (rec.StartsWith("!!", StringComparison.Ordinal))
                ignored++;
            // Rename/copy in porcelain v1 -z consumes an extra NUL record
            if (rec[0] is 'R' or 'C' && i + 1 < records.Count)
                i++;
        }

        return new DirtyProbe(total > 0, total > 0 && ignored == total);
    }

    private async Task ApplyWorktreeIncludeAsync(string sourceRoot, string worktreeRoot, CancellationToken ct)
    {
        var includeFile = Path.Combine(sourceRoot, ".worktreeinclude");
        if (!File.Exists(includeFile))
            return;

        var ignoredAllTask = _git.RunGitAsync(sourceRoot, ["ls-files", "--others", "--ignored", "-z", "--exclude-standard"], GitTimeoutMs, 16 * 1024 * 1024, null, ct);
        var includeMatchTask = _git.RunGitAsync(sourceRoot, ["ls-files", "--others", "--ignored", "-z", "--exclude-from", includeFile], GitTimeoutMs, 16 * 1024 * 1024, null, ct);
        await Task.WhenAll(ignoredAllTask, includeMatchTask).ConfigureAwait(false);

        var r1 = await ignoredAllTask.ConfigureAwait(false);
        var r2 = await includeMatchTask.ConfigureAwait(false);
        if (r1.ExitCode != 0 || r2.ExitCode != 0)
            return;

        var set1 = new HashSet<string>(SplitNullNonEmpty(r1.Stdout), StringComparer.Ordinal);
        foreach (var rel in SplitNullNonEmpty(r2.Stdout))
        {
            if (set1.Contains(rel))
                CopySafeRegularFile(sourceRoot, worktreeRoot, rel, overwrite: false);
        }
    }

    private static bool CopySafeRegularFile(string sourceRoot, string destRoot, string relativePath, bool overwrite)
    {
        var normalizedRel = relativePath.Replace('\\', '/');
        if (string.IsNullOrEmpty(normalizedRel) || normalizedRel.StartsWith('/') || normalizedRel.Contains("..", StringComparison.Ordinal))
            throw new InvalidOperationException($"copy-failed:Unsafe relative path: {relativePath}");

        var srcPath = Path.Combine(sourceRoot, normalizedRel);
        if (!File.Exists(srcPath))
            return false;

        var srcInfo = new FileInfo(srcPath);
        if (srcInfo.LinkTarget is not null)
            return false;

        EnsureNoSymlinkAncestors(sourceRoot, srcPath);

        var dstPath = Path.Combine(destRoot, normalizedRel);
        if (!overwrite && File.Exists(dstPath))
            return false;

        var dstDir = Path.GetDirectoryName(dstPath);
        if (!string.IsNullOrEmpty(dstDir))
        {
            Directory.CreateDirectory(dstDir);
            EnsureNoSymlinkAncestors(destRoot, dstPath);
        }

        File.Copy(srcPath, dstPath, overwrite);
        return true;
    }

    private static void EnsureNoSymlinkAncestors(string root, string filePath)
    {
        var rootNorm = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(root)).TrimEnd('/');
        var cur = Path.GetDirectoryName(filePath);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (!string.IsNullOrEmpty(cur))
        {
            var curNorm = GitEngine.NormalizePath(cur).TrimEnd('/');
            if (string.Equals(curNorm, rootNorm, cmp))
                break;
            if (Directory.Exists(cur))
            {
                var di = new DirectoryInfo(cur);
                if (di.LinkTarget is not null)
                    throw new InvalidOperationException($"copy-failed:Symlink ancestor refused: {cur}");
            }
            cur = Path.GetDirectoryName(cur);
        }
    }

    private (string? Bucket, string? BucketDir) AllocateBucket()
    {
        var pid = Environment.ProcessId;
        var ticks = DateTimeOffset.UtcNow.Ticks;
        for (int attempt = 0; attempt < MaxBucketAttempts; attempt++)
        {
            var seed = Encoding.UTF8.GetBytes($"{pid}-{ticks}-{attempt}");
            var hash = SHA256.HashData(seed);
            var bucket = $"{hash[0]:x2}{hash[1]:x2}";
            var dir = Path.Combine(ManagedRoot, bucket);
            if (Directory.Exists(dir))
                continue;
            try
            {
                Directory.CreateDirectory(dir);
                return (bucket, dir);
            }
            catch (IOException)
            {
            }
        }
        return (null, null);
    }

    private async Task CleanupFailedCreateAsync(string sourceRoot, string bucketDir, CancellationToken ct)
    {
        try
        {
            if (Directory.Exists(bucketDir))
                Directory.Delete(bucketDir, recursive: true);
        }
        catch
        {
        }
        try
        {
            await _git.RunGitAsync(sourceRoot, ["worktree", "prune"], GitTimeoutMs, 64 * 1024, null, ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private bool TryParseManagedParts(string path, out string bucket, out string bucketDir)
    {
        bucket = "";
        bucketDir = "";
        var managedNorm = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(ManagedRoot)).TrimEnd('/');
        var targetNorm = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(path)).TrimEnd('/');
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!targetNorm.StartsWith(managedNorm + "/", cmp))
            return false;

        var rel = targetNorm[(managedNorm.Length + 1)..];
        var segs = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length != 2)
            return false;

        var b = segs[0];
        if (b.Length != 4 || !b.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            return false;

        bucket = b;
        bucketDir = Path.Combine(ManagedRoot, b);
        return true;
    }

    private static WorktreeCreateInfo FailCreate(string code, string? detail) =>
        new(false, null, null, new WorktreeErrorInfo(code, string.IsNullOrWhiteSpace(detail) ? null : detail));

    private static string? TruncateDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return null;
        var trimmed = detail.Trim();
        return trimmed.Length > MaxErrorDetailChars ? trimmed[..MaxErrorDetailChars] : trimmed;
    }

    private static List<string> SplitNullNonEmpty(byte[] data)
    {
        var list = new List<string>();
        int start = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] == 0)
            {
                if (i > start)
                    list.Add(Encoding.UTF8.GetString(data, start, i - start));
                start = i + 1;
            }
        }
        if (start < data.Length)
            list.Add(Encoding.UTF8.GetString(data, start, data.Length - start));
        return list;
    }

    private static List<string> SplitNullKeepEmpty(byte[] data)
    {
        var list = new List<string>();
        int start = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] == 0)
            {
                list.Add(Encoding.UTF8.GetString(data, start, i - start));
                start = i + 1;
            }
        }
        if (start < data.Length)
            list.Add(Encoding.UTF8.GetString(data, start, data.Length - start));
        return list;
    }
}
