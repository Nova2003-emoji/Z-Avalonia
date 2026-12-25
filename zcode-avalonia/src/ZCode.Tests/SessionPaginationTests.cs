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
