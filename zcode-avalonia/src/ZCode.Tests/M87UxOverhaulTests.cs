using System.IO;
using System.Text.RegularExpressions;
using Xunit;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Shell;

namespace ZCode.Tests;

public sealed class M87UxOverhaulTests
{
    private const string OpaqueId = "provider-2d112dd3b1144d2d800fb69d4aca0d0e";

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
    public void ModelDisplayFormatterResolvesOpaqueProviderIdsAndNeverLeaksHashes()
    {
        var catalog = new[]
        {
            new ModelDescriptor(OpaqueId, "auto/deepseek-v4.1-flash", "DeepSeek V4.1 Flash", null, true, true, "Acme"),
            new ModelDescriptor("openai", "gpt-5", "GPT-5", null, false, true, "OpenAI"),
        };

        Assert.True(ModelDisplayFormatter.IsOpaqueProviderId(OpaqueId));
        Assert.False(ModelDisplayFormatter.IsOpaqueProviderId("acme"));
        Assert.False(ModelDisplayFormatter.IsOpaqueProviderId("openai"));

        Assert.Equal("Acme · auto/deepseek-v4.1-flash",
            ModelDisplayFormatter.Format($"{OpaqueId}/auto/deepseek-v4.1-flash", catalog));
        Assert.Equal("auto/deepseek-v4.1-flash",
            ModelDisplayFormatter.Format($"{OpaqueId}/auto/deepseek-v4.1-flash"));
        Assert.Equal("Acme · auto/deepseek-v4.1-flash",
            ModelDisplayFormatter.Format($"{OpaqueId} · auto/deepseek-v4.1-flash", catalog));
        Assert.Equal("auto/deepseek-v4.1-flash",
            ModelDisplayFormatter.Format($"{OpaqueId} · auto/deepseek-v4.1-flash"));
        Assert.Equal("OpenAI · gpt-5",
            ModelDisplayFormatter.Format("openai/gpt-5", catalog));

        Assert.Equal("Acme", catalog[0].ProviderDisplayLabel);
        Assert.Equal("Acme · auto/deepseek-v4.1-flash", catalog[0].PickerSubtitle);

        var unknownOpaque = new ModelDescriptor(OpaqueId, "auto/model", "Auto", null, false, true, null);
        Assert.False(unknownOpaque.HasProviderDisplayLabel);
        Assert.Equal("auto/model", unknownOpaque.PickerSubtitle);
    }

    [Fact]
    public void TurnRateSummaryFormatsOpaqueProviderViaCatalog()
    {
        var catalog = new[]
        {
            new ModelDescriptor(OpaqueId, "auto/deepseek-v4.1-flash", "DeepSeek V4.1 Flash", null, true, true, "Acme"),
        };
        var metrics = new TurnMetricsDto
        {
            TurnId = "t1",
            ModelId = $"{OpaqueId}/auto/deepseek-v4.1-flash",
            TokPerSec = 341.7,
            OutputTokens = 1280,
            DurationMs = 3745,
            TtftMs = 420,
            CostUsd = 0.002,
        };

        var summary = TranscriptRowViewModel.FormatTurnRateSummary(metrics, catalog);
        Assert.StartsWith("Acme · auto/deepseek-v4.1-flash · 341.7 tok/s", summary);
        Assert.DoesNotContain(OpaqueId, summary);

        var stripped = ModelDisplayFormatter.FormatRateSummary(
            $"{OpaqueId}/auto/deepseek-v4.1-flash · 341.7 tok/s · TTFT 0.4s");
        Assert.Equal("auto/deepseek-v4.1-flash · 341.7 tok/s · TTFT 0.4s", stripped);
    }

    [Fact]
    public void AppAxamlCardActionsMatchOfficialZCodeV4Contract()
    {
        var appPath = Path.Combine(RepoRoot(), "src", "ZCode.App", "App.axaml");
        var xaml = File.ReadAllText(appPath);

        var userStart = xaml.IndexOf("IsVisible=\"{Binding IsUser}\"", StringComparison.Ordinal);
        var assistantStart = xaml.IndexOf("IsVisible=\"{Binding IsAssistant}\"", StringComparison.Ordinal);
        var thinkingStart = xaml.IndexOf("IsVisible=\"{Binding IsThinking}\"", StringComparison.Ordinal);

        Assert.True(userStart >= 0 && assistantStart > userStart && thinkingStart > assistantStart);

        var userBlock = xaml[userStart..assistantStart];
        var assistantBlock = xaml[assistantStart..thinkingStart];

        // User message card: Copy + Rewind ONLY (NO Fork)
        Assert.Contains("CopyCardCommand", userBlock);
        Assert.Contains("RewindCardCommand", userBlock);
        Assert.DoesNotContain("ForkCardCommand", userBlock);

        // Assistant message card: Copy + Fork ONLY (NO Rewind)
        Assert.Contains("CopyCardCommand", assistantBlock);
        Assert.Contains("ForkCardCommand", assistantBlock);
        Assert.DoesNotContain("RewindCardCommand", assistantBlock);
    }

    [Fact]
    public async Task TaskListViewModelFiltersBySearchQueryAndTracksActiveTask()
    {
        var fake = new FakeTaskService();
        fake.Items.Add(FakeTaskService.MakeTask("s1", "重构登录页面"));
        fake.Items.Add(FakeTaskService.MakeTask("s2", "修复流式渲染 Bug"));
        fake.Items.Add(FakeTaskService.MakeTask("s3", "登录接口单测"));

        var vm = new TaskListViewModel(fake);
        await vm.LoadAsync("proj-1");

        Assert.Equal(3, vm.FilteredItems.Count);
        Assert.Equal("3 项", vm.CountLabel);

        vm.SetActiveTask("s2");
        Assert.False(vm.Items[0].IsActive);
        Assert.True(vm.Items[1].IsActive);
        Assert.False(vm.Items[2].IsActive);

        vm.SearchQuery = "登录";
        Assert.True(vm.HasSearchQuery);
        Assert.Equal(2, vm.FilteredItems.Count);
        Assert.Equal("2/3 项", vm.CountLabel);
        Assert.Equal(2, vm.TimelineItems.Count);

        vm.ClearSearchCommand.Execute(null);
        Assert.False(vm.HasSearchQuery);
        Assert.Equal(3, vm.FilteredItems.Count);

        vm.RemoveLocal("s2");
        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(2, vm.FilteredItems.Count);
    }

    [Fact]
    public void NewSessionButtonLivesInSidebarNotTitleBar()
    {
        var root = RepoRoot();
        var sidebar = File.ReadAllText(Path.Combine(root, "src", "ZCode.App", "Views", "Shell", "SidebarView.axaml"));
        var titleBar = File.ReadAllText(Path.Combine(root, "src", "ZCode.App", "Views", "Shell", "TitleBarView.axaml"));

        Assert.Contains("NewSessionCommand", sidebar);
        Assert.Contains("Str_Sidebar_NewSessionInProject", sidebar);
        Assert.Contains("Tasks.SearchQuery", sidebar);
        Assert.Contains("RenameTaskCommand", sidebar);
        Assert.Contains("RequestDeleteTaskCommand", sidebar);

        Assert.DoesNotContain("NewSessionCommand", titleBar);
        // No hardcoded hex colors in modified views
        Assert.DoesNotMatch(new Regex("#[0-9A-Fa-f]{6}"), sidebar);
    }
}
