using ZCode.Domain.Models;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Session;
using Xunit;

namespace ZCode.Tests;

public sealed class SessionPaginationTests
{
    [Fact]
    public async Task Initial_load_is_the_tail_page()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false, SeedMessages = 1000 });
        var session = await stack.Sessions.CreateAsync("proj-zcode");

        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        await vm.LoadAsync(session);

        Assert.Equal(1000, vm.TotalRows);
        Assert.Equal(200, vm.ResidentCount);
        Assert.Equal(800, vm.WindowStart);
        Assert.Equal(1000, vm.WindowEnd);
        Assert.True(vm.HasMoreBefore);
        Assert.Equal("rows 800–1000 / 1000", vm.WindowLabel);
    }

    [Fact]
    public async Task Paging_up_never_exceeds_the_resident_cap()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false, SeedMessages = 1000 });
        var session = await stack.Sessions.CreateAsync("proj-zcode");
        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        await vm.LoadAsync(session);

        Assert.True(await vm.LoadOlderAsync());
        Assert.Equal(300, vm.ResidentCount);
        Assert.Equal(600, vm.WindowStart);

        int guard = 0;
        while (vm.HasMoreBefore && guard++ < 20)
        {
            await vm.LoadOlderAsync();
            Assert.True(vm.ResidentCount <= vm.MaxResidentRows,
                $"resident {vm.ResidentCount} exceeded cap {vm.MaxResidentRows}");
            Assert.True(vm.WindowStart >= 0);
        }

        Assert.Equal(0, vm.WindowStart);
        Assert.False(vm.HasMoreBefore);
        Assert.Equal(300, vm.ResidentCount);
        Assert.Equal(300, vm.WindowEnd);

        var messages = vm.Messages;
        Assert.Equal(messages.Count, messages.Select(m => m.PartId).Distinct().Count());
        Assert.Contains(messages, m => m.PartId == "seed_00000");
        Assert.DoesNotContain(messages, m => m.PartId == "seed_00999");
    }

    [Fact]
    public async Task Page_up_is_idempotent_at_the_oldest_row()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false, SeedMessages = 40 });
        var session = await stack.Sessions.CreateAsync("proj-zcode");
        var vm = new SessionViewModel(stack.Sessions, autoFlush: false);
        await vm.LoadAsync(session);

        Assert.Equal(40, vm.ResidentCount);
        Assert.False(vm.HasMoreBefore);
        Assert.False(await vm.LoadOlderAsync());
        Assert.Equal(40, vm.ResidentCount);
    }
}

public sealed class TranscriptDocumentTests
{
    private static IReadOnlyList<TranscriptMessage> Rows(int start, int count) =>
        Enumerable.Range(start, count)
            .Select(i => new TranscriptMessage($"p{i}", i % 2 == 0 ? TranscriptRole.User : TranscriptRole.Assistant,
                $"行 {i}", DateTimeOffset.UnixEpoch.AddMinutes(i)))
            .ToArray();

    [Fact]
    public void Live_appends_evict_from_the_head_and_advance_the_window()
    {
        var document = new TranscriptDocument(maxResidentRows: 300);
        document.Reset(Rows(800, 200), 800, 1000, hasMoreBefore: true);

        for (int i = 0; i < 150; i++)
        {
            document.StartPart($"live{i}", TranscriptRole.Assistant, null, DateTimeOffset.UtcNow);
            document.AppendText($"live{i}", "片段");
            document.EndPart($"live{i}");
        }

        Assert.Equal(300, document.ResidentCount);
        Assert.Equal(850, document.WindowStart);
        Assert.Equal(1150, document.WindowEnd);
        Assert.Equal(50, document.TrimmedFromHead);
        Assert.True(document.HasMoreBefore);
    }

    [Theory]
    [InlineData(299, 299, 0, false)]
    [InlineData(300, 300, 0, false)]
    [InlineData(301, 300, 1, true)]
    [InlineData(500, 300, 200, true)]
    public void Reset_trims_to_tail_resident_cap_and_sets_has_more(int count, int expectedResident, int expectedTrimmed, bool expectedHasMore)
    {
        var document = new TranscriptDocument(maxResidentRows: 300);
        document.Reset(Rows(0, count), 0, count, hasMoreBefore: false);

        Assert.Equal(expectedResident, document.ResidentCount);
        Assert.Equal(expectedTrimmed, document.TrimmedFromHead);
        Assert.Equal(expectedHasMore, document.HasMoreBefore);
        Assert.Equal(expectedTrimmed, document.WindowStart);
        Assert.Equal(count, document.WindowEnd);
        Assert.Equal(count, document.TotalRows);

        var snapshot = document.Snapshot();
        Assert.Equal($"p{count - 1}", snapshot[^1].PartId);
        Assert.Equal($"p{expectedTrimmed}", snapshot[0].PartId);
    }

    [Fact]
    public void Reset_deduplicates_keeping_latest_occurrence_in_order()
    {
        var document = new TranscriptDocument(maxResidentRows: 300);
        document.Reset(
        [
            new TranscriptMessage("p1", TranscriptRole.User, "old", DateTimeOffset.UnixEpoch),
            new TranscriptMessage("p2", TranscriptRole.Assistant, "middle", DateTimeOffset.UnixEpoch.AddSeconds(1)),
            new TranscriptMessage("p1", TranscriptRole.User, "latest", DateTimeOffset.UnixEpoch.AddSeconds(2)),
        ], 0, 3, hasMoreBefore: false);

        Assert.Equal(2, document.ResidentCount);
        var snap = document.Snapshot();
        Assert.Equal("p1", snap[0].PartId);
        Assert.Equal("latest", snap[0].Text);
        Assert.Equal("p2", snap[1].PartId);
        Assert.False(document.HasMoreBefore);
    }

    [Fact]
    public void Live_append_200_plus_101_flips_has_more_before_to_true()
    {
        var document = new TranscriptDocument(maxResidentRows: 300);
        document.Reset(Rows(0, 200), 0, 200, hasMoreBefore: false);
        Assert.False(document.HasMoreBefore);

        for (int i = 0; i < 101; i++)
        {
            var msg = new TranscriptMessage($"live_{i}", TranscriptRole.Assistant, $"msg {i}", DateTimeOffset.UtcNow);
            Assert.True(document.UpsertRow(msg, rowId: 200 + i));
        }

        Assert.Equal(300, document.ResidentCount);
        Assert.Equal(1, document.TrimmedFromHead);
        Assert.True(document.HasMoreBefore);
        Assert.Equal(1, document.WindowStart);
        Assert.Equal(301, document.TotalRows);
    }

    [Fact]
    public void Non_contiguous_row_ids_advance_first_loaded_row_id_on_trim()
    {
        var document = new TranscriptDocument(maxResidentRows: 3);
        document.Reset([], 0, 0, hasMoreBefore: false);

        // Simulate gaps caused by hidden separators / tool rows.
        document.UpsertRow(new TranscriptMessage("u1", TranscriptRole.User, "hi", DateTimeOffset.UtcNow), rowId: 10);
        document.UpsertRow(new TranscriptMessage("t1", TranscriptRole.Tool, "ok", DateTimeOffset.UtcNow, "shell"), rowId: 15);
        document.UpsertRow(new TranscriptMessage("a1", TranscriptRole.Assistant, "done", DateTimeOffset.UtcNow), rowId: 22);
        Assert.Equal(10, document.FirstLoadedRowId);
        Assert.False(document.HasMoreBefore);

        document.UpsertRow(new TranscriptMessage("u2", TranscriptRole.User, "next", DateTimeOffset.UtcNow), rowId: 30);
        Assert.Equal(3, document.ResidentCount);
        Assert.True(document.HasMoreBefore);
        Assert.Equal(15, document.FirstLoadedRowId);
        Assert.Equal(15, document.WindowStart);
    }

    [Fact]
    public void Single_turn_session_keeps_has_more_before_false()
    {
        var document = new TranscriptDocument(maxResidentRows: 300);
        document.Reset(Rows(0, 2), 0, 2, hasMoreBefore: false);

        Assert.Equal(2, document.ResidentCount);
        Assert.Equal(0, document.TrimmedFromHead);
        Assert.False(document.HasMoreBefore);
    }

    [Fact]
    public void Prepend_older_followed_by_live_append_stays_bounded_and_preserves_paging()
    {
        var document = new TranscriptDocument(maxResidentRows: 300);
        document.Reset(Rows(200, 200), 200, 400, hasMoreBefore: true);

        Assert.True(document.PrependOlder(Rows(100, 100), 100, hasMoreBefore: true));
        Assert.Equal(300, document.ResidentCount);
        Assert.Equal(100, document.WindowStart);

        for (int i = 0; i < 5; i++)
        {
            var msg = new TranscriptMessage($"tail_{i}", TranscriptRole.Assistant, $"t{i}", DateTimeOffset.UtcNow);
            document.UpsertRow(msg, rowId: 400 + i);
        }

        Assert.Equal(300, document.ResidentCount);
        Assert.True(document.HasMoreBefore);
        Assert.Equal(105, document.WindowStart);
    }

    [Fact]
    public void Prepend_overlap_is_ignored_and_tail_is_trimmed()
    {
        var document = new TranscriptDocument(maxResidentRows: 300);
        document.Reset(Rows(800, 200), 800, 1000, hasMoreBefore: true);

        // hostd re-sends the boundary row (800) plus 199 older rows.
        bool changed = document.PrependOlder(Rows(600, 200), 600, hasMoreBefore: true);

        Assert.True(changed);
        Assert.Equal(600, document.WindowStart);
        Assert.Equal(300, document.ResidentCount);
        Assert.Equal(900, document.WindowEnd);
        Assert.Equal(100, document.TrimmedFromTail);
        Assert.Equal(document.ResidentCount, document.Snapshot().Select(m => m.PartId).Distinct().Count());
    }

    [Fact]
    public void Markdown_renders_roles_and_tool_calls()
    {
        var document = new TranscriptDocument();
        document.Reset(
        [
            new TranscriptMessage("u1", TranscriptRole.User, "请检查", DateTimeOffset.UtcNow),
            new TranscriptMessage("a1", TranscriptRole.Assistant, "## 结论\n\n可以。", DateTimeOffset.UtcNow),
            new TranscriptMessage("t1", TranscriptRole.Tool, "exit 0", DateTimeOffset.UtcNow, "shell"),
        ], 0, 3, false);

        var markdown = document.ToMarkdown();
        Assert.Contains("### 你", markdown);
        Assert.Contains("## 结论", markdown);
        Assert.Contains("> 🛠 **shell**", markdown);
    }
}

public sealed class StreamingCoalescerTests
{
    [Fact]
    public void Merges_bursty_deltas_into_one_update_per_part()
    {
        var coalescer = new StreamingCoalescer();
        for (int i = 0; i < 200; i++) coalescer.Append("p1", "x");

        Assert.True(coalescer.HasPending);
        Assert.Equal(200, coalescer.PendingChars);

        var drained = coalescer.Drain();
        Assert.Single(drained);
        Assert.Equal("p1", drained[0].Key);
        Assert.Equal(new string('x', 200), drained[0].Value);
        Assert.False(coalescer.HasPending);
        Assert.Empty(coalescer.Drain());
    }

    [Fact]
    public void Keeps_parts_separate_and_in_order()
    {
        var coalescer = new StreamingCoalescer();
        coalescer.Append("b", "2");
        coalescer.Append("a", "1");
        coalescer.Append("b", "2");

        var drained = coalescer.Drain();
        Assert.Equal(2, drained.Count);
        Assert.Equal("b", drained[0].Key);
        Assert.Equal("22", drained[0].Value);
        Assert.Equal("a", drained[1].Key);
    }
}
