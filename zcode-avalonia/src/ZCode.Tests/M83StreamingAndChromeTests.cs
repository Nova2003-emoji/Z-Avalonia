using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Session;
using Xunit;

namespace ZCode.Tests;

public sealed class M83StreamingAndChromeTests
{
    [Fact]
    public async Task Empty_streaming_assistant_row_followed_by_delta_renders_in_cards()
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

        // Real zcode.cjs starts streaming with an empty assistantText row.
        var emptyStreamingRow = new SessionRowDto
        {
            RowId = 42,
            Kind = "assistantText",
            EntityId = "asst-stream-42",
            State = "streaming",
            Text = string.Empty,
        };

        var adapted = DtoMapping.ToRow(session.SessionId, emptyStreamingRow);
        Assert.NotNull(adapted);
        Assert.False(adapted!.IsFinal);
        Assert.Equal("asst-stream-42", adapted.PartId);

        vm.ApplyRow(adapted);
        Assert.True(vm.IsStreaming);

        vm.ApplyDelta(new TranscriptDelta(
            session.SessionId,
            adapted.PartId,
            TranscriptDeltaKind.PartDelta,
            "你好！",
            null,
            TranscriptRole.Assistant,
            IsFinal: false));
        vm.FlushPending();

        Assert.Equal(0, vm.DroppedLiveDeltas);
        var card = vm.Cards.Cards.FirstOrDefault(c => c.PartId == "asst-stream-42");
        Assert.NotNull(card);
        Assert.Contains("你好！", card!.Text);
    }

    [Fact]
    public async Task Delta_without_prior_row_appended_auto_creates_assistant_card()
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
            session.SessionId,
            "row-orphan-99",
            TranscriptDeltaKind.PartDelta,
            "orphan delta text",
            null,
            TranscriptRole.Assistant,
            IsFinal: false));
        vm.FlushPending();

        Assert.Equal(0, vm.DroppedLiveDeltas);
        var card = vm.Cards.Cards.FirstOrDefault(c => c.PartId == "row-orphan-99");
        Assert.NotNull(card);
        Assert.Contains("orphan delta text", card!.Text);
    }

    [Fact]
    public async Task Turn_end_delta_clears_is_streaming()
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
            session.SessionId,
            string.Empty,
            TranscriptDeltaKind.TurnStart,
            null,
            null,
            TranscriptRole.Assistant,
            IsFinal: false));
        Assert.True(vm.IsStreaming);

        vm.ApplyDelta(new TranscriptDelta(
            session.SessionId,
            string.Empty,
            TranscriptDeltaKind.TurnEnd,
            null,
            null,
            TranscriptRole.Assistant,
            IsFinal: true));
        Assert.False(vm.IsStreaming);
    }

    [Fact]
    public void DtoMapping_keeps_error_rows_visible()
    {
        var row = new SessionRowDto
        {
            RowId = 7,
            Kind = "assistantError",
            EntityId = "err-7",
            Status = "error",
            SummaryText = "401 Unauthorized: invalid API key",
        };

        var adapted = DtoMapping.ToRow("sess-1", row);
        Assert.NotNull(adapted);
        Assert.Equal("error", adapted!.Kind);
        Assert.Equal(TranscriptRole.System, adapted.Role);
        Assert.Contains("401 Unauthorized", adapted.Text);
    }

    [Fact]
    public void Native_titlebar_and_dpi_chrome_markup_invariants_hold()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var mainWindow = File.ReadAllText(Path.Combine(root, "ZCode.App", "Views", "MainWindow.axaml"));
        var settingsView = File.ReadAllText(Path.Combine(root, "ZCode.App", "Views", "Shell", "SettingsView.axaml"));
        var rightDrawer = File.ReadAllText(Path.Combine(root, "ZCode.App", "Views", "Shell", "RightDrawerView.axaml"));
        var transcript = File.ReadAllText(Path.Combine(root, "ZCode.App", "Views", "Shell", "TranscriptView.axaml"));
        var composer = File.ReadAllText(Path.Combine(root, "ZCode.App", "Views", "Shell", "ComposerView.axaml"));

        Assert.DoesNotContain("ExtendClientAreaToDecorationsHint=\"True\"", mainWindow);
        Assert.DoesNotContain("ExtendClientAreaToDecorationsHint=\"True\"", settingsView);
        Assert.Contains("<Setter Property=\"MinHeight\" Value=\"0\"/>", rightDrawer);
        Assert.Contains("HasLastError", transcript);
        Assert.Contains("DismissErrorCommand", transcript);
        Assert.Contains("ClipToBounds=\"True\"", composer);
    }
}
