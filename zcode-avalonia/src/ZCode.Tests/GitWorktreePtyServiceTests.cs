using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Tests.Support;
using Xunit;

namespace ZCode.Tests;

/// <summary>Request/response contract tests for the M4 services (git/worktree/pty).</summary>
public sealed class GitWorktreePtyServiceTests
{
    private sealed class Harness : IAsyncDisposable
    {
        public required TestTransport Transport { get; init; }
        public required RpcClient Rpc { get; init; }

        public static async Task<Harness> CreateAsync(Func<string, string, string?> responder)
        {
            var transport = new TestTransport();
            transport.Responder = frame =>
            {
                var request = JsonSerializer.Deserialize(frame, ZCodeJson.Info<RpcRequestEnvelope>())!;
                return responder(request.Method, frame);
            };
            var rpc = new RpcClient(transport);
            await rpc.StartAsync();
            return new Harness { Transport = transport, Rpc = rpc };
        }

        public string[] Methods()
        {
            return Transport.SentFrames
                .Select(frame => JsonSerializer.Deserialize(frame, ZCodeJson.Info<RpcRequestEnvelope>())!.Method)
                .ToArray();
        }

        public JsonElement Params(int index) =>
            JsonSerializer.Deserialize(Transport.SentFrames[index], ZCodeJson.Info<RpcRequestEnvelope>())!.Params!.Value;

        public ValueTask DisposeAsync() => Rpc.DisposeAsync();
    }

    private const string StatusJson = """
        {
          "status": {
            "workspacePath": "/ws",
            "repoRoot": "/ws",
            "branchName": "feat/avalonia-hostd",
            "trackingBranchName": "origin/feat/avalonia-hostd",
            "headRefType": "branch",
            "ahead": 2,
            "behind": 0,
            "isDirty": true,
            "isGitAvailable": true,
            "isRepository": true
          },
          "changes": [
            {
              "path": "/ws/src/App.cs",
              "repoRelativePath": "src/App.cs",
              "section": "unstaged",
              "kind": "modified",
              "x": " ",
              "y": "M",
              "added": 3,
              "removed": 1,
              "isStaged": false,
              "isUntracked": false,
              "isConflicted": false
            }
          ],
          "revision": 7
        }
        """;

    [Fact]
    public async Task Git_status_maps_the_typed_payload_and_sends_the_workspace()
    {
        await using var harness = await Harness.CreateAsync((method, frame) =>
            method == DomainProtocol.Methods.GitStatus ? TestTransport.Respond(frame, StatusJson) : null);

        var git = new RpcGitService(harness.Rpc);
        var status = await git.GetStatusAsync("/ws");

        Assert.True(status.IsRepository);
        Assert.Equal("feat/avalonia-hostd", status.BranchName);
        Assert.Equal(2, status.Ahead);
        Assert.Single(status.Changes);
        Assert.Equal("src/App.cs", status.Changes[0].RepoRelativePath);
        Assert.Equal(7, status.Revision);
        Assert.Equal("git.status", harness.Methods()[0]);
        Assert.Equal("/ws", harness.Params(0).GetProperty("workspacePath").GetString());
    }

    [Fact]
    public async Task Git_diff_stage_unstage_discard_and_commit_use_the_contract_methods()
    {
        await using var harness = await Harness.CreateAsync((method, frame) => method switch
        {
            DomainProtocol.Methods.GitDiff => TestTransport.Respond(frame,
                """{"path":"src/App.cs","availability":"patch","patch":"@@ +mock","truncated":false}"""),
            DomainProtocol.Methods.GitCommit => TestTransport.Respond(frame,
                """{"commitHash":"0123456789abcdef0123456789abcdef01234567","status":{"workspacePath":"/ws","repoRoot":"/ws","headRefType":"branch","isRepository":true,"isGitAvailable":true},"message":"feat: x"}"""),
            DomainProtocol.Methods.GitStage or DomainProtocol.Methods.GitUnstage or DomainProtocol.Methods.GitDiscard =>
                TestTransport.Respond(frame, """{"ok":true,"revision":2}"""),
            _ => null,
        });

        var git = new RpcGitService(harness.Rpc);
        var diff = await git.GetDiffAsync("src/App.cs", staged: true, workspacePath: "/ws");
        Assert.True(diff.HasPatch);
        Assert.Contains("+mock", diff.Patch);

        await git.StageAsync(["src/App.cs"], "/ws");
        await git.UnstageAsync(["src/App.cs"], "/ws");
        await git.DiscardAsync(["src/App.cs"], staged: false, workspacePath: "/ws");
        var receipt = await git.CommitAsync("feat: x", ["src/App.cs"], workspacePath: "/ws");

        Assert.Equal("feat: x", receipt.Message);
        Assert.Equal(40, receipt.CommitHash.Length);
        Assert.True(receipt.Status.IsRepository);

        var methods = harness.Methods();
        Assert.Equal(
        [
            "git.diff", "git.stage", "git.unstage", "git.discard", "git.commit",
        ], methods);

        var diffParams = harness.Params(0);
        Assert.True(diffParams.GetProperty("staged").GetBoolean());
        Assert.Equal("src/App.cs", diffParams.GetProperty("path").GetString());

        var stageParams = harness.Params(1);
        Assert.Equal("src/App.cs", stageParams.GetProperty("paths")[0].GetString());
    }

    [Fact]
    public async Task Generate_commit_message_sends_locale_and_returns_the_message()
    {
        await using var harness = await Harness.CreateAsync((method, frame) =>
            method == DomainProtocol.Methods.GitGenerateCommitMessage
                ? TestTransport.Respond(frame,
                    """{"message":"feat(git): 生成提交信息","providerId":"p","model":"m"}""")
                : null);

        var git = new RpcGitService(harness.Rpc);
        var message = await git.GenerateCommitMessageAsync("/ws", "zh-CN");
        Assert.Contains("生成提交信息", message);
        Assert.Equal("zh-CN", harness.Params(0).GetProperty("locale").GetString());
    }

    [Fact]
    public async Task Worktree_list_create_and_remove_parse_the_managed_shapes()
    {
        await using var harness = await Harness.CreateAsync((method, frame) => method switch
        {
            DomainProtocol.Methods.WorktreeList => TestTransport.Respond(frame,
                """{"sourceRoot":"/ws","worktrees":[{"path":"/wt/a","bucket":"b1","sourceRoot":"/ws","head":"abc","state":"ok","dirty":false}]}"""),
            DomainProtocol.Methods.WorktreeCreate => TestTransport.Respond(frame,
                """{"ok":true,"worktree":{"path":"/wt/b","bucket":"b2","sourceRoot":"/ws","state":"ok"},"cwd":"/wt/b"}"""),
            DomainProtocol.Methods.WorktreeRemove => TestTransport.Respond(frame,
                """{"ok":false,"error":{"code":"worktree-in-use","detail":"terminal"}}"""),
            _ => null,
        });

        var worktrees = new RpcWorktreeService(harness.Rpc);
        var listed = await worktrees.ListAsync("/ws");
        Assert.Single(listed);
        Assert.Equal("/wt/a", listed[0].Path);
        Assert.False(listed[0].Dirty ?? true);

        var created = await worktrees.CreateAsync("/ws", "HEAD");
        Assert.True(created.Ok);
        Assert.Equal("/wt/b", created.Cwd);

        var removed = await worktrees.RemoveAsync("/wt/a");
        Assert.False(removed.Ok);
        Assert.Equal("worktree-in-use", removed.ErrorCode);
    }

    [Fact]
    public async Task Pty_open_write_resize_close_use_pty_methods_and_events_round_trip()
    {
        await using var harness = await Harness.CreateAsync((method, frame) => method switch
        {
            DomainProtocol.Methods.PtyOpen => TestTransport.Respond(frame,
                """{"ptyId":"0","shell":"bash","cols":90,"rows":20,"cwd":"/ws"}"""),
            DomainProtocol.Methods.PtyWrite => TestTransport.Respond(frame, """{"ok":true,"bytes":5}"""),
            DomainProtocol.Methods.PtyResize => TestTransport.Respond(frame, """{"ok":true,"cols":90,"rows":20}"""),
            DomainProtocol.Methods.PtyClose => TestTransport.Respond(frame, """{"ok":true,"closed":true}"""),
            _ => null,
        });

        var pty = new RpcPtyService(harness.Rpc);
        var outputs = new List<Domain.Models.PtyOutput>();
        var exits = new List<Domain.Models.PtyExit>();
        pty.DataReceived += output => outputs.Add(output);
        pty.Exited += exit => exits.Add(exit);

        var session = await pty.OpenAsync("/ws", 90, 20);
        Assert.Equal("0", session.PtyId);
        Assert.Equal("bash", session.Shell);

        await pty.WriteAsync(session.PtyId, "ls\n");
        await pty.ResizeAsync(session.PtyId, 90, 20);
        await pty.CloseAsync(session.PtyId);

        harness.Transport.Push(
            """{"jsonrpc":"2.0","method":"evt.pty.data","params":{"v":1,"epoch":"h","seq":9,"chunkSeq":3,"ptyId":"0","data":"hello\r\n"}}""");
        harness.Transport.Push(
            """{"jsonrpc":"2.0","method":"evt.pty.exit","params":{"v":1,"epoch":"h","seq":10,"ptyId":"0","code":0}}""");

        await WaitUntil(() => outputs.Count > 0 && exits.Count > 0, TimeSpan.FromSeconds(3));
        Assert.Equal("hello\r\n", outputs[0].Data);
        Assert.Equal(3, outputs[0].Seq);
        Assert.Equal(0, exits[0].Code);

        Assert.Equal(
        [
            "pty.open", "pty.write", "pty.resize", "pty.close",
        ], harness.Methods());

        var writeParams = harness.Params(1);
        Assert.Equal("0", writeParams.GetProperty("ptyId").GetString());
        Assert.Equal("ls\n", writeParams.GetProperty("data").GetString());

        pty.Dispose();
    }

    [Fact]
    public async Task Pty_close_tolerates_an_already_gone_terminal()
    {
        await using var harness = await Harness.CreateAsync((method, frame) =>
            method == DomainProtocol.Methods.PtyClose
                ? TestTransport.RespondError(frame, -32060, "terminal not found: 0", "pty.not-found")
                : null);

        var pty = new RpcPtyService(harness.Rpc);
        await pty.CloseAsync("0"); // no throw: closing is idempotent
        pty.Dispose();
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20);
        }

        throw new TimeoutException("condition not met in " + timeout);
    }
}
