using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Agent;
using ZCode.Host.Host;

namespace ZCode.Host.SystemIo;

public sealed record GitRepoInfo(
    string WorkspacePath,
    string RepoRoot,
    string Prefix,
    string GitDir,
    string CommonDir,
    bool IsGitAvailable,
    bool IsRepository);

public sealed record GitStatusInfo(
    string WorkspacePath,
    string RepoRoot,
    string? BranchName,
    string? TrackingBranchName,
    string HeadRefType,
    long Ahead,
    long Behind,
    bool IsDirty,
    bool IsGitAvailable,
    bool IsRepository);

public sealed record GitChangeInfo(
    string Path,
    string RepoRelativePath,
    string Section,
    string Kind,
    string X,
    string Y,
    long Added,
    long Removed,
    bool IsStaged,
    bool IsUntracked,
    bool IsConflicted);

public sealed record GitDiffInfo(
    string Path,
    string Availability,
    string? Patch,
    string? Summary,
    bool Truncated);

public sealed record GitBranchInfo(
    string Name,
    bool IsCurrent,
    string? UpstreamName,
    string? CommitHash,
    long? CommitTimestampMs);

public sealed record GitCommitInfo(
    string CommitHash,
    GitStatusInfo Status,
    string Message);

public sealed record GitCommitMessageInfo(
    string Message,
    string ProviderId,
    string Model);

/// <summary>
/// Pure .NET implementation of <c>zcode-core/src/git.rs</c> and <c>commitmsg.rs</c>.
/// Invokes the system <c>git</c> CLI with clean environment, null stdin, no console window,
/// capped output buffers, and NUL-delimited porcelain v2 / numstat parsing.
/// </summary>
public sealed class GitEngine
{
    public const int DefaultTimeoutMs = 15_000;
    public const int DiffTimeoutMs = 20_000;
    public const int CommitTimeoutMs = 120_000;
    public const int MaxPreviewBytes = 1024 * 1024;
    public const int UntrackedStatMaxBytes = 1024 * 1024;
    public const int StderrCapBytes = 64 * 1024;

    private const int MaxPromptFiles = 20;
    private const int MaxDiffFiles = 8;
    private const int MaxDiffChars = 12_000;
    private const int MaxDiffCharsPerFile = 2_000;
    private const int MaxCommitMessageChars = 1_000;

    private static readonly string[] GitLocalEnvVars =
    [
        "GIT_ALTERNATE_OBJECT_DIRECTORIES",
        "GIT_COMMON_DIR",
        "GIT_CONFIG",
        "GIT_CONFIG_COUNT",
        "GIT_CONFIG_PARAMETERS",
        "GIT_DIR",
        "GIT_GRAFT_FILE",
        "GIT_IMPLICIT_WORK_TREE",
        "GIT_INDEX_FILE",
        "GIT_INTERNAL_SUPER_PREFIX",
        "GIT_NAMESPACE",
        "GIT_OBJECT_DIRECTORY",
        "GIT_PREFIX",
        "GIT_REPLACE_REF_BASE",
        "GIT_SHALLOW_FILE",
        "GIT_WORK_TREE",
    ];

    private static readonly HashSet<string> ConventionalTypes = new(StringComparer.Ordinal)
    {
        "feat", "fix", "docs", "style", "refactor", "perf", "test", "build", "ci", "chore", "revert",
    };

    private string? _cachedGitBinary;
    private bool? _supportsEndOfOptions;

    public string? FindGitBinary()
    {
        if (_cachedGitBinary is not null)
            return _cachedGitBinary;

        var envBin = Environment.GetEnvironmentVariable("ZCODE_GIT_BINARY")?.Trim();
        if (!string.IsNullOrEmpty(envBin) && File.Exists(envBin))
        {
            _cachedGitBinary = envBin;
            return envBin;
        }

        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var exeName = OperatingSystem.IsWindows() ? "git.exe" : "git";
        foreach (var dir in pathDirs)
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate))
            {
                _cachedGitBinary = candidate;
                return candidate;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            string?[] roots =
            [
                Environment.GetEnvironmentVariable("ProgramW6432"),
                Environment.GetEnvironmentVariable("ProgramFiles"),
                Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
            ];
            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;
                foreach (var sub in new[] { @"Git\cmd\git.exe", @"Git\bin\git.exe" })
                {
                    var candidate = Path.Combine(root, sub);
                    if (File.Exists(candidate))
                    {
                        _cachedGitBinary = candidate;
                        return candidate;
                    }
                }
            }
        }

        return null;
    }

    public async Task<bool> SupportsEndOfOptionsAsync(CancellationToken ct)
    {
        if (_supportsEndOfOptions.HasValue)
            return _supportsEndOfOptions.Value;

        var res = await RunGitAsync(null, ["version"], DefaultTimeoutMs, 4096, null, ct).ConfigureAwait(false);
        if (res.ExitCode == 0)
        {
            var text = Encoding.UTF8.GetString(res.Stdout);
            // "git version 2.43.0..."
            var idx = text.IndexOf("version ", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var verStr = text[(idx + 8)..].Trim();
                var parts = verStr.Split('.');
                if (parts.Length >= 2
                    && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int major)
                    && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minor))
                {
                    _supportsEndOfOptions = major > 2 || (major == 2 && minor >= 24);
                    return _supportsEndOfOptions.Value;
                }
            }
        }

        _supportsEndOfOptions = false;
        return false;
    }

    public sealed record GitProcessResult(int ExitCode, byte[] Stdout, string Stderr, bool StdoutTruncated, bool NotFound);

    public async Task<GitProcessResult> RunGitAsync(
        string? cwd,
        IReadOnlyList<string> args,
        int timeoutMs = DefaultTimeoutMs,
        int maxStdoutBytes = 16 * 1024 * 1024,
        IReadOnlyDictionary<string, string>? extraEnv = null,
        CancellationToken ct = default)
    {
        var gitBin = FindGitBinary();
        if (gitBin is null)
            return new GitProcessResult(-1, [], "git binary not found", false, NotFound: true);

        var psi = new ProcessStartInfo
        {
            FileName = gitBin,
            WorkingDirectory = string.IsNullOrWhiteSpace(cwd) ? Directory.GetCurrentDirectory() : cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.fsmonitor=");
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        foreach (var k in GitLocalEnvVars)
            psi.Environment.Remove(k);

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        psi.Environment["GIT_PAGER"] = "cat";
        psi.Environment["PAGER"] = "cat";
        psi.Environment["TERM"] = "dumb";
        psi.Environment["LC_ALL"] = "C";
        psi.Environment["LANG"] = "C";

        if (extraEnv is not null)
        {
            foreach (var kv in extraEnv)
                psi.Environment[kv.Key] = kv.Value;
        }

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new GitProcessResult(-1, [], "git binary not found", false, NotFound: true);
        }

        if (proc is null)
            return new GitProcessResult(-1, [], "failed to start git process", false, NotFound: false);

        using (proc)
        {
            try { proc.StandardInput.Close(); } catch { }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            var stdoutTask = ReadCappedAsync(proc.StandardOutput.BaseStream, maxStdoutBytes, proc, timeoutCts.Token);
            var stderrTask = ReadCappedAsync(proc.StandardError.BaseStream, StderrCapBytes, null, timeoutCts.Token);

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TryKill(proc);
                throw new HostRpcException(HostErrorCodes.GitError, $"git command timed out after {timeoutMs}ms", "git.failed");
            }
            catch (OperationCanceledException)
            {
                TryKill(proc);
                throw;
            }

            var (stdoutBytes, stdoutTrunc) = await stdoutTask.ConfigureAwait(false);
            var (stderrBytes, _) = await stderrTask.ConfigureAwait(false);
            var stderrStr = Encoding.UTF8.GetString(stderrBytes);
            return new GitProcessResult(proc.ExitCode, stdoutBytes, stderrStr, stdoutTrunc, NotFound: false);
        }
    }

    private static async Task<(byte[] Data, bool Truncated)> ReadCappedAsync(
        Stream stream,
        int maxBytes,
        Process? killOnOverflow,
        CancellationToken ct)
    {
        var ms = new MemoryStream();
        var buf = new byte[16384];
        bool truncated = false;
        long total = 0;

        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
                if (n <= 0)
                    break;

                if (total + n > maxBytes)
                {
                    int remaining = (int)Math.Max(0, maxBytes - total);
                    if (remaining > 0)
                        ms.Write(buf, 0, remaining);
                    truncated = true;
                    if (killOnOverflow is not null)
                    {
                        TryKill(killOnOverflow);
                        break;
                    }
                    total = maxBytes + 1;
                }
                else
                {
                    ms.Write(buf, 0, n);
                    total += n;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Process killed on overflow or stream closed
        }

        return (ms.ToArray(), truncated);
    }

    private static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }

    public async Task<GitRepoInfo> ResolveRepoAsync(string workspacePath, CancellationToken ct)
    {
        var normalizedWs = NormalizePath(workspacePath);
        if (!Directory.Exists(workspacePath))
        {
            return new GitRepoInfo(normalizedWs, normalizedWs, "", "", "", IsGitAvailable: FindGitBinary() is not null, IsRepository: false);
        }

        var res = await RunGitAsync(
            workspacePath,
            ["rev-parse", "--show-toplevel", "--show-prefix", "--absolute-git-dir", "--git-common-dir"],
            DefaultTimeoutMs,
            64 * 1024,
            null,
            ct).ConfigureAwait(false);

        if (res.NotFound)
        {
            return new GitRepoInfo(normalizedWs, normalizedWs, "", "", "", IsGitAvailable: false, IsRepository: false);
        }

        if (res.ExitCode != 0)
        {
            var lower = res.Stderr.ToLowerInvariant();
            if (lower.Contains("not a git repository", StringComparison.Ordinal)
                || lower.Contains("not a working tree", StringComparison.Ordinal)
                || lower.Contains("cannot change to", StringComparison.Ordinal)
                || lower.Contains("does not exist", StringComparison.Ordinal))
            {
                return new GitRepoInfo(normalizedWs, normalizedWs, "", "", "", IsGitAvailable: true, IsRepository: false);
            }

            throw GitFailed(string.IsNullOrWhiteSpace(res.Stderr) ? "git rev-parse failed" : res.Stderr.Trim());
        }

        var lines = Encoding.UTF8.GetString(res.Stdout)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n');
        var toplevel = lines.Length > 0 ? NormalizePath(lines[0].Trim()) : normalizedWs;
        var prefix = lines.Length > 1 ? lines[1].Trim() : "";
        var gitDir = lines.Length > 2 ? NormalizePath(lines[2].Trim()) : "";
        var commonDir = lines.Length > 3 ? NormalizePath(lines[3].Trim()) : gitDir;
        if (!Path.IsPathRooted(commonDir) && !string.IsNullOrEmpty(commonDir))
            commonDir = NormalizePath(Path.GetFullPath(Path.Combine(workspacePath, commonDir)));

        return new GitRepoInfo(normalizedWs, toplevel, prefix, gitDir, commonDir, IsGitAvailable: true, IsRepository: true);
    }

    public async Task<(GitStatusInfo Status, List<GitChangeInfo> Changes)> GetStatusAndChangesAsync(
        string workspacePath,
        CancellationToken ct)
    {
        var repo = await ResolveRepoAsync(workspacePath, ct).ConfigureAwait(false);
        if (!repo.IsRepository)
        {
            var nonRepo = new GitStatusInfo(
                repo.WorkspacePath,
                repo.RepoRoot,
                BranchName: null,
                TrackingBranchName: null,
                HeadRefType: "detached",
                Ahead: 0,
                Behind: 0,
                IsDirty: false,
                IsGitAvailable: repo.IsGitAvailable,
                IsRepository: false);
            return (nonRepo, []);
        }

        var statusTask = RunGitAsync(
            repo.RepoRoot,
            ["status", "--porcelain=v2", "-z", "--branch", "--untracked-files=all"],
            DefaultTimeoutMs,
            16 * 1024 * 1024,
            null,
            ct);
        var stagedStatTask = RunGitAsync(
            repo.RepoRoot,
            ["diff", "--cached", "--no-ext-diff", "--no-textconv", "--numstat", "-z", "--find-renames", "--"],
            DefaultTimeoutMs,
            16 * 1024 * 1024,
            null,
            ct);
        var unstagedStatTask = RunGitAsync(
            repo.RepoRoot,
            ["diff", "--no-ext-diff", "--no-textconv", "--numstat", "-z", "--find-renames", "--"],
            DefaultTimeoutMs,
            16 * 1024 * 1024,
            null,
            ct);

        await Task.WhenAll(statusTask, stagedStatTask, unstagedStatTask).ConfigureAwait(false);

        var statusRes = await statusTask.ConfigureAwait(false);
        if (statusRes.ExitCode != 0)
            throw GitFailed(string.IsNullOrWhiteSpace(statusRes.Stderr) ? "git status failed" : statusRes.Stderr.Trim());

        var stagedStats = ParseNumstat((await stagedStatTask.ConfigureAwait(false)).Stdout);
        var unstagedStats = ParseNumstat((await unstagedStatTask.ConfigureAwait(false)).Stdout);

        var parsed = ParsePorcelainV2(statusRes.Stdout);
        var status = new GitStatusInfo(
            repo.WorkspacePath,
            repo.RepoRoot,
            parsed.BranchName,
            parsed.TrackingBranchName,
            parsed.HeadRefType,
            parsed.Ahead,
            parsed.Behind,
            IsDirty: parsed.Entries.Count > 0,
            IsGitAvailable: true,
            IsRepository: true);

        var changes = new List<GitChangeInfo>();
        var seen = new HashSet<(string Path, string Section)>();

        // First staged changes
        foreach (var entry in parsed.Entries)
        {
            if (entry.IsConflicted || entry.IsUntracked)
                continue;
            if (!string.IsNullOrEmpty(entry.X) && entry.X != ".")
            {
                var absPath = NormalizePath(Path.Combine(repo.RepoRoot, entry.RepoRelativePath));
                if (seen.Add((absPath, "staged")))
                {
                    stagedStats.TryGetValue(entry.RepoRelativePath, out var stat);
                    changes.Add(new GitChangeInfo(
                        absPath,
                        entry.RepoRelativePath,
                        "staged",
                        InferKind(entry.X),
                        entry.X,
                        entry.Y,
                        stat.Added,
                        stat.Removed,
                        IsStaged: true,
                        IsUntracked: false,
                        IsConflicted: false));
                }
            }
        }

        // Then conflicted, unstaged, untracked
        foreach (var entry in parsed.Entries)
        {
            var absPath = NormalizePath(Path.Combine(repo.RepoRoot, entry.RepoRelativePath));
            if (entry.IsConflicted)
            {
                if (seen.Add((absPath, "conflicted")))
                {
                    unstagedStats.TryGetValue(entry.RepoRelativePath, out var stat);
                    changes.Add(new GitChangeInfo(
                        absPath,
                        entry.RepoRelativePath,
                        "conflicted",
                        "modified",
                        entry.X,
                        entry.Y,
                        stat.Added,
                        stat.Removed,
                        IsStaged: false,
                        IsUntracked: false,
                        IsConflicted: true));
                }
            }
            else if (entry.IsUntracked)
            {
                long added = CountUntrackedLines(Path.Combine(repo.RepoRoot, entry.RepoRelativePath));
                if (entry.RepoRelativePath.EndsWith('/') || added > 0)
                {
                    if (seen.Add((absPath, "untracked")))
                    {
                        changes.Add(new GitChangeInfo(
                            absPath,
                            entry.RepoRelativePath,
                            "untracked",
                            "added",
                            "",
                            "?",
                            added,
                            0,
                            IsStaged: false,
                            IsUntracked: true,
                            IsConflicted: false));
                    }
                }
            }
            else if (!string.IsNullOrEmpty(entry.Y) && entry.Y != ".")
            {
                if (seen.Add((absPath, "unstaged")))
                {
                    unstagedStats.TryGetValue(entry.RepoRelativePath, out var stat);
                    changes.Add(new GitChangeInfo(
                        absPath,
                        entry.RepoRelativePath,
                        "unstaged",
                        InferKind(entry.Y),
                        entry.X,
                        entry.Y,
                        stat.Added,
                        stat.Removed,
                        IsStaged: false,
                        IsUntracked: false,
                        IsConflicted: false));
                }
            }
        }

        return (status, changes);
    }

    public async Task<GitDiffInfo> GetDiffAsync(
        string workspacePath,
        string path,
        bool staged,
        CancellationToken ct)
    {
        var repo = await RequireRepoAsync(workspacePath, ct).ConfigureAwait(false);
        var repoRel = NormalizeInputPath(workspacePath, repo.RepoRoot, path);

        List<string> args = staged
            ? ["diff", "--cached", "--no-ext-diff", "--no-textconv", "--no-color", "--binary", "--", repoRel]
            : ["diff", "--no-ext-diff", "--no-textconv", "--no-color", "--binary", "--", repoRel];

        var res = await RunGitAsync(repo.RepoRoot, args, DiffTimeoutMs, MaxPreviewBytes + 1, null, ct).ConfigureAwait(false);

        if (res.StdoutTruncated || res.Stdout.Length > MaxPreviewBytes)
        {
            return new GitDiffInfo(repoRel, "truncated", null, "Git diff output exceeded the preview limit.", Truncated: true);
        }

        if (res.ExitCode != 0)
        {
            return new GitDiffInfo(repoRel, "unavailable", null, res.Stderr.Trim(), Truncated: false);
        }

        var text = Encoding.UTF8.GetString(res.Stdout);
        if (string.IsNullOrWhiteSpace(text))
        {
            // Untracked file fallback when !staged
            if (!staged)
            {
                var fullPath = Path.Combine(repo.RepoRoot, repoRel);
                if (File.Exists(fullPath))
                    return BuildUntrackedDiff(repoRel, fullPath);
            }

            return new GitDiffInfo(repoRel, "unavailable", null, "No diff available for this file.", Truncated: false);
        }

        if (text.Contains("GIT binary patch", StringComparison.Ordinal)
            || text.Contains("Binary files ", StringComparison.Ordinal))
        {
            return new GitDiffInfo(repoRel, "binary", null, "Binary diff is not previewable.", Truncated: false);
        }

        return new GitDiffInfo(repoRel, "patch", text, null, Truncated: false);
    }

    public async Task StagePathsAsync(string workspacePath, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var repo = await RequireRepoAsync(workspacePath, ct).ConfigureAwait(false);
        var specs = NormalizePathspecs(workspacePath, repo.RepoRoot, paths);
        List<string> args = ["add", "--"];
        args.AddRange(specs);
        var res = await RunGitAsync(repo.RepoRoot, args, DefaultTimeoutMs, 64 * 1024, null, ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
            throw GitFailed(string.IsNullOrWhiteSpace(res.Stderr) ? "git add failed" : res.Stderr.Trim());
    }

    public async Task UnstagePathsAsync(string workspacePath, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var repo = await RequireRepoAsync(workspacePath, ct).ConfigureAwait(false);
        var specs = NormalizePathspecs(workspacePath, repo.RepoRoot, paths);

        var headCheck = await RunGitAsync(repo.RepoRoot, ["rev-parse", "--verify", "--quiet", "HEAD"], DefaultTimeoutMs, 64 * 1024, null, ct).ConfigureAwait(false);
        if (headCheck.ExitCode == 0)
        {
            List<string> resetArgs = ["reset", "HEAD", "--"];
            resetArgs.AddRange(specs);
            var resetRes = await RunGitAsync(repo.RepoRoot, resetArgs, DefaultTimeoutMs, 64 * 1024, null, ct).ConfigureAwait(false);
            if (resetRes.ExitCode == 0)
                return;
            throw GitFailed(string.IsNullOrWhiteSpace(resetRes.Stderr) ? "git reset HEAD failed" : resetRes.Stderr.Trim());
        }

        // Verify HEAD is an unborn branch (initial repo with no commits yet) rather than a corrupt repo or I/O error.
        var symCheck = await RunGitAsync(repo.RepoRoot, ["symbolic-ref", "--quiet", "HEAD"], DefaultTimeoutMs, 64 * 1024, null, ct).ConfigureAwait(false);
        if (symCheck.ExitCode != 0)
        {
            var err = !string.IsNullOrWhiteSpace(headCheck.Stderr)
                ? headCheck.Stderr.Trim()
                : !string.IsNullOrWhiteSpace(symCheck.Stderr)
                    ? symCheck.Stderr.Trim()
                    : "git rev-parse HEAD failed";
            throw GitFailed(err);
        }

        List<string> rmArgs = ["rm", "--cached", "--"];
        rmArgs.AddRange(specs);
        var rmRes = await RunGitAsync(repo.RepoRoot, rmArgs, DefaultTimeoutMs, 64 * 1024, null, ct).ConfigureAwait(false);
        if (rmRes.ExitCode == 0)
            return;
        throw GitFailed(string.IsNullOrWhiteSpace(rmRes.Stderr) ? "git rm --cached failed" : rmRes.Stderr.Trim());
    }

    public async Task DiscardPathsAsync(string workspacePath, IReadOnlyList<string> paths, bool staged, CancellationToken ct)
    {
        var repo = await RequireRepoAsync(workspacePath, ct).ConfigureAwait(false);
        var specs = NormalizePathspecs(workspacePath, repo.RepoRoot, paths);
        List<string> args = staged
            ? ["restore", "--source=HEAD", "--staged", "--worktree", "--"]
            : ["restore", "--worktree", "--"];
        args.AddRange(specs);
        var res = await RunGitAsync(repo.RepoRoot, args, DefaultTimeoutMs, 64 * 1024, null, ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
            throw GitFailed(string.IsNullOrWhiteSpace(res.Stderr) ? "git restore failed" : res.Stderr.Trim());
    }

    public async Task<GitCommitInfo> CommitAsync(
        string workspacePath,
        string message,
        IReadOnlyList<string>? paths,
        bool stagedOnly,
        CancellationToken ct)
    {
        var trimmedMsg = message.Trim();
        if (string.IsNullOrEmpty(trimmedMsg))
            throw HostRpcException.InvalidParams("commit message is required");

        var repo = await RequireRepoAsync(workspacePath, ct).ConfigureAwait(false);
        string commitHash;

        if (stagedOnly && paths is { Count: > 0 })
        {
            commitHash = await CommitScopedStagedAsync(workspacePath, repo, trimmedMsg, paths, ct).ConfigureAwait(false);
        }
        else
        {
            List<string> args = ["commit", "-m", trimmedMsg];
            if (paths is { Count: > 0 })
            {
                var specs = NormalizePathspecs(workspacePath, repo.RepoRoot, paths);
                args.Add("--");
                args.AddRange(specs);
            }

            var res = await RunGitAsync(repo.RepoRoot, args, CommitTimeoutMs, 256 * 1024, null, ct).ConfigureAwait(false);
            if (res.ExitCode != 0)
            {
                var err = string.IsNullOrWhiteSpace(res.Stderr) ? Encoding.UTF8.GetString(res.Stdout).Trim() : res.Stderr.Trim();
                throw GitFailed(string.IsNullOrEmpty(err) ? "git commit failed" : err);
            }

            commitHash = await RevParseHeadAsync(repo.RepoRoot, ct).ConfigureAwait(false);
        }

        var (status, _) = await GetStatusAndChangesAsync(workspacePath, ct).ConfigureAwait(false);
        return new GitCommitInfo(commitHash, status, trimmedMsg);
    }

    public async Task<(string HeadRefType, string? CurrentBranchName, List<GitBranchInfo> Branches)> GetLocalBranchesAsync(
        string workspacePath,
        CancellationToken ct)
    {
        var repo = await ResolveRepoAsync(workspacePath, ct).ConfigureAwait(false);
        if (!repo.IsRepository)
            return ("detached", null, []);

        var (status, _) = await GetStatusAndChangesAsync(workspacePath, ct).ConfigureAwait(false);

        var res = await RunGitAsync(
            repo.RepoRoot,
            ["for-each-ref", "refs/heads", "--format=%(refname:short)%00%(upstream:short)%00%(objectname)%00%(committerdate:unix)"],
            DefaultTimeoutMs,
            4 * 1024 * 1024,
            null,
            ct).ConfigureAwait(false);

        if (res.ExitCode != 0)
            throw GitFailed(string.IsNullOrWhiteSpace(res.Stderr) ? "git for-each-ref failed" : res.Stderr.Trim());

        var branches = new List<GitBranchInfo>();
        var text = Encoding.UTF8.GetString(res.Stdout);
        foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            var parts = line.Split('\0');
            if (parts.Length < 1 || string.IsNullOrEmpty(parts[0]))
                continue;
            var name = parts[0];
            var upstream = parts.Length > 1 && !string.IsNullOrEmpty(parts[1]) ? parts[1] : null;
            var hash = parts.Length > 2 && !string.IsNullOrEmpty(parts[2]) ? parts[2] : null;
            long? tsMs = null;
            if (parts.Length > 3 && long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long unixSecs))
                tsMs = unixSecs * 1000L;

            bool isCurrent = status.HeadRefType == "branch" && string.Equals(status.BranchName, name, StringComparison.Ordinal);
            branches.Add(new GitBranchInfo(name, isCurrent, upstream, hash, tsMs));
        }

        return (status.HeadRefType, status.BranchName, branches);
    }

    public async Task<GitCommitMessageInfo> GenerateCommitMessageAsync(
        string workspacePath,
        bool includeUnstaged,
        string? locale,
        IAgentClient agentClient,
        JsonObject effectiveSelection,
        string workspaceKey,
        CancellationToken ct)
    {
        var (status, changes) = await GetStatusAndChangesAsync(workspacePath, ct).ConfigureAwait(false);
        if (!status.IsRepository)
            throw NotRepository();

        var selected = changes
            .Where(c => c.IsStaged || (includeUnstaged && !c.IsStaged))
            .ToList();
        if (selected.Count == 0)
            throw GitFailed("No changes available to generate a commit message.");

        var fileSummarySb = new StringBuilder();
        int fileCount = 0;
        foreach (var c in selected)
        {
            if (fileCount >= MaxPromptFiles)
                break;
            fileSummarySb.AppendLine($"- [{c.Section}] {c.Kind} {c.RepoRelativePath} (+{c.Added}/-{c.Removed})");
            fileCount++;
        }

        var diffSb = new StringBuilder();
        int diffFiles = 0;
        foreach (var c in selected)
        {
            if (diffFiles >= MaxDiffFiles || diffSb.Length >= MaxDiffChars)
                break;
            var diff = await GetDiffAsync(workspacePath, c.RepoRelativePath, c.IsStaged, ct).ConfigureAwait(false);
            var body = !string.IsNullOrWhiteSpace(diff.Patch) ? diff.Patch : diff.Summary;
            if (string.IsNullOrWhiteSpace(body))
                continue;
            if (body.Length > MaxDiffCharsPerFile)
                body = body[..MaxDiffCharsPerFile] + "\n... (truncated)";
            var section = $"### {c.RepoRelativePath} ({c.Section})\n{body}\n\n";
            if (diffSb.Length + section.Length > MaxDiffChars)
            {
                int remain = MaxDiffChars - diffSb.Length;
                if (remain > 64)
                    diffSb.Append(section[..remain]);
                break;
            }
            diffSb.Append(section);
            diffFiles++;
        }

        var lang = !string.IsNullOrWhiteSpace(locale) && locale.Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? "Chinese"
            : "English";

        var prompt = $"""
            Generate a concise Git commit message in {lang} following Conventional Commits format (`type(optional-scope): subject`).
            Allowed types: feat, fix, docs, style, refactor, perf, test, build, ci, chore, revert.
            Return ONLY the commit message text without code fences or explanations.

            Branch: {status.BranchName ?? "(detached)"}
            Changed files:
            {fileSummarySb}
            Diff excerpts:
            {diffSb}
            """;

        var reqParams = new JsonObject
        {
            ["workspace"] = new JsonObject
            {
                ["workspacePath"] = status.WorkspacePath,
                ["workspaceKey"] = workspaceKey,
            },
            ["selection"] = effectiveSelection.DeepClone(),
            ["prompt"] = prompt,
            ["querySource"] = "git_commit_message",
        };

        using var genCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        genCts.CancelAfter(TimeSpan.FromSeconds(180));

        var raw = await agentClient.RequestAsync("workspace/generateText", reqParams, TimeSpan.FromSeconds(180), genCts.Token).ConfigureAwait(false);
        var rawText = raw?["text"]?.GetValue<string>()
            ?? raw?["content"]?.GetValue<string>()
            ?? raw?["message"]?.GetValue<string>()
            ?? "";

        var validated = ValidateCommitMessage(rawText);
        var providerId = effectiveSelection["providerId"]?.GetValue<string>() ?? "";
        var model = effectiveSelection["model"]?.GetValue<string>()
            ?? effectiveSelection["modelId"]?.GetValue<string>()
            ?? "";

        return new GitCommitMessageInfo(validated, providerId, model);
    }

    public static string ValidateCommitMessage(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = s.IndexOf('\n');
            if (firstNl >= 0)
            {
                s = s[(firstNl + 1)..];
                var lastFence = s.LastIndexOf("```", StringComparison.Ordinal);
                if (lastFence >= 0)
                    s = s[..lastFence];
                s = s.Trim();
            }
        }

        if (s.StartsWith("Commit message:", StringComparison.OrdinalIgnoreCase))
            s = s["Commit message:".Length..].Trim();

        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            s = s[1..^1].Trim();

        if (s.Length > MaxCommitMessageChars)
            s = s[..MaxCommitMessageChars].TrimEnd();

        var firstLine = s.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')[0].Trim();
        if (!IsValidConventionalHeader(firstLine))
        {
            throw GitFailed($"模型没有返回可用的 Conventional Commit 提交消息。({firstLine})");
        }

        return s;
    }

    public static bool IsValidConventionalHeader(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        int colonIdx = line.IndexOf(':');
        if (colonIdx <= 0)
            return false;

        var prefix = line[..colonIdx];
        var subject = line[(colonIdx + 1)..].Trim();
        if (string.IsNullOrEmpty(subject) || subject.Length > 100)
            return false;

        if (prefix.EndsWith('!'))
            prefix = prefix[..^1];

        string typePart;
        int parenOpen = prefix.IndexOf('(');
        if (parenOpen >= 0)
        {
            if (!prefix.EndsWith(')'))
                return false;
            var scope = prefix[(parenOpen + 1)..^1];
            if (string.IsNullOrWhiteSpace(scope) || scope.Contains(')'))
                return false;
            typePart = prefix[..parenOpen];
        }
        else
        {
            typePart = prefix;
        }

        return ConventionalTypes.Contains(typePart);
    }

    private async Task<string> CommitScopedStagedAsync(
        string workspacePath,
        GitRepoInfo repo,
        string message,
        IReadOnlyList<string> paths,
        CancellationToken ct)
    {
        var repoRels = paths.Select(p => NormalizeInputPath(workspacePath, repo.RepoRoot, p)).ToList();

        // Check for unmerged/conflicted stages
        List<string> lsArgs = ["ls-files", "--stage", "-z", "--"];
        lsArgs.AddRange(repoRels);
        var lsRes = await RunGitAsync(repo.RepoRoot, lsArgs, DefaultTimeoutMs, 4 * 1024 * 1024, null, ct).ConfigureAwait(false);
        if (lsRes.ExitCode != 0)
            throw GitFailed(lsRes.Stderr.Trim());

        var stagedEntries = new List<(string Mode, string Hash, string Path)>();
        foreach (var rec in SplitNull(lsRes.Stdout))
        {
            if (string.IsNullOrEmpty(rec))
                continue;
            int tabIdx = rec.IndexOf('\t');
            if (tabIdx <= 0)
                continue;
            var meta = rec[..tabIdx].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var filePath = rec[(tabIdx + 1)..];
            if (meta.Length < 3)
                continue;
            if (meta[2] != "0")
                throw GitFailed($"Cannot commit conflicted file: {filePath}");
            stagedEntries.Add((meta[0], meta[1], filePath));
        }

        // Also inspect porcelain v2 to capture rename originals for cleanup
        List<string> stArgs = ["status", "--porcelain=v2", "-z", "--"];
        stArgs.AddRange(repoRels);
        var stRes = await RunGitAsync(repo.RepoRoot, stArgs, DefaultTimeoutMs, 4 * 1024 * 1024, null, ct).ConfigureAwait(false);
        var cleanupPaths = new HashSet<string>(repoRels, StringComparer.Ordinal);
        if (stRes.ExitCode == 0)
        {
            var parsed = ParsePorcelainV2(stRes.Stdout);
            foreach (var e in parsed.Entries)
            {
                if (!string.IsNullOrEmpty(e.OrigPath))
                    cleanupPaths.Add(e.OrigPath);
            }
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"zcode-git-index-{Environment.ProcessId}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        Directory.CreateDirectory(tempDir);
        var tempIndex = Path.Combine(tempDir, "index");
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_INDEX_FILE"] = tempIndex,
        };

        try
        {
            var headCheck = await RunGitAsync(repo.RepoRoot, ["rev-parse", "--verify", "HEAD"], DefaultTimeoutMs, 4096, null, ct).ConfigureAwait(false);
            var readTreeArgs = headCheck.ExitCode == 0 ? new[] { "read-tree", "HEAD" } : new[] { "read-tree", "--empty" };
            var rtRes = await RunGitAsync(repo.RepoRoot, readTreeArgs, DefaultTimeoutMs, 64 * 1024, env, ct).ConfigureAwait(false);
            if (rtRes.ExitCode != 0)
                throw GitFailed(rtRes.Stderr.Trim());

            if (cleanupPaths.Count > 0)
            {
                List<string> rmArgs = ["update-index", "--force-remove", "--"];
                rmArgs.AddRange(cleanupPaths);
                await RunGitAsync(repo.RepoRoot, rmArgs, DefaultTimeoutMs, 64 * 1024, env, ct).ConfigureAwait(false);
            }

            foreach (var (mode, hash, p) in stagedEntries)
            {
                var addRes = await RunGitAsync(
                    repo.RepoRoot,
                    ["update-index", "--add", "--cacheinfo", $"{mode},{hash},{p}"],
                    DefaultTimeoutMs,
                    64 * 1024,
                    env,
                    ct).ConfigureAwait(false);
                if (addRes.ExitCode != 0)
                    throw GitFailed(addRes.Stderr.Trim());
            }

            var commitRes = await RunGitAsync(repo.RepoRoot, ["commit", "-m", message], CommitTimeoutMs, 256 * 1024, env, ct).ConfigureAwait(false);
            if (commitRes.ExitCode != 0)
            {
                var err = string.IsNullOrWhiteSpace(commitRes.Stderr) ? Encoding.UTF8.GetString(commitRes.Stdout).Trim() : commitRes.Stderr.Trim();
                throw GitFailed(string.IsNullOrEmpty(err) ? "git commit failed" : err);
            }

            var hashOut = await RevParseHeadAsync(repo.RepoRoot, ct).ConfigureAwait(false);

            if (cleanupPaths.Count > 0)
            {
                List<string> resetArgs = ["reset", "--quiet", "HEAD", "--"];
                resetArgs.AddRange(cleanupPaths);
                await RunGitAsync(repo.RepoRoot, resetArgs, DefaultTimeoutMs, 64 * 1024, null, ct).ConfigureAwait(false);
            }

            return hashOut;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private async Task<string> RevParseHeadAsync(string repoRoot, CancellationToken ct)
    {
        var res = await RunGitAsync(repoRoot, ["rev-parse", "HEAD"], DefaultTimeoutMs, 4096, null, ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
            throw GitFailed("git rev-parse HEAD failed");
        return Encoding.UTF8.GetString(res.Stdout).Trim();
    }

    private async Task<GitRepoInfo> RequireRepoAsync(string workspacePath, CancellationToken ct)
    {
        var repo = await ResolveRepoAsync(workspacePath, ct).ConfigureAwait(false);
        if (!repo.IsRepository)
            throw NotRepository();
        return repo;
    }

    private static HostRpcException NotRepository() =>
        new(HostErrorCodes.GitError, "The current workspace is not inside a Git repository.", "git.not-repository", retryable: false);

    private static HostRpcException GitFailed(string message)
    {
        var domain = message.Contains("not inside a Git repository", StringComparison.OrdinalIgnoreCase)
            ? "git.not-repository"
            : "git.failed";
        return new HostRpcException(HostErrorCodes.GitError, message, domain, retryable: false);
    }

    private static List<string> NormalizePathspecs(string workspacePath, string repoRoot, IReadOnlyList<string> paths)
    {
        var result = new List<string>(paths.Count);
        foreach (var p in paths)
        {
            var rel = NormalizeInputPath(workspacePath, repoRoot, p);
            result.Add($":(literal){rel}");
        }
        return result;
    }

    public static string NormalizeInputPath(string workspacePath, string repoRoot, string rawPath)
    {
        var trimmed = rawPath.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "." || trimmed == "..")
            throw GitFailed($"Path is outside repository scope: {rawPath}");

        var candidate = Path.IsPathRooted(trimmed)
            ? trimmed
            : Path.Combine(workspacePath, trimmed);

        // Canonicalize parent directory only so file symlinks are not dereferenced.
        var fullCandidate = Path.GetFullPath(candidate);
        var parentDir = Path.GetDirectoryName(fullCandidate);
        var leafName = Path.GetFileName(fullCandidate);
        if (string.IsNullOrEmpty(leafName))
            throw GitFailed($"Path is outside repository scope: {rawPath}");

        string resolvedParent = parentDir is not null && Directory.Exists(parentDir)
            ? RealPathOrSelf(parentDir)
            : (parentDir ?? "");
        var resolvedFull = NormalizePath(Path.Combine(resolvedParent, leafName));
        var resolvedRoot = NormalizePath(RealPathOrSelf(repoRoot)).TrimEnd('/');

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!resolvedFull.StartsWith(resolvedRoot + "/", comparison))
            throw GitFailed($"Path is outside repository scope: {rawPath}");

        var rel = resolvedFull[(resolvedRoot.Length + 1)..];
        if (string.IsNullOrEmpty(rel) || rel == "." || rel == ".." || rel.StartsWith("../", StringComparison.Ordinal))
            throw GitFailed($"Path is outside repository scope: {rawPath}");

        return rel;
    }

    private static GitDiffInfo BuildUntrackedDiff(string repoRel, string fullPath)
    {
        byte[] bytes;
        try
        {
            var fi = new FileInfo(fullPath);
            // Read up to MaxPreviewBytes + 1 to check binary before truncation
            int toRead = (int)Math.Min(fi.Length, MaxPreviewBytes + 1);
            bytes = new byte[toRead];
            using var fs = File.OpenRead(fullPath);
            int offset = 0;
            while (offset < toRead)
            {
                int n = fs.Read(bytes, offset, toRead - offset);
                if (n <= 0) break;
                offset += n;
            }
            if (offset < bytes.Length)
                Array.Resize(ref bytes, offset);

            if (Array.IndexOf(bytes, (byte)0) >= 0)
                return new GitDiffInfo(repoRel, "binary", null, "Binary diff is not previewable.", Truncated: false);

            if (fi.Length > MaxPreviewBytes)
                return new GitDiffInfo(repoRel, "truncated", null, "Git diff output exceeded the preview limit.", Truncated: true);
        }
        catch (Exception ex)
        {
            return new GitDiffInfo(repoRel, "unavailable", null, ex.Message, Truncated: false);
        }

        if (bytes.Length == 0)
            return new GitDiffInfo(repoRel, "unavailable", null, "No diff available for this file.", Truncated: false);

        var content = Encoding.UTF8.GetString(bytes);
        bool endsWithNewline = content.EndsWith('\n');
        var rawLines = content.Split('\n');
        int lineCount = endsWithNewline ? rawLines.Length - 1 : rawLines.Length;

        var sb = new StringBuilder();
        sb.AppendLine("--- /dev/null");
        sb.AppendLine($"+++ b/{repoRel}");
        sb.AppendLine($"@@ -0,0 +1,{lineCount} @@");
        for (int i = 0; i < lineCount; i++)
        {
            var line = rawLines[i].TrimEnd('\r');
            sb.Append('+').AppendLine(line);
        }
        if (!endsWithNewline)
            sb.AppendLine(@"\ No newline at end of file");

        return new GitDiffInfo(repoRel, "patch", sb.ToString(), null, Truncated: false);
    }

    private static long CountUntrackedLines(string fullPath)
    {
        try
        {
            var fi = new FileInfo(fullPath);
            if (!fi.Exists || fi.Length == 0 || fi.Length > UntrackedStatMaxBytes)
                return 0;

            var bytes = File.ReadAllBytes(fullPath);
            if (Array.IndexOf(bytes, (byte)0) >= 0)
                return 0;

            long lines = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] == (byte)'\n')
                    lines++;
            }
            if (bytes[^1] != (byte)'\n')
                lines++;
            return lines;
        }
        catch
        {
            return 0;
        }
    }

    private sealed record PorcelainEntry(
        string RepoRelativePath,
        string X,
        string Y,
        bool IsUntracked,
        bool IsConflicted,
        string? OrigPath);

    private sealed record PorcelainResult(
        string? BranchName,
        string? TrackingBranchName,
        string HeadRefType,
        long Ahead,
        long Behind,
        List<PorcelainEntry> Entries);

    private static PorcelainResult ParsePorcelainV2(byte[] stdout)
    {
        string? branchName = null;
        string? tracking = null;
        string headRefType = "detached";
        long ahead = 0;
        long behind = 0;
        var entries = new List<PorcelainEntry>();

        var records = SplitNull(stdout);
        for (int i = 0; i < records.Count; i++)
        {
            var rec = records[i];
            if (string.IsNullOrEmpty(rec))
                continue;

            if (rec.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                var head = rec["# branch.head ".Length..].Trim();
                if (head == "(detached)")
                {
                    branchName = null;
                    headRefType = "detached";
                }
                else
                {
                    branchName = head;
                    headRefType = "branch";
                }
            }
            else if (rec.StartsWith("# branch.upstream ", StringComparison.Ordinal))
            {
                tracking = rec["# branch.upstream ".Length..].Trim();
            }
            else if (rec.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var parts = rec["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    long.TryParse(parts[0].TrimStart('+'), NumberStyles.Integer, CultureInfo.InvariantCulture, out ahead);
                    long.TryParse(parts[1].TrimStart('-'), NumberStyles.Integer, CultureInfo.InvariantCulture, out behind);
                }
            }
            else if (rec.StartsWith("? ", StringComparison.Ordinal))
            {
                var path = rec[2..];
                entries.Add(new PorcelainEntry(path, "", "?", IsUntracked: true, IsConflicted: false, OrigPath: null));
            }
            else if (rec.StartsWith("1 ", StringComparison.Ordinal))
            {
                // 1 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <path>
                var parts = rec.Split(' ', 9);
                if (parts.Length == 9 && parts[1].Length == 2)
                {
                    entries.Add(new PorcelainEntry(parts[8], parts[1][0].ToString(), parts[1][1].ToString(), false, false, null));
                }
            }
            else if (rec.StartsWith("2 ", StringComparison.Ordinal))
            {
                // 2 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <X><score> <path>\0<origPath>
                var parts = rec.Split(' ', 10);
                string? orig = (i + 1 < records.Count) ? records[++i] : null;
                if (parts.Length == 10 && parts[1].Length == 2)
                {
                    entries.Add(new PorcelainEntry(parts[9], parts[1][0].ToString(), parts[1][1].ToString(), false, false, orig));
                }
            }
            else if (rec.StartsWith("u ", StringComparison.Ordinal))
            {
                // u <XY> <sub> <m1> <m2> <m3> <mW> <h1> <h2> <h3> <path>
                var parts = rec.Split(' ', 11);
                if (parts.Length == 11 && parts[1].Length == 2)
                {
                    entries.Add(new PorcelainEntry(parts[10], parts[1][0].ToString(), parts[1][1].ToString(), false, true, null));
                }
            }
        }

        return new PorcelainResult(branchName, tracking, headRefType, ahead, behind, entries);
    }

    private static Dictionary<string, (long Added, long Removed)> ParseNumstat(byte[] stdout)
    {
        var map = new Dictionary<string, (long Added, long Removed)>(StringComparer.Ordinal);
        var records = SplitNull(stdout);
        for (int i = 0; i < records.Count; i++)
        {
            var rec = records[i];
            if (string.IsNullOrEmpty(rec))
                continue;
            var parts = rec.Split('\t');
            if (parts.Length < 3)
                continue;

            long added = parts[0] == "-" ? 0 : long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) ? a : 0;
            long removed = parts[1] == "-" ? 0 : long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r : 0;
            string path = parts[2];

            if (string.IsNullOrEmpty(path))
            {
                // Rename record: next 2 NUL records are oldPath, newPath
                if (i + 2 < records.Count)
                {
                    i += 2;
                    path = records[i];
                }
                else
                {
                    break;
                }
            }

            if (!string.IsNullOrEmpty(path))
                map[path] = (added, removed);
        }

        return map;
    }

    private static List<string> SplitNull(byte[] data)
    {
        var result = new List<string>();
        int start = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] == 0)
            {
                result.Add(Encoding.UTF8.GetString(data, start, i - start));
                start = i + 1;
            }
        }
        if (start < data.Length)
            result.Add(Encoding.UTF8.GetString(data, start, data.Length - start));
        return result;
    }

    private static string InferKind(string statusChar) => statusChar switch
    {
        "A" => "added",
        "D" => "deleted",
        "R" => "renamed",
        _ => "modified",
    };

    public static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return "";
        var s = path;
        if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            s = @"\\" + s[8..];
        else if (s.StartsWith(@"\\?\", StringComparison.Ordinal)
            && !s.StartsWith(@"\\?\GLOBALROOT", StringComparison.OrdinalIgnoreCase)
            && !s.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            s = s[4..];
        return s.Replace('\\', '/');
    }

    public static string RealPathOrSelf(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (Directory.Exists(full))
            {
                var info = new DirectoryInfo(full);
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                return target?.FullName ?? full;
            }
            if (File.Exists(full))
            {
                var info = new FileInfo(full);
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                return target?.FullName ?? full;
            }
            return full;
        }
        catch
        {
            return path;
        }
    }

    public static bool SamePath(string a, string b)
    {
        var na = NormalizePath(RealPathOrSelf(a)).TrimEnd('/');
        var nb = NormalizePath(RealPathOrSelf(b)).TrimEnd('/');
        return string.Equals(na, nb, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
