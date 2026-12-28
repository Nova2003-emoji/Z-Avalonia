using System.Reflection;
using System.Text.Json;
using Xunit;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Session;

namespace ZCode.Tests;

public sealed class M88BugFixTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "ZCode.App")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate zcode-avalonia root.");
    }

    [Fact]
    public void SettingsView_removes_raw_provider_id_tooltip()
    {
        var settings = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ZCode.App", "Views", "Shell", "SettingsView.axaml"));
        Assert.DoesNotContain("ToolTip.Tip=\"{Binding ProviderId}\"", settings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SingleTurn_snapshot_sets_HasMoreBefore_false_even_when_WindowStart_gt_0()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 0,
            PromptPermissionOnFirstSend = false,
        });

        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        var now = DateTimeOffset.UtcNow;
        vm.ApplySnapshot(new SessionSnapshot(
            "s-one-turn",
            "epoch-1",
            [
                new TranscriptMessage("msg_u", TranscriptRole.User, "hi", now),
                new TranscriptMessage("msg_a:reasoning:3", TranscriptRole.Assistant, "think", now, Kind: "reasoning"),
                new TranscriptMessage("msg_a", TranscriptRole.Assistant, "hello", now, Kind: "text"),
            ],
            WindowStart: 2,
            TotalRows: 4,
            Title: "One turn",
            Model: "provider/model",
            Mode: "build",
            CanStop: false,
            HasMoreBefore: false));

        Assert.False(vm.HasMoreBefore);
        Assert.Equal(3, vm.Messages.Count);
        Assert.Contains(vm.Messages, m => m.PartId == "msg_a:reasoning:3" && m.Kind == "reasoning");
        Assert.Contains(vm.Messages, m => m.PartId == "msg_a" && m.Kind == "text");
    }

    [Fact]
    public async Task RpcSessionService_isolates_rowParts_by_session_and_computes_HasMoreBefore()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 0,
            PromptPermissionOnFirstSend = false,
        });

        var snapshots = new List<SessionSnapshot>();
        var deltas = new List<TranscriptDelta>();
        stack.Sessions.SnapshotReceived += snapshots.Add;
        stack.Sessions.DeltaReceived += deltas.Add;

        var onFrame = typeof(RpcSessionService).GetMethod("OnFrame", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(onFrame);

        void SendFrame(SessionFrameParams frame)
        {
            var json = ZCodeJson.SerializeToElement(frame);
            onFrame!.Invoke(stack.Sessions, [json]);
        }

        // Session A has rowId=3 -> partId "asst-A" (1-turn window starting at rowId=2, no older rows).
        SendFrame(new SessionFrameParams
        {
            Topic = "sess-A", Epoch = "ep-1",
            FromSeq = 1,
            ToSeq = 1,
            Payload = new SessionFramePayloadDto
            {
                Kind = "snapshot",
                Snapshot = new SessionSnapshotDto
                {
                    SessionId = "sess-A",
                    LogEpoch = "ep-1",
                    Rows = new SessionRowWindowDto
                    {
                        FirstRowId = 2,
                        TotalCount = 2,
                        Window =
                        [
                            new SessionRowDto { RowId = 2, Kind = "userInput", EntityId = "user-A", Text = "A" },
                            new SessionRowDto { RowId = 3, Kind = "assistantText", EntityId = "asst-A", State = "streaming", Text = "hi A" },
                        ],
                    },
                },
            },
        });

        // Session B also has rowId=3 -> partId "asst-B".
        SendFrame(new SessionFrameParams
        {
            Topic = "sess-B", Epoch = "ep-1",
            FromSeq = 1,
            ToSeq = 1,
            Payload = new SessionFramePayloadDto
            {
                Kind = "snapshot",
                Snapshot = new SessionSnapshotDto
                {
                    SessionId = "sess-B",
                    LogEpoch = "ep-1",
                    Rows = new SessionRowWindowDto
                    {
                        FirstRowId = 2,
                        TotalCount = 2,
                        HasMore = false,
                        Window =
                        [
                            new SessionRowDto { RowId = 2, Kind = "userInput", EntityId = "user-B", Text = "B" },
                            new SessionRowDto { RowId = 3, Kind = "assistantText", EntityId = "asst-B", State = "streaming", Text = "hi B" },
                        ],
                    },
                },
            },
        });

        Assert.Equal(2, snapshots.Count);
        Assert.False(snapshots[0].HasMoreBefore);
        Assert.False(snapshots[1].HasMoreBefore);

        // Delta for Session A rowId=3 must route to "asst-A", NOT "asst-B"!
        SendFrame(new SessionFrameParams
        {
            Topic = "sess-A", Epoch = "ep-1",
            FromSeq = 2,
            ToSeq = 2,
            Payload = new SessionFramePayloadDto
            {
                Kind = "deltas",
                Deltas =
                [
                    new SessionDeltaDto { Op = "row.delta", RowId = 3, Path = "text", Append = "!" },
                ],
            },
        });

        var deltaA = Assert.Single(deltas);
        Assert.Equal("sess-A", deltaA.SessionId);
        Assert.Equal("asst-A", deltaA.PartId);
        Assert.Equal("!", deltaA.Delta);
    }
}
