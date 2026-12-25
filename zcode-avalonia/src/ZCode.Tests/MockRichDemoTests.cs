using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using Xunit;

namespace ZCode.Tests;

/// <summary>Rich offline demo data (<c>ZCODE_MOCK_RICH=1</c>) must fill every M7.0 surface.</summary>
public sealed class MockRichDemoTests
{
    private static MockHostOptions RichOptions() => new()
    {
        Realtime = false,
        Rich = true,
        SeedMessages = 5,
    };

    [Fact]
    public async Task RichMockExposesMultipleProjectsAndGroupedTasks()
    {
        await using var stack = await MockStack.CreateAsync(RichOptions());

        var projects = await stack.Projects.ListAsync();
        Assert.True(projects.Count >= 3);

        var tasks = await stack.Tasks.ListAsync(projects[0].Id, cursor: null, limit: 50);
        Assert.True(tasks.Items.Count >= 5);
        Assert.Contains(tasks.Items, task => task.Title.Contains("主题", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RichTranscriptCarriesThinkingToolCallsCodeAndDiff()
    {
        await using var stack = await MockStack.CreateAsync(RichOptions());
        var info = await stack.Sessions.CreateAsync(projectId: null, workspacePath: null);

        var page = await stack.Sessions.LoadRowsAsync(info.SessionId);
        var text = string.Join("\n", page.Items.Select(item => item.Text));

        Assert.True(page.Items.Count >= 8);
        Assert.Contains("Thinking", text, StringComparison.Ordinal);
        Assert.Contains("```diff", text, StringComparison.Ordinal);
        Assert.Contains("```rust", text, StringComparison.Ordinal);
        Assert.Contains("tool", page.Items.Select(item => item.Role.ToString().ToLowerInvariant()));
        Assert.Contains(page.Items, item => item.TurnId == "turn_mock_rich_3");
        Assert.Contains(page.Items, item => item.Role == Domain.Models.TranscriptRole.System);
    }

    [Fact]
    public async Task RichContextPlansBackgroundAndFsAreRegistered()
    {
        await using var stack = await MockStack.CreateAsync(RichOptions());
        var info = await stack.Sessions.CreateAsync(projectId: null, workspacePath: null);
        var context = new RpcSessionContextService(stack.Rpc);
        var fs = new RpcFsService(stack.Rpc);

        var composition = await context.GetContextCompositionAsync(info.SessionId);
        Assert.NotNull(composition.Composition);
        Assert.True(composition.Composition!.Categories.Length >= 4);
        Assert.Equal(200_000, composition.Composition.Model?.ContextWindow);

        var plans = await context.GetPlansAsync(info.SessionId);
        Assert.NotNull(plans.Plan);
        Assert.True(plans.Plan!.Items.Length >= 4);
        Assert.NotEmpty(plans.Plans);

        var works = await context.ListBackgroundWorksAsync(info.SessionId);
        Assert.True(works.Works.Length >= 3);
        Assert.Contains(works.Works, work => work.IsRunning);

        var listing = await fs.ListAsync();
        Assert.Contains(listing.Entries, entry => entry.Name == "src");
        Assert.Contains(listing.Entries, entry => entry.Name == "README.md");

        var read = await fs.ReadAsync("README.md");
        Assert.Contains("ZCode", read.Content, StringComparison.Ordinal);
        Assert.False(read.IsBinary);
    }

    [Fact]
    public async Task DefaultMockKeepsTheSmallDeterministicFixture()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 5,
        });

        var projects = await stack.Projects.ListAsync();
        Assert.Equal(2, projects.Count);
        Assert.DoesNotContain(projects, project => project.Name.Contains("rich mock",
            StringComparison.Ordinal));
    }
}
