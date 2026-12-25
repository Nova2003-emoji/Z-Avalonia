using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Session;
using Xunit;

namespace ZCode.Tests;

public sealed class M85StreamingLifecycleTests
{
    [Fact]
    public async Task Real_zcode_8_chunk_stream_updates_incrementally_without_duplication_and_clears_streaming()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 0,
            PromptPermissionOnFirstSend = false,
        });

        var session = await stack.Sessions.CreateAsync("proj-zcode");
        var vm = new SessionViewModel(stack.Sessions, autoFlush: true, coalesceMs: 16);
        await vm.LoadAsync(session);

        // 1. Real zcode.cjs starts streaming with an empty assistantText row.
        var startRow = DtoMapping.ToRow(session.SessionId, new SessionRowDto
        {
            RowId = 3,
            Kind = "assistantText",
            EntityId = "asst-row-3",
            TurnId = "turn-1",
            State = "streaming",
            Text = string.Empty,
        });
        Assert.NotNull(startRow);
        vm.ApplyRow(startRow!);
        Assert.True(vm.IsStreaming);

        // 2. Replay 8 SSE chunks. First token must flush immediately!
        string[] chunks = ["你好", "，", "我是", " ZCode", "。", "流式", "输出", "正常！"];
        var seenLengths = new List<int>();
        var fullText = string.Empty;

        for (var i = 0; i < chunks.Length; i++)
        {
            fullText += chunks[i];
            vm.ApplyDelta(new TranscriptDelta(
                session.SessionId,
                "asst-row-3",
                TranscriptDeltaKind.PartDelta,
                chunks[i],
                null,
                TranscriptRole.Assistant,
                IsFinal: false));

            if (i == 0)
            {
                // First token must be visible immediately (0ms delay, no waiting for timer).
                var firstCard = vm.Cards.Cards.LastOrDefault(c => c.PartId == "asst-row-3");
                Assert.NotNull(firstCard);
                Assert.Equal(chunks[0], firstCard!.Markdown);
                Assert.True(firstCard.IsStreaming);
            }

            vm.FlushPending();
            var card = vm.Cards.Cards.LastOrDefault(c => c.PartId == "asst-row-3");
            Assert.NotNull(card);
            seenLengths.Add(card!.Markdown.Length);
        }

        // Each flushed chunk must strictly grow the rendered Markdown before TurnEnd.
        for (var i = 1; i < seenLengths.Count; i++)
        {
            Assert.True(seenLengths[i] > seenLengths[i - 1],
                $"chunk {i} did not grow markdown: {seenLengths[i - 1]} -> {seenLengths[i]}");
        }

        // 3. Buffer one stale duplicate tail delta right before authoritative final upsert.
        vm.ApplyDelta(new TranscriptDelta(
            session.SessionId,
            "asst-row-3",
            TranscriptDeltaKind.PartDelta,
            "STALE_TAIL",
            null,
            TranscriptRole.Assistant,
            IsFinal: false));

        // 4. Terminal frame: row.upserted(complete) + TurnEnd.
        var finalRow = DtoMapping.ToRow(session.SessionId, new SessionRowDto
        {
            RowId = 3,
            Kind = "assistantText",
            EntityId = "asst-row-3",
            TurnId = "turn-1",
            State = "complete",
            Text = fullText,
        });
        Assert.NotNull(finalRow);
        vm.ApplyRow(finalRow!);
        vm.ApplyDelta(new TranscriptDelta(
            session.SessionId,
            string.Empty,
            TranscriptDeltaKind.TurnEnd,
            null,
            null,
            TranscriptRole.Assistant,
            IsFinal: true));

        // Zero tail duplication, streaming cleared on BOTH session and every card.
        var finalCard = Assert.Single(vm.Cards.Cards, c => c.PartId == "asst-row-3");
        Assert.Equal(fullText, finalCard.Markdown);
        Assert.DoesNotContain("STALE_TAIL", finalCard.Markdown);
        Assert.False(vm.IsStreaming);
        Assert.All(vm.Cards.Cards, c => Assert.False(c.IsStreaming));
    }

    [Fact]
    public void SessionFrameParams_allows_null_fromSeq_and_toSeq()
    {
        const string json = """
        {
          "topic": "conversation/sess-1",
          "fromSeq": null,
          "toSeq": null,
          "payload": {
            "kind": "deltas",
            "deltas": [
              { "op": "row.delta", "rowId": 3, "path": "summaryText", "append": "thinking..." }
            ]
          }
        }
        """;

        var frame = JsonSerializer.Deserialize(json, ZCodeJson.Info<SessionFrameParams>());
        Assert.NotNull(frame);
        Assert.Null(frame!.FromSeq);
        Assert.Null(frame.ToSeq);
        Assert.Single(frame.Payload.Deltas!);
        Assert.Equal("summaryText", frame.Payload.Deltas![0].Path);
    }

    [Fact]
    public void SessionControlDto_parses_canStop_and_sessionEnded()
    {
        const string json = """
        {
          "canStop": false,
          "stopState": "idle",
          "sessionEnded": true
        }
        """;

        var control = JsonSerializer.Deserialize(json, ZCodeJson.Info<SessionControlDto>());
        Assert.NotNull(control);
        Assert.Null(control!.Phase);
        Assert.False(control.CanStop);
        Assert.Equal("idle", control.StopState);
        Assert.True(control.SessionEnded);
    }

    [Fact]
    public async Task Late_non_final_row_after_turn_end_does_not_re_enable_streaming()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 0,
            PromptPermissionOnFirstSend = false,
        });

        var session = await stack.Sessions.CreateAsync("proj-zcode");
        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        await vm.LoadAsync(session);

        vm.ApplyDelta(new TranscriptDelta(
            session.SessionId, string.Empty, TranscriptDeltaKind.TurnStart,
            null, null, TranscriptRole.Assistant, IsFinal: false));
        vm.ApplyDelta(new TranscriptDelta(
            session.SessionId, string.Empty, TranscriptDeltaKind.TurnEnd,
            null, null, TranscriptRole.Assistant, IsFinal: true));
        Assert.False(vm.IsStreaming);

        // Late non-final row arriving after TurnEnd must not re-enable IsStreaming.
        var lateRow = DtoMapping.ToRow(session.SessionId, new SessionRowDto
        {
            RowId = 3,
            Kind = "assistantText",
            EntityId = "asst-late",
            State = "streaming",
            Text = "final answer",
        });
        Assert.NotNull(lateRow);
        vm.ApplyRow(lateRow!);

        Assert.False(vm.IsStreaming);
        Assert.All(vm.Cards.Cards, c => Assert.False(c.IsStreaming));
    }

    [Fact]
    public async Task FinishStreaming_clears_stuck_card_even_when_text_is_unchanged()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 0,
            PromptPermissionOnFirstSend = false,
        });

        var session = await stack.Sessions.CreateAsync("proj-zcode");
        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        await vm.LoadAsync(session);

        vm.ApplyRow(DtoMapping.ToRow(session.SessionId, new SessionRowDto
        {
            RowId = 5,
            Kind = "assistantText",
            EntityId = "asst-5",
            State = "streaming",
            Text = "done text",
        })!);

        Assert.True(vm.IsStreaming);
        Assert.True(Assert.Single(vm.Cards.Cards).IsStreaming);

        // Text does not change when FinishStreaming() runs (exact stale-cache regression!).
        vm.FinishStreaming();

        Assert.False(vm.IsStreaming);
        var card = Assert.Single(vm.Cards.Cards);
        Assert.False(card.IsStreaming);
        Assert.True(card.ShowFooter);
    }

    [Fact]
    public async Task Reasoning_and_assistantText_sharing_entityId_render_as_two_separate_cards()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 0,
            PromptPermissionOnFirstSend = false,
        });

        var session = await stack.Sessions.CreateAsync("proj-zcode");
        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        await vm.LoadAsync(session);

        var reasoningStart = DtoMapping.ToRow(session.SessionId, new SessionRowDto
        {
            RowId = 3,
            Kind = "reasoning",
            EntityId = "msg_1",
            State = "streaming",
            Text = string.Empty,
        });
        Assert.NotNull(reasoningStart);
        vm.ApplyRow(reasoningStart!);
        vm.ApplyDelta(new TranscriptDelta(
            session.SessionId, reasoningStart!.PartId, TranscriptDeltaKind.PartDelta,
            "Thinking...", null, TranscriptRole.Assistant, IsFinal: false));
        vm.FlushPending();

        var reasoningDone = DtoMapping.ToRow(session.SessionId, new SessionRowDto
        {
            RowId = 3,
            Kind = "reasoning",
            EntityId = "msg_1",
            State = "complete",
            Text = "Thinking...",
        });
        Assert.NotNull(reasoningDone);
        vm.ApplyRow(reasoningDone!);

        var answerStart = DtoMapping.ToRow(session.SessionId, new SessionRowDto
        {
            RowId = 4,
            Kind = "assistantText",
            EntityId = "msg_1",
            State = "streaming",
            Text = string.Empty,
        });
        Assert.NotNull(answerStart);
        Assert.NotEqual(reasoningStart.PartId, answerStart!.PartId);
        vm.ApplyRow(answerStart);
        vm.ApplyDelta(new TranscriptDelta(
            session.SessionId, answerStart.PartId, TranscriptDeltaKind.PartDelta,
            "你好！", null, TranscriptRole.Assistant, IsFinal: false));
        vm.ApplyDelta(new TranscriptDelta(
            session.SessionId, answerStart.PartId, TranscriptDeltaKind.PartDelta,
            "有什么可以帮你的吗？", null, TranscriptRole.Assistant, IsFinal: false));
        vm.FlushPending();

        var answerDone = DtoMapping.ToRow(session.SessionId, new SessionRowDto
        {
            RowId = 4,
            Kind = "assistantText",
            EntityId = "msg_1",
            State = "complete",
            Text = "你好！有什么可以帮你的吗？",
        });
        Assert.NotNull(answerDone);
        vm.ApplyRow(answerDone!);
        vm.FlushPending();

        Assert.Equal(2, vm.Cards.Cards.Count);
        var reasoningCard = vm.Cards.Cards[0];
        var answerCard = vm.Cards.Cards[1];
        Assert.Equal(TranscriptCardKind.Thinking, reasoningCard.Kind);
        Assert.Equal("Thinking...", reasoningCard.Text);
        Assert.False(reasoningCard.IsStreaming);
        Assert.Equal(TranscriptCardKind.Assistant, answerCard.Kind);
        Assert.Equal("你好！有什么可以帮你的吗？", answerCard.Markdown);
        Assert.False(answerCard.IsStreaming);
    }
}
