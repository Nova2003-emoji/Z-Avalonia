using ZCode.Domain.Models;
using ZCode.ViewModels.Session;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// Batch 4 §3: <see cref="TranscriptCardsViewModel.Sync"/> runs on every 33ms streaming tick over the
/// 300-row resident window. An unchanged row must hit the parse cache with zero allocations and keep
/// the same card instances; only a genuine row change may rebuild.
/// </summary>
public sealed class TranscriptCardsCacheReuseTests
{
    private static TranscriptMessage Row(string partId, TranscriptRole role, string text,
        string? turnId = null, string? toolName = null) =>
        new(partId, role, text, DateTimeOffset.UnixEpoch, toolName, false, turnId);

    [Fact]
    public void Unchanged_rows_keep_card_instances_across_repeated_syncs()
    {
        var cards = new TranscriptCardsViewModel();
        TranscriptMessage[] rows =
        [
            Row("u1", TranscriptRole.User, "hello", turnId: "t1"),
            Row("a1", TranscriptRole.Assistant, "answer body", turnId: "t1"),
            Row("x1", TranscriptRole.Tool, "$ ls\nsrc/\nlib/", turnId: "t1", toolName: "Shell"),
        ];

        cards.Sync(rows, windowStart: 10);
        var first = cards.Cards.ToArray();
        var firstKeys = first.Select(card => card.Key).ToArray();
        var textBefore = first.Select(card => card.Text).ToArray();

        Assert.Equal(3, cards.CardCount);

        for (var i = 0; i < 50; i++)
        {
            cards.Sync(rows, windowStart: 10);
            Assert.Same(first[0], cards.Cards[0]);
            Assert.Same(first[1], cards.Cards[1]);
            Assert.Same(first[2], cards.Cards[2]);
            Assert.Equal(firstKeys, cards.Cards.Select(card => card.Key));
            Assert.Equal(textBefore, cards.Cards.Select(card => card.Text));
        }

        // Same cards are reused even when the Sync produces the same drafts a second time.
        cards.Sync(rows, windowStart: 10);
        Assert.Equal(firstKeys, cards.Cards.Select(card => card.Key));
    }

    [Fact]
    public void RowId_change_rebinds_the_card_target_without_reparsing_the_text()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync([Row("a1", TranscriptRole.Assistant, "body", turnId: "t1")], windowStart: 0);
        var card = cards.Cards[0];
        Assert.Equal(0, card.RowId);

        cards.Sync([Row("a1", TranscriptRole.Assistant, "body", turnId: "t1")], windowStart: 200);
        Assert.Same(card, cards.Cards[0]);
        Assert.Equal(200, card.RowId);

        // The rebound draft is cached too: the next flush over the same window is a plain hit.
        cards.Sync([Row("a1", TranscriptRole.Assistant, "body", turnId: "t1")], windowStart: 200);
        Assert.Same(card, cards.Cards[0]);
        Assert.Equal(200, cards.Cards[0].RowId);
    }

    [Fact]
    public void TurnId_change_updates_the_rebound_assistant_card()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync([Row("a1", TranscriptRole.Assistant, "body", turnId: "t1")], windowStart: 0);
        var card = cards.Cards[0];
        Assert.Equal("t1", card.TurnId);

        cards.Sync([Row("a1", TranscriptRole.Assistant, "body", turnId: "t2")], windowStart: 0);
        Assert.Same(card, cards.Cards[0]);
        Assert.Equal("t2", card.TurnId);
        Assert.Equal("body", card.Text);
    }

    [Fact]
    public void Streaming_toggle_updates_the_card_in_place()
    {
        var cards = new TranscriptCardsViewModel();

        var streaming = new TranscriptMessage("a1", TranscriptRole.Assistant, "partial", DateTimeOffset.UnixEpoch,
            null, true, "t1");
        cards.Sync([streaming], windowStart: 0);
        var card = cards.Cards[0];
        Assert.True(card.IsStreaming);
        Assert.False(card.ShowFooter);

        cards.Sync([streaming with { IsStreaming = false }], windowStart: 0);
        Assert.Same(card, cards.Cards[0]);
        Assert.False(card.IsStreaming);
        Assert.True(card.ShowFooter);
    }

    [Fact]
    public void Growing_text_reparses_and_updates_the_same_card()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync([Row("a1", TranscriptRole.Assistant, "first", turnId: "t1")], windowStart: 0);
        var card = cards.Cards[0];

        cards.Sync([Row("a1", TranscriptRole.Assistant, "first and more", turnId: "t1")], windowStart: 0);
        Assert.Same(card, cards.Cards[0]);
        Assert.Equal("first and more", card.Text);
        Assert.Equal("first and more", card.Markdown);

        // ...and the updated row is then a stable cache hit.
        cards.Sync([Row("a1", TranscriptRole.Assistant, "first and more", turnId: "t1")], windowStart: 0);
        Assert.Same(card, cards.Cards[0]);
    }

    [Fact]
    public void Read_only_runs_still_aggregate_across_repeated_syncs()
    {
        var cards = new TranscriptCardsViewModel();
        TranscriptMessage[] rows =
        [
            Row("r1", TranscriptRole.Tool, "src/a.cs\nsrc/b.cs", turnId: "t1", toolName: "Read"),
            Row("r2", TranscriptRole.Tool, "src/c.cs", turnId: "t1", toolName: "Read"),
            Row("g1", TranscriptRole.Tool, "needle", turnId: "t1", toolName: "Grep"),
        ];

        for (var i = 0; i < 5; i++)
        {
            cards.Sync(rows, windowStart: 0);
            Assert.Single(cards.Cards);
            var group = cards.Cards[0];
            Assert.True(group.IsToolGroup);
            Assert.Equal(3, group.GroupRows.Count);
            Assert.Contains("次搜索", group.Summary, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Dropping_out_of_window_rows_prunes_cards_and_caches()
    {
        var cards = new TranscriptCardsViewModel();
        cards.Sync(
        [
            Row("a1", TranscriptRole.Assistant, "one", turnId: "t1"),
            Row("a2", TranscriptRole.Assistant, "two", turnId: "t1"),
        ], windowStart: 0);
        Assert.Equal(2, cards.CardCount);
        var kept = cards.Cards[1];

        cards.Sync([Row("a2", TranscriptRole.Assistant, "two", turnId: "t1")], windowStart: 1);
        Assert.Single(cards.Cards);
        Assert.Same(kept, cards.Cards[0]);

        // A cleared timeline starts from scratch (scratch buffers must not leak card references).
        cards.Clear();
        Assert.Equal(0, cards.CardCount);
        cards.Sync([Row("a2", TranscriptRole.Assistant, "two", turnId: "t1")], windowStart: 1);
        Assert.Single(cards.Cards);
        Assert.Equal("two", cards.Cards[0].Text);
    }
}
