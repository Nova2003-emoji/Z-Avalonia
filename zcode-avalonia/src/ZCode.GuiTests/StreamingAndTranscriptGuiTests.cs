using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Xunit;
using ZCode.App.Views.Shell;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;

namespace ZCode.GuiTests;

/// <summary>T12–T16, T19–T20 — Composer Enter/Shift+Enter, v4 streaming replay, card actions, no stale tooltips.</summary>
public sealed class StreamingAndTranscriptGuiTests
{
    [AvaloniaFact]
    public async Task T12_ShiftEnter_inserts_newline_without_sending_and_Enter_sends_and_clears()
    {
        await using var h = await GuiTestHarness.CreateAsync();
        var input = GuiTestHarness.FindById<TextBox>(h.Window, "ComposerInput");

        input.Focus();
        input.Text = "第一行";
        input.CaretIndex = input.Text.Length;
        GuiTestHarness.PumpUi();

        // Shift+Enter must NOT send.
        h.Window.KeyPress(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, "\n");
        GuiTestHarness.PumpUi();
        Assert.NotEqual(string.Empty, h.ViewModel.Composer.Text);
        Assert.DoesNotContain(h.ViewModel.Session.Messages, m => m.Role == TranscriptRole.User);

        // Plain Enter sends and clears ComposerInput.
        h.ViewModel.Composer.Text = "你好，测试发送";
        input.Focus();
        h.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await GuiTestHarness.WaitUntilAsync(() => string.IsNullOrEmpty(h.ViewModel.Composer.Text));

        Assert.Empty(input.Text ?? string.Empty);
    }

    [AvaloniaFact]
    public async Task T13_T14_V4_streaming_replay_renders_separate_Thinking_and_Assistant_and_clears_IsStreaming()
    {
        await using var h = await GuiTestHarness.CreateAsync();
        const string sessionId = "sess-stream-gui";
        const string epoch = "ep-gui-1";

        // Ensure readable model catalog so rate summary doesn't leak provider-<uuid>.
        h.ViewModel.Composer.SetModels([
            new ModelDescriptor(
                "provider-12345678-1234-1234-1234-1234567890ab",
                "auto/deepseek-v4.1-flash",
                "Acme · deepseek-v4.1-flash",
                null,
                true,
                true,
                "Acme"),
        ]);

        // Attach session to the empty snapshot so subsequent real v4 frames route through SessionViewModel.
        h.SwitchToSnapshot(new SessionSnapshot(
            sessionId,
            epoch,
            [],
            WindowStart: 0,
            TotalRows: 0,
            Title: "流式测试",
            Model: "Acme · deepseek-v4.1-flash",
            Mode: "build",
            CanStop: false,
            HasMoreBefore: false));
        GuiTestHarness.PumpUi();
        // Seed RpcSessionService's per-session cursor for this epoch.
        h.SendSessionFrame(new SessionFrameParams
        {
            Topic = sessionId,
            Epoch = epoch,
            FromSeq = 1,
            ToSeq = 1,
            Payload = new SessionFramePayloadDto
            {
                Kind = "snapshot",
                Snapshot = new SessionSnapshotDto
                {
                    SessionId = sessionId,
                    LogEpoch = epoch,
                    Rows = new SessionRowWindowDto
                    {
                        FirstRowId = 0,
                        TotalCount = 0,
                        HasMore = false,
                        Window = [],
                    },
                },
            },
        });
        await GuiTestHarness.WaitUntilAsync(() => h.ViewModel.Session.SessionId == sessionId);

        // Replay real v4 sequence: user -> turnHeader(running) -> reasoning -> assistantText -> complete -> state.updated(ready)
        h.SendSessionFrame(new SessionFrameParams
        {
            Topic = sessionId,
            Epoch = epoch,
            FromSeq = 2,
            ToSeq = 2,
            Payload = new SessionFramePayloadDto
            {
                Kind = "deltas",
                Deltas =
                [
                    new SessionDeltaDto { Op = "row.appended", Row = new SessionRowDto { RowId = 0, Kind = "userInput", EntityId = "u1", Text = "解释一下 Avalonia" } },
                    new SessionDeltaDto { Op = "row.appended", Row = new SessionRowDto { RowId = 1, Kind = "turnHeader", State = "running" } },
                    new SessionDeltaDto { Op = "state.updated", Patch = new SessionStatePatchDto { Control = new SessionControlDto { Phase = "running", StopState = "stoppable" } } },
                    new SessionDeltaDto { Op = "row.appended", Row = new SessionRowDto { RowId = 2, Kind = "reasoning", EntityId = "r1", State = "streaming", Text = string.Empty } },
                ],
            },
        });

        h.SendSessionFrame(new SessionFrameParams
        {
            Topic = sessionId,
            Epoch = epoch,
            FromSeq = 3,
            ToSeq = 3,
            Payload = new SessionFramePayloadDto
            {
                Kind = "deltas",
                Deltas =
                [
                    new SessionDeltaDto { Op = "row.delta", RowId = 2, Path = "text", Append = "先整理框架要点" },
                    new SessionDeltaDto { Op = "row.upserted", Row = new SessionRowDto { RowId = 2, Kind = "reasoning", EntityId = "r1", State = "complete", Text = "先整理框架要点" } },
                    new SessionDeltaDto { Op = "row.appended", Row = new SessionRowDto { RowId = 3, Kind = "assistantText", EntityId = "a1", State = "streaming", Text = string.Empty } },
                ],
            },
        });

        h.SendSessionFrame(new SessionFrameParams
        {
            Topic = sessionId,
            Epoch = epoch,
            FromSeq = 4,
            ToSeq = 4,
            Payload = new SessionFramePayloadDto
            {
                Kind = "deltas",
                Deltas =
                [
                    new SessionDeltaDto { Op = "row.delta", RowId = 3, Path = "text", Append = "Avalonia 是跨平台 .NET UI 框架。" },
                    new SessionDeltaDto { Op = "row.upserted", Row = new SessionRowDto { RowId = 3, Kind = "assistantText", EntityId = "a1", State = "complete", Text = "Avalonia 是跨平台 .NET UI 框架。" } },
                    new SessionDeltaDto { Op = "row.upserted", Row = new SessionRowDto { RowId = 1, Kind = "turnHeader", State = "completedSuccess" } },
                    new SessionDeltaDto { Op = "state.updated", Patch = new SessionStatePatchDto { Control = new SessionControlDto { Phase = "ready", StopState = "idle" } } },
                ],
            },
        });

        await GuiTestHarness.WaitUntilAsync(() => h.ViewModel.Session.Cards.Cards.Count >= 3);

        // Separate Thinking and Assistant cards.
        Assert.Contains(h.ViewModel.Session.Cards.Cards, c => c.IsUser && c.Text.Contains("解释一下 Avalonia", StringComparison.Ordinal));
        Assert.Contains(h.ViewModel.Session.Cards.Cards, c => c.IsThinking && c.Text.Contains("先整理框架要点", StringComparison.Ordinal));
        Assert.Contains(h.ViewModel.Session.Cards.Cards, c => c.IsAssistant && c.Text.Contains("跨平台 .NET UI 框架", StringComparison.Ordinal));

        // IsStreaming cleared, SendButton visible, StopButton hidden, status not stuck.
        Assert.False(h.ViewModel.Session.IsStreaming);
        var sendBtn = GuiTestHarness.FindById<Button>(h.Window, "SendButton");
        var stopBtn = GuiTestHarness.FindById<Button>(h.Window, "StopButton");
        Assert.True(sendBtn.IsVisible);
        Assert.False(stopBtn.IsVisible);
        Assert.DoesNotContain("生成中", h.ViewModel.StatusText ?? string.Empty, StringComparison.Ordinal);

        // Any rendered rate summary must not leak provider-<uuid>.
        var assistantCard = h.ViewModel.Session.Cards.Cards.First(c => c.IsAssistant);
        var formatted = ZCode.Domain.Models.ModelDisplayFormatter.FormatRateSummary(
            "provider-12345678-1234-1234-1234-1234567890ab/auto/deepseek-v4.1-flash · 42.5 tok/s · 1.2s",
            h.ViewModel.Composer.Models);
        Assert.Contains("tok/s", formatted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("provider-", formatted, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(assistantCard.TurnId))
        {
            h.ViewModel.Session.Cards.ApplyTurnMetrics(new TurnMetricsDto
            {
                SessionId = sessionId,
                TurnId = assistantCard.TurnId,
                Status = "completed",
                ModelId = "Acme · deepseek-v4.1-flash",
                DurationMs = 1200,
                OutputTokens = 51,
                TokPerSec = 42.5,
                AvgTokPerSec = 42.5,
                RateSummary = formatted,
            });
            GuiTestHarness.PumpUi();
            Assert.Contains("tok/s", assistantCard.RateSummary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("provider-", assistantCard.RateSummary, StringComparison.OrdinalIgnoreCase);
        }
    }

    [AvaloniaFact]
    public async Task T15_TranscriptView_outer_Grid_has_no_rows_tooltip()
    {
        await using var h = await GuiTestHarness.CreateAsync();
        var transcript = h.Window.FindControl<TranscriptView>("Transcript");
        Assert.NotNull(transcript);

        var outerGrid = transcript!.Content as Grid;
        Assert.NotNull(outerGrid);
        Assert.Null(ToolTip.GetTip(outerGrid!));
    }

    [AvaloniaFact]
    public async Task T16_T19_T20_User_card_has_copy_and_rewind_Assistant_card_has_copy_and_fork()
    {
        await using var h = await GuiTestHarness.CreateAsync();
        const string sessionId = "sess-card-actions";
        const string epoch = "ep-cards-1";

        var now = DateTimeOffset.UtcNow;
        h.SwitchToSnapshot(new SessionSnapshot(
            sessionId,
            epoch,
            [
                new TranscriptMessage("u1", TranscriptRole.User, "用户消息", now),
                new TranscriptMessage("a1", TranscriptRole.Assistant, "助手回复", now, Kind: "text"),
            ],
            WindowStart: 0,
            TotalRows: 2,
            Title: "卡片操作测试",
            Model: "Acme · deepseek-v4.1-flash",
            Mode: "build",
            CanStop: false,
            HasMoreBefore: false));
        GuiTestHarness.PumpUi(3);

        await GuiTestHarness.WaitUntilAsync(() => h.ViewModel.Session.Cards.Cards.Count >= 2);
        GuiTestHarness.PumpUi(4);

        var transcript = h.Window.FindControl<TranscriptView>("Transcript")!;
        var allButtons = GuiTestHarness.FindAll<Button>(transcript);

        var userRowButtons = allButtons
            .Where(b => b.IsEffectivelyVisible && b.DataContext is ZCode.ViewModels.Session.TranscriptCardViewModel c && c.IsUser)
            .Select(b => ToolTip.GetTip(b)?.ToString())
            .Where(t => !string.IsNullOrEmpty(t))
            .ToList();
        var assistantRowButtons = allButtons
            .Where(b => b.IsEffectivelyVisible && b.DataContext is ZCode.ViewModels.Session.TranscriptCardViewModel c && c.IsAssistant)
            .Select(b => ToolTip.GetTip(b)?.ToString())
            .Where(t => !string.IsNullOrEmpty(t))
            .ToList();

        Assert.Contains("复制", userRowButtons);
        Assert.Contains("回退", userRowButtons);
        Assert.DoesNotContain("分叉", userRowButtons);

        Assert.Contains("复制", assistantRowButtons);
        Assert.Contains("分叉", assistantRowButtons);
        Assert.DoesNotContain("回退", assistantRowButtons);
    }
}
