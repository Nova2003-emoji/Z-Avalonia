using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.SystemIo;

namespace ZCode.Host.Tests;

public sealed partial class Phase5SystemIoTests : IAsyncLifetime
{
    private string _tempHome = null!;
    private string _tempWorkspace = null!;
    private InProcessHostRuntime _runtime = null!;
    private Phase5FakeAgentFactory _fakeAgentFactory = null!;

    public Task InitializeAsync()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), $"zcode-p5-{Guid.NewGuid():N}");
        _tempHome = Path.Combine(baseDir, "home");
        _tempWorkspace = Path.Combine(baseDir, "workspace");
        Directory.CreateDirectory(_tempHome);
        Directory.CreateDirectory(_tempWorkspace);

        _fakeAgentFactory = new Phase5FakeAgentFactory();
        var paths = new ZCodePaths(homeDir: _tempHome);
        _runtime = InProcessHostFactory.CreateRuntime(
            paths: paths,
            launchWorkspace: _tempWorkspace,
            agentFactory: _fakeAgentFactory);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _runtime.DisposeAsync();
        try
        {
            var parent = Path.GetDirectoryName(_tempHome);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                Directory.Delete(parent, recursive: true);
        }
        catch
        {
        }
    }

    private async Task<JsonNode> CallAsync(string method, JsonObject? parameters = null)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = method,
        };
        if (parameters is not null)
            req["params"] = parameters;

        var raw = Encoding.UTF8.GetBytes(req.ToJsonString());
        var respBytes = await _runtime.Dispatcher.DispatchFrameAsync(raw, CancellationToken.None);
        Assert.NotNull(respBytes);
        var resp = JsonNode.Parse(respBytes!)!.AsObject();
        if (resp["error"] is not null)
            throw new Xunit.Sdk.XunitException($"RPC {method} failed: {resp["error"]!.ToJsonString()}");
        return resp["result"]!;
    }

    private async Task<JsonObject> CallExpectErrorAsync(string method, JsonObject? parameters = null)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = method,
        };
        if (parameters is not null)
            req["params"] = parameters;

        var raw = Encoding.UTF8.GetBytes(req.ToJsonString());
        var respBytes = await _runtime.Dispatcher.DispatchFrameAsync(raw, CancellationToken.None);
        Assert.NotNull(respBytes);
        var resp = JsonNode.Parse(respBytes!)!.AsObject();
        Assert.NotNull(resp["error"]);
        return resp["error"]!.AsObject();
    }

    private static async Task InitGitRepoAsync(string dir)
    {
        var git = new GitEngine();
        Assert.Equal(0, (await git.RunGitAsync(dir, ["init", "-b", "main"])).ExitCode);
        Assert.Equal(0, (await git.RunGitAsync(dir, ["config", "user.email", "test@zcode.local"])).ExitCode);
        Assert.Equal(0, (await git.RunGitAsync(dir, ["config", "user.name", "ZCode Test"])).ExitCode);
        Assert.Equal(0, (await git.RunGitAsync(dir, ["config", "commit.gpgsign", "false"])).ExitCode);
        Assert.Equal(0, (await git.RunGitAsync(dir, ["config", "core.autocrlf", "false"])).ExitCode);
    }

    // =========================================================================
    // 1. Git RPC Tests
    // =========================================================================

    [Fact]
    public async Task Git_Status_Diff_Stage_Unstage_Discard_Commit_Branches_EndToEnd()
    {
        // Non-repo returns isRepository=false
        var nonRepo = (await CallAsync("git.status")).AsObject();
        Assert.False(nonRepo["status"]!["isRepository"]!.GetValue<bool>());
        Assert.True(nonRepo["status"]!["isGitAvailable"]!.GetValue<bool>());
        Assert.Empty(nonRepo["changes"]!.AsArray());

        await InitGitRepoAsync(_tempWorkspace);
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, "hello.txt"), "line1\nline2\n");

        // Untracked file appears in git.status & git.changes alias
        var st1 = (await CallAsync("git.changes")).AsObject();
        Assert.True(st1["status"]!["isRepository"]!.GetValue<bool>());
        Assert.True(st1["status"]!["isDirty"]!.GetValue<bool>());
        var c1 = st1["changes"]!.AsArray();
        Assert.Single(c1);
        Assert.Equal("untracked", c1[0]!["section"]!.GetValue<string>());
        Assert.Equal(2L, c1[0]!["added"]!.GetValue<long>());

        // Untracked diff synthesizes unified patch
        var untrackedDiff = (await CallAsync("git.diff", new JsonObject { ["path"] = "hello.txt", ["staged"] = false })).AsObject();
        Assert.Equal("patch", untrackedDiff["availability"]!.GetValue<string>());
        Assert.Contains("+++ b/hello.txt", untrackedDiff["patch"]!.GetValue<string>());
        Assert.Contains("+line1", untrackedDiff["patch"]!.GetValue<string>());

        // Stage -> verify staged -> unstage -> re-stage -> commit
        var stageRes = (await CallAsync("git.stage", new JsonObject { ["path"] = "hello.txt" })).AsObject();
        Assert.True(stageRes["ok"]!.GetValue<bool>());
        Assert.True(stageRes["revision"]!.GetValue<long>() >= 2);

        var st2 = (await CallAsync("git.status")).AsObject();
        Assert.Equal("staged", st2["changes"]![0]!["section"]!.GetValue<string>());

        await CallAsync("git.unstage", new JsonObject { ["paths"] = new JsonArray((JsonNode)JsonValue.Create("hello.txt")!) });
        var st3 = (await CallAsync("git.status")).AsObject();
        Assert.Equal("untracked", st3["changes"]![0]!["section"]!.GetValue<string>());
        Assert.Equal("line1\nline2\n", await File.ReadAllTextAsync(Path.Combine(_tempWorkspace, "hello.txt")));

        await CallAsync("git.stage", new JsonObject { ["paths"] = new JsonArray((JsonNode)JsonValue.Create("hello.txt")!) });
        var commitRes = (await CallAsync("git.commit", new JsonObject { ["message"] = "feat: initial hello" })).AsObject();
        Assert.False(string.IsNullOrWhiteSpace(commitRes["commitHash"]!.GetValue<string>()));
        Assert.False(commitRes["status"]!["isDirty"]!.GetValue<bool>());

        // Post-initial-commit stage -> unstage preserves working tree content
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, "second.txt"), "alpha\nbeta\n");
        await CallAsync("git.stage", new JsonObject { ["paths"] = new JsonArray((JsonNode)JsonValue.Create("second.txt")!) });
        var stPostStage = (await CallAsync("git.status")).AsObject();
        Assert.Contains(stPostStage["changes"]!.AsArray(), c => c!["repoRelativePath"]!.GetValue<string>() == "second.txt" && c["section"]!.GetValue<string>() == "staged");
        await CallAsync("git.unstage", new JsonObject { ["paths"] = new JsonArray((JsonNode)JsonValue.Create("second.txt")!) });
        var stPostUnstage = (await CallAsync("git.status")).AsObject();
        Assert.Contains(stPostUnstage["changes"]!.AsArray(), c => c!["repoRelativePath"]!.GetValue<string>() == "second.txt" && c["section"]!.GetValue<string>() == "untracked");
        Assert.Equal("alpha\nbeta\n", await File.ReadAllTextAsync(Path.Combine(_tempWorkspace, "second.txt")));
        File.Delete(Path.Combine(_tempWorkspace, "second.txt"));

        // Branches
        var brRes = (await CallAsync("git.branches")).AsObject();
        Assert.Equal("branch", brRes["headRefType"]!.GetValue<string>());
        Assert.Equal("main", brRes["currentBranchName"]!.GetValue<string>());
        Assert.Contains(brRes["branches"]!.AsArray(), b => b!["name"]!.GetValue<string>() == "main" && b["isCurrent"]!.GetValue<bool>());

        // Modify + discard restores tracked file
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, "hello.txt"), "modified\n");
        var modDiff = (await CallAsync("git.diff", new JsonObject { ["path"] = "hello.txt" })).AsObject();
        Assert.Equal("patch", modDiff["availability"]!.GetValue<string>());
        Assert.Contains("+modified", modDiff["patch"]!.GetValue<string>());

        await CallAsync("git.discard", new JsonObject { ["path"] = "hello.txt" });
        Assert.Equal("line1\nline2\n", (await File.ReadAllTextAsync(Path.Combine(_tempWorkspace, "hello.txt"))).Replace("\r\n", "\n"));

        // Path traversal rejected
        var err = await CallExpectErrorAsync("git.diff", new JsonObject { ["path"] = "../outside.txt" });
        Assert.Equal(HostErrorCodes.GitError, err["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Git_GenerateCommitMessage_ValidatesConventionalFormat()
    {
        await InitGitRepoAsync(_tempWorkspace);
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, "app.cs"), "Console.WriteLine(1);\n");
        await CallAsync("git.stage", new JsonObject { ["path"] = "app.cs" });

        _fakeAgentFactory.NextGenerateTextResponse = "```text\nfeat(host): add pure dotnet git engine\n```";
        var res = (await CallAsync("git.generateCommitMessage", new JsonObject { ["locale"] = "en-US" })).AsObject();
        Assert.Equal("feat(host): add pure dotnet git engine", res["message"]!.GetValue<string>());

        _fakeAgentFactory.NextGenerateTextResponse = "not a conventional commit message";
        var err = await CallExpectErrorAsync("git.generateCommitMessage");
        Assert.Equal(HostErrorCodes.GitError, err["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Git_PathsWithSpaces_And_ScopedRenameCommit_PreserveFullPathsAndOrigPath()
    {
        await InitGitRepoAsync(_tempWorkspace);
        var subDir = Path.Combine(_tempWorkspace, "my folder");
        Directory.CreateDirectory(subDir);
        var oldRel = "my folder/old name.txt";
        var newRel = "my folder/new name.txt";
        var otherRel = "other file.txt";
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, oldRel), "alpha\nbeta\ngamma\n");
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, otherRel), "keep\n");

        await CallAsync("git.stage", new JsonObject { ["paths"] = new JsonArray((JsonNode)JsonValue.Create(oldRel)!, (JsonNode)JsonValue.Create(otherRel)!) });
        await CallAsync("git.commit", new JsonObject { ["message"] = "chore: initial spaced files" });

        // Rename spaced file and also modify an unrelated spaced file.
        File.Move(Path.Combine(_tempWorkspace, oldRel), Path.Combine(_tempWorkspace, newRel));
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, otherRel), "keep-updated\n");
        await CallAsync("git.stage", new JsonObject { ["paths"] = new JsonArray((JsonNode)JsonValue.Create(oldRel)!, (JsonNode)JsonValue.Create(newRel)!) });

        var status = (await CallAsync("git.status")).AsObject();
        var changes = status["changes"]!.AsArray();
        // Path with spaces must NOT be truncated, and paired rename NUL record must not desync subsequent entries.
        Assert.Contains(changes, c => c!["repoRelativePath"]!.GetValue<string>() == newRel && c["section"]!.GetValue<string>() == "staged");
        Assert.Contains(changes, c => c!["repoRelativePath"]!.GetValue<string>() == otherRel && c["section"]!.GetValue<string>() == "unstaged");

        // Scoped staged commit of the renamed file exercises `ls-files --stage` UTF-8 decoding AND `OrigPath` cleanup.
        await CallAsync("git.commit", new JsonObject
        {
            ["message"] = "refactor: rename spaced file",
            ["paths"] = new JsonArray((JsonNode)JsonValue.Create(newRel)!),
            ["stagedOnly"] = true,
        });

        var postStatus = (await CallAsync("git.status")).AsObject();
        var postChanges = postStatus["changes"]!.AsArray();
        Assert.DoesNotContain(postChanges, c => c!["repoRelativePath"]!.GetValue<string>() == oldRel);
        Assert.DoesNotContain(postChanges, c => c!["repoRelativePath"]!.GetValue<string>() == newRel);
        Assert.Contains(postChanges, c => c!["repoRelativePath"]!.GetValue<string>() == otherRel && c["section"]!.GetValue<string>() == "unstaged");
    }

    // =========================================================================
    // 2. Worktree RPC Tests
    // =========================================================================

    [Fact]
    public async Task Worktree_List_Create_CarryChanges_And_Remove_EndToEnd()
    {
        await InitGitRepoAsync(_tempWorkspace);
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, "base.txt"), "base\n");
        await CallAsync("git.stage", new JsonObject { ["path"] = "base.txt" });
        await CallAsync("git.commit", new JsonObject { ["message"] = "chore: init" });

        // Empty list initially
        var list0 = (await CallAsync("worktree.list")).AsObject();
        Assert.NotNull(list0["sourceRoot"]);
        Assert.Empty(list0["worktrees"]!.AsArray());

        // Create clean worktree
        var created = (await CallAsync("worktree.create", new JsonObject { ["startRef"] = "HEAD" })).AsObject();
        Assert.True(created["ok"]!.GetValue<bool>());
        var wtPath = created["worktree"]!["path"]!.GetValue<string>();
        Assert.True(Directory.Exists(wtPath));
        Assert.Equal("ok", created["worktree"]!["state"]!.GetValue<string>());
        Assert.False(created["worktree"]!["dirty"]!.GetValue<bool>());

        // Listed
        var list1 = (await CallAsync("worktree.list")).AsObject();
        Assert.Single(list1["worktrees"]!.AsArray());

        // Dirty worktree refused on remove (even with force=true for real uncommitted changes)
        await File.WriteAllTextAsync(Path.Combine(wtPath, "dirty.txt"), "uncommitted\n");
        var rmDirty = (await CallAsync("worktree.remove", new JsonObject { ["path"] = wtPath, ["force"] = true })).AsObject();
        Assert.False(rmDirty["ok"]!.GetValue<bool>());
        Assert.Equal("worktree-dirty", rmDirty["error"]!["code"]!.GetValue<string>());

        // Clean up dirty file -> remove succeeds
        File.Delete(Path.Combine(wtPath, "dirty.txt"));
        var rmOk = (await CallAsync("worktree.remove", new JsonObject { ["path"] = wtPath })).AsObject();
        Assert.True(rmOk["ok"]!.GetValue<bool>());
        Assert.False(Directory.Exists(wtPath));

        // CarryChanges creates dirty worktree with untracked + modified changes
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, "base.txt"), "base-edited\n");
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, "extra.txt"), "extra\n");
        var carried = (await CallAsync("worktree.create", new JsonObject { ["carryChanges"] = true })).AsObject();
        Assert.True(carried["ok"]!.GetValue<bool>());
        var carriedPath = carried["worktree"]!["path"]!.GetValue<string>();
        Assert.Equal("base-edited\n", (await File.ReadAllTextAsync(Path.Combine(carriedPath, "base.txt"))).Replace("\r\n", "\n"));
        Assert.Equal("extra\n", (await File.ReadAllTextAsync(Path.Combine(carriedPath, "extra.txt"))).Replace("\r\n", "\n"));

        // Unmanaged path rejected
        var rmUnmanaged = (await CallAsync("worktree.remove", new JsonObject { ["path"] = _tempWorkspace })).AsObject();
        Assert.False(rmUnmanaged["ok"]!.GetValue<bool>());
        Assert.Equal("not-managed", rmUnmanaged["error"]!["code"]!.GetValue<string>());
    }

    // =========================================================================
    // 3. FileSystem & Watcher RPC Tests
    // =========================================================================

    [Fact]
    public async Task Fs_List_Read_Write_Search_Binary_And_TraversalGuard()
    {
        Directory.CreateDirectory(Path.Combine(_tempWorkspace, "src"));
        Directory.CreateDirectory(Path.Combine(_tempWorkspace, "node_modules"));
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, ".gitignore"), "*.log\n");
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, "node_modules", "ignored.js"), "ignored");
        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, "debug.log"), "secret");

        // Write + Read
        var wr = (await CallAsync("fs.write", new JsonObject
        {
            ["path"] = "src/hello.txt",
            ["content"] = "alpha\nNeedleLine here\nomega\n",
        })).AsObject();
        Assert.Equal("src/hello.txt", wr["relativePath"]!.GetValue<string>());
        Assert.True(wr["bytesWritten"]!.GetValue<long>() > 0);

        var rd = (await CallAsync("fs.read", new JsonObject { ["path"] = "src/hello.txt" })).AsObject();
        Assert.False(rd["isBinary"]!.GetValue<bool>());
        Assert.Contains("NeedleLine", rd["content"]!.GetValue<string>());

        // Binary detection
        await File.WriteAllBytesAsync(Path.Combine(_tempWorkspace, "bin.dat"), [0x01, 0x00, 0x02, 0x03]);
        var binRd = (await CallAsync("fs.read", new JsonObject { ["path"] = "bin.dat" })).AsObject();
        Assert.True(binRd["isBinary"]!.GetValue<bool>());
        Assert.Equal("", binRd["content"]!.GetValue<string>());

        // List ignores node_modules & *.log, dirs before files
        var ls = (await CallAsync("fs.list", new JsonObject { ["depth"] = 1 })).AsObject();
        var names = ls["entries"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()).ToList();
        Assert.Equal("src", names[0]);
        Assert.DoesNotContain("node_modules", names);
        Assert.DoesNotContain("debug.log", names);

        // Search content + file
        var searchContent = (await CallAsync("fs.search", new JsonObject { ["query"] = "needleline", ["mode"] = "content" })).AsObject();
        Assert.Single(searchContent["items"]!.AsArray());
        Assert.Equal(2L, searchContent["items"]![0]!["line"]!.GetValue<long>());

        var searchFile = (await CallAsync("fs.search", new JsonObject { ["query"] = "hello", ["mode"] = "file" })).AsObject();
        Assert.Single(searchFile["items"]!.AsArray());
        Assert.Null(searchFile["items"]![0]!["line"]);

        // Traversal blocked
        var err = await CallExpectErrorAsync("fs.read", new JsonObject { ["path"] = "../escape.txt" });
        Assert.Equal(HostErrorCodes.FsError, err["code"]!.GetValue<int>());
        Assert.Equal("fs.path-traversal", err["data"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Fs_Watch_EmitsChangedEvent_And_UnwatchStops()
    {
        var events = new ConcurrentQueue<JsonObject>();
        using var sub = _runtime.EventBus.Subscribe(frame =>
        {
            var node = JsonNode.Parse(frame)?.AsObject();
            if (node?["method"]?.GetValue<string>() == "evt.fs.changed")
                events.Enqueue(node["params"]!.AsObject());
        });

        var watchRes = (await CallAsync("fs.watch", new JsonObject { ["recursive"] = true })).AsObject();
        var watchId = watchRes["watchId"]!.GetValue<string>();
        Assert.StartsWith("fw-", watchId);

        await File.WriteAllTextAsync(Path.Combine(_tempWorkspace, "watched.txt"), "hello");

        JsonObject? received = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (events.TryDequeue(out var ev))
            {
                received = ev;
                break;
            }
            await Task.Delay(50);
        }

        Assert.NotNull(received);
        Assert.Equal(watchId, received!["watchId"]!.GetValue<string>());
        Assert.Contains("watched.txt", received["changedPath"]!.GetValue<string>());

        var unw = (await CallAsync("fs.unwatch", new JsonObject { ["watchId"] = watchId })).AsObject();
        Assert.True(unw["ok"]!.GetValue<bool>());
    }

    // =========================================================================
    // 4. Cross-Platform PTY RPC Tests
    // =========================================================================

    [Fact]
    public async Task Pty_Open_Write_Echo_Resize_Close_EndToEnd()
    {
        var output = new StringBuilder();
        var seqs = new ConcurrentQueue<long>();
        using var sub = _runtime.EventBus.Subscribe(frame =>
        {
            var node = JsonNode.Parse(frame)?.AsObject();
            if (node?["method"]?.GetValue<string>() == "evt.pty.data")
            {
                var p = node["params"]!.AsObject();
                seqs.Enqueue(p["chunkSeq"]!.GetValue<long>());
                lock (output)
                    output.Append(p["data"]!.GetValue<string>());
            }
        });

        var opened = (await CallAsync("pty.create", new JsonObject
        {
            ["cwd"] = _tempWorkspace,
            ["cols"] = 80,
            ["rows"] = 24,
        })).AsObject();

        var ptyId = opened["ptyId"]!.GetValue<string>();
        Assert.Equal(80, opened["cols"]!.GetValue<int>());
        Assert.Equal(24, opened["rows"]!.GetValue<int>());

        var lineEnding = OperatingSystem.IsWindows() ? "\r\n" : "\n";
        var wr = (await CallAsync("pty.write", new JsonObject
        {
            ["ptyId"] = ptyId,
            ["data"] = $"echo ZCODE_PTY_MARKER_12345{lineEnding}",
        })).AsObject();
        Assert.True(wr["ok"]!.GetValue<bool>());
        Assert.True(wr["bytes"]!.GetValue<int>() > 0);

        var rsz = (await CallAsync("pty.resize", new JsonObject
        {
            ["ptyId"] = ptyId,
            ["cols"] = 100,
            ["rows"] = 40,
        })).AsObject();
        Assert.Equal(100, rsz["cols"]!.GetValue<int>());
        Assert.Equal(40, rsz["rows"]!.GetValue<int>());

        var deadline = DateTime.UtcNow.AddSeconds(15);
        bool seenMarker = false;
        while (DateTime.UtcNow < deadline)
        {
            string snapshot;
            lock (output)
                snapshot = output.ToString();
            var plain = AnsiEscapePattern().Replace(snapshot, string.Empty);
            if (plain.Contains("ZCODE_PTY_MARKER_12345", StringComparison.Ordinal))
            {
                seenMarker = true;
                break;
            }
            await Task.Delay(50);
        }

        Assert.True(seenMarker, $"Expected PTY output to contain marker; got: {output}");
        Assert.NotEmpty(seqs);

        var cl1 = (await CallAsync("pty.close", new JsonObject { ["ptyId"] = ptyId })).AsObject();
        Assert.True(cl1["ok"]!.GetValue<bool>());
        Assert.True(cl1["closed"]!.GetValue<bool>());

        var cl2 = (await CallAsync("pty.dispose", new JsonObject { ["ptyId"] = ptyId })).AsObject();
        Assert.True(cl2["ok"]!.GetValue<bool>());
        Assert.False(cl2["closed"]!.GetValue<bool>());

        var err = await CallExpectErrorAsync("pty.write", new JsonObject { ["ptyId"] = ptyId, ["data"] = "x" });
        Assert.Equal(HostErrorCodes.PtyError, err["code"]!.GetValue<int>());
        Assert.Equal("pty.not-found", err["data"]!["code"]!.GetValue<string>());
    }

    // =========================================================================
    // 5. SSH Remote RPC & Config Tests
    // =========================================================================

    [Fact]
    public async Task Remote_Host_Project_Prefs_Validation_And_SshConfigParsing()
    {
        // Reject password auth
        var pwErr = await CallExpectErrorAsync("remote.saveHost", new JsonObject
        {
            ["id"] = "h-pw",
            ["target"] = new JsonObject { ["host"] = "example.com", ["password"] = "not-allowed" },
        });
        Assert.Equal(HostErrorCodes.RemoteError, pwErr["code"]!.GetValue<int>());
        Assert.Equal("remote.password-unsupported", pwErr["data"]!["code"]!.GetValue<string>());

        // Reject leading dash injection
        var dashErr = await CallExpectErrorAsync("remote.saveHost", new JsonObject
        {
            ["id"] = "h-dash",
            ["target"] = new JsonObject { ["host"] = "-oProxyCommand=evil" },
        });
        Assert.Equal(HostErrorCodes.RemoteError, dashErr["code"]!.GetValue<int>());

        // Save valid host
        var saved = (await CallAsync("remote.saveHost", new JsonObject
        {
            ["id"] = "devbox",
            ["displayName"] = "Dev Box",
            ["target"] = new JsonObject
            {
                ["host"] = "198.51.100.10",
                ["username"] = "dev",
                ["port"] = 22,
            },
        })).AsObject();
        Assert.Equal("devbox", saved["id"]!.GetValue<string>());
        Assert.Equal("ssh", saved["kind"]!.GetValue<string>());

        // List / status / readDirectory
        var listed = (await CallAsync("remote.listHosts")).AsObject();
        Assert.Single(listed["hosts"]!.AsArray());
        Assert.Equal("offline", listed["hosts"]![0]!["connectionStatus"]!.GetValue<string>());
        Assert.True(listed["autoReconnect"]!.GetValue<bool>());

        var dir = (await CallAsync("remote.readDirectory")).AsObject();
        Assert.Null(dir["autoReconnect"]);

        // Add & remove project
        var proj = (await CallAsync("remote.addProject", new JsonObject
        {
            ["hostId"] = "devbox",
            ["project"] = new JsonObject
            {
                ["projectId"] = "proj-1",
                ["name"] = "Remote Repo",
                ["roots"] = new JsonArray((JsonNode)new JsonObject { ["rootPath"] = "/home/dev/repo", ["isPrimary"] = true }),
            },
        })).AsObject();
        var entryId = proj["id"]!.GetValue<string>();
        Assert.Equal("proj-1", proj["projectId"]!.GetValue<string>());

        // Auto-reconnect toggle
        var ar = (await CallAsync("remote.setAutoReconnect", new JsonObject { ["enabled"] = false })).AsObject();
        Assert.False(ar["autoReconnect"]!.GetValue<bool>());

        // Disconnect unknown/offline host is idempotent
        var disc = (await CallAsync("remote.disconnect", new JsonObject { ["hostId"] = "devbox" })).AsObject();
        Assert.True(disc["alreadyDisconnected"]!.GetValue<bool>());
        Assert.Equal("offline", disc["connectionStatus"]!.GetValue<string>());

        await CallAsync("remote.removeProject", new JsonObject { ["entryId"] = entryId });
        var rmHost = (await CallAsync("remote.removeHost", new JsonObject { ["hostId"] = "devbox" })).AsObject();
        Assert.Empty(rmHost["hosts"]!.AsArray());

        // SSH config alias parsing
        var sshCfg = Path.Combine(_tempHome, "ssh_config");
        await File.WriteAllTextAsync(sshCfg, """
            # comment
            Host dev-box prod-1 *.internal !excluded
                User pi
            Host another
                HostName 10.0.0.2
            """);
        var aliases = RemoteSshService.ParseSshConfigAliases(sshCfg);
        Assert.Equal(["another", "dev-box", "prod-1"], aliases);
    }

    // =========================================================================
    // Fake Agent for git.generateCommitMessage
    // =========================================================================
    private sealed class Phase5FakeAgentFactory : IAgentFactory
    {
        public string NextGenerateTextResponse { get; set; } = "feat: default";

        public Task<IAgentClient> SpawnAsync(string workspacePath, CancellationToken ct = default)
        {
            return Task.FromResult<IAgentClient>(new Phase5FakeAgentClient(workspacePath, () => NextGenerateTextResponse));
        }
    }

    private sealed class Phase5FakeAgentClient : IAgentClient
    {
        private readonly Func<string> _getText;

        public Phase5FakeAgentClient(string workspacePath, Func<string> getText)
        {
            WorkspacePath = workspacePath;
            _getText = getText;
            ModelSettings = JsonNode.Parse("""
                {
                  "effectiveSelection": { "providerId": "glm", "modelId": "glm-5" },
                  "available": [
                    {
                      "providerId": "glm",
                      "providerName": "GLM",
                      "enabled": true,
                      "executable": true,
                      "models": [{ "modelId": "glm-5", "displayName": "GLM-5", "enabled": true, "selectable": true }]
                    }
                  ]
                }
                """);
        }

        public string ClientId => "fake-p5";
        public string ConnectionId => "conn-p5";
        public string WorkspacePath { get; }
        public int? ProcessId => 12345;
        public bool IsAlive => true;
        public JsonNode? ModelSettings { get; }

        public event Action<AgentNotification>? NotificationReceived { add { } remove { } }
        public event Action<AgentServerRequest>? ServerRequestReceived { add { } remove { } }
        public event Action<int?, string>? Exited { add { } remove { } }

        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            if (method == "workspace/generateText")
                return Task.FromResult<JsonNode?>(new JsonObject { ["text"] = _getText() });
            return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        }

        public Task<JsonNode?> SendCommandAsync(JsonObject envelope, TimeSpan? timeout = null, CancellationToken ct = default) =>
            Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });

        public Task<JsonNode?> SubscribeAsync(string topic, JsonObject? extra = null, CancellationToken ct = default) =>
            Task.FromResult<JsonNode?>(new JsonObject { ["subscriptionId"] = "sub-1" });

        public Task UnsubscribeAsync(string topic, string subscriptionId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ShutdownAsync(TimeSpan grace, CancellationToken ct = default) => Task.CompletedTask;
        public double? SampleRssMb() => 12.0;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapePattern();
}
