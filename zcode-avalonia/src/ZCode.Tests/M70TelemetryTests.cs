using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

/// <summary>M7.0b: native telemetry DTOs, status bar, usage detail, turns and Mock wiring.</summary>
public sealed class M70TelemetryTests
{
    private sealed class FakeTelemetry : ITelemetryService
    {
        public event Action<TurnMetricsDto>? TurnMetricsReceived;

        public UsageDetailResult Detail { get; set; } = new();

        public UsageExportResult Export { get; set; } = new()
        {
            Format = "json",
            Path = "/tmp/mock-usage.json",
            Rows = 3,
            Bytes = 128,
        };

        public SessionTurnMetricsResult TurnResult { get; set; } = new();

        public UsageDetailParams? LastDetailParams { get; private set; }

        public Task<SessionTurnMetricsResult> GetTurnMetricsAsync(string? sessionId = null,
            string? turnId = null, CancellationToken ct = default) =>
            Task.FromResult(TurnResult);

        public Task<UsageDetailResult> GetUsageDetailAsync(UsageDetailParams parameters,
            CancellationToken ct = default)
        {
            LastDetailParams = parameters;
            return Task.FromResult(Detail);
        }

        public Task<UsageExportResult> ExportUsageAsync(UsageExportParams parameters,
            CancellationToken ct = default) => Task.FromResult(Export);

        public void Raise(TurnMetricsDto metrics) => TurnMetricsReceived?.Invoke(metrics);

        public void Dispose() => TurnMetricsReceived = null;
    }

    private static TurnMetricsDto SampleTurn(bool running = false) => new()
    {
        SessionId = "s1",
        TurnId = "t1",
        Status = running ? "running" : "completed",
        ModelId = "deepseek-v4.1-flash",
        TokPerSec = 68.4,
        PeakTokPerSec = 81.2,
        AvgTokPerSec = 68.1,
        TtftMs = 800,
        ThinkingMs = 900,
        ToolMs = 1_240,
        DurationMs = 18_200,
        OutputTokens = 1_240,
        ToolCalls = 3,
        ToolErrors = 1,
        CostUsd = 0.004,
        CostCny = 0.029,
        RateSummary = TranscriptRowViewModel.FormatTurnRateSummary(new TurnMetricsDto
        {
            ModelId = "deepseek-v4.1-flash",
            TokPerSec = 68.4,
            TtftMs = 800,
            DurationMs = 18_200,
            OutputTokens = 1_240,
            CostUsd = 0.004,
        }),
    };

    [Fact]
    public void TelemetryDtosRoundTripThroughTheAotContext()
    {
        var metrics = SampleTurn();
        var json = ZCodeJson.Serialize(metrics);
        Assert.Contains("\"tokPerSec\":68.4", json, StringComparison.Ordinal);
        var round = ZCodeJson.Deserialize<TurnMetricsDto>(json);
        Assert.NotNull(round);
        Assert.Equal("t1", round!.TurnId);
        Assert.Equal(1_240, round.OutputTokens);

        var detail = new UsageDetailResult
        {
            Scope = "all",
            Window = "7d",
            Overview = new UsageOverviewDto { TotalTokens = 1234, CostUsd = 0.5 },
            Models = [new UsageModelDetailDto { Model = "mock", Tokens = 1234 }],
        };
        var detailJson = ZCodeJson.Serialize(detail);
        var detailRound = ZCodeJson.Deserialize<UsageDetailResult>(detailJson);
        Assert.Equal(1234, detailRound!.Overview.TotalTokens);
        Assert.Single(detailRound.Models);

        var icons = ZCodeJson.Deserialize<ProjectIconsResult>(
            ZCodeJson.Serialize(new ProjectIconsResult
            {
                Icons = [new ProjectIconDto { ProjectId = "p1", Icon = "🚀" }],
            }));
        Assert.Equal("🚀", icons!.Icons[0].Icon);
    }

    [Fact]
    public void StatusBarAppliesLiveMetricsAndSwitchesCurrency()
    {
        var fake = new FakeTelemetry();
        using var statusBar = new StatusBarViewModel(fake, () => "s1");

        fake.Raise(SampleTurn(running: true));
        Assert.Equal("68.4 tok/s", statusBar.TokenRateLabel);
        Assert.Equal("TTFT 0.8s", statusBar.TtftLabel);
        Assert.Equal("本轮 1,240", statusBar.TurnTokensLabel);
        Assert.Equal("工具 3", statusBar.ToolCallsLabel);
        Assert.True(statusBar.HasToolErrors);
        Assert.Equal(1, statusBar.ToolErrors);
        Assert.Equal("≈ $0.0040", statusBar.EstimatedCostLabel);

        statusBar.ToggleCurrencyCommand.Execute(null);
        Assert.True(statusBar.IsCny);
        Assert.Equal("¥", statusBar.CurrencySymbol);
        Assert.Equal("≈ ¥0.0290", statusBar.EstimatedCostLabel);
    }

    [Fact]
    public void StatusBarIgnoresOtherSessionsAndTracksContextGitMemory()
    {
        var fake = new FakeTelemetry();
        using var statusBar = new StatusBarViewModel(fake, () => "s1");
        fake.Raise(new TurnMetricsDto { SessionId = "s2", TokPerSec = 999, OutputTokens = 999 });
        Assert.Equal("— tok/s", statusBar.TokenRateLabel);

        statusBar.SetContext("上下文 12K / 200K");
        statusBar.SetGit("main", "+3 -1");
        statusBar.SetMemory("host 88 MB", "app 142 MB");
        Assert.Equal("上下文 12K / 200K", statusBar.ContextLabel);
        Assert.Equal("main", statusBar.GitBranchLabel);
        Assert.Equal("+3 -1", statusBar.GitCountLabel);
        Assert.Equal("host 88 MB", statusBar.HostMemoryLabel);
        Assert.Equal("app 142 MB", statusBar.AppMemoryLabel);
    }

    [Fact]
    public void TranscriptRowCarriesOptionalTurnRateSummary()
    {
        var row = new TranscriptRow("s1", 7, "part-1", TranscriptRole.Assistant, "text",
            "answer", null, "success", DateTimeOffset.UtcNow, true, "t1");
        var vm = new TranscriptRowViewModel(row);
        Assert.False(vm.HasTurnRateSummary);

        vm.ApplyTurnMetrics(new TurnMetricsDto
        {
            TurnId = "t1",
            ModelId = "deepseek-v4.1",
            TokPerSec = 68.4,
            TtftMs = 800,
            DurationMs = 18_200,
            OutputTokens = 1_240,
            CostUsd = 0.004,
        });
        Assert.True(vm.HasTurnRateSummary);
        Assert.Equal(
            "deepseek-v4.1 · 68.4 tok/s · TTFT 0.8s · 1,240 tok · 18.2s · ~$0.004",
            vm.TurnRateSummary);

        // A different turn's metrics never leak onto this row.
        var before = vm.TurnRateSummary;
        vm.ApplyTurnMetrics(new TurnMetricsDto { TurnId = "t2", TokPerSec = 1 });
        Assert.Equal(before, vm.TurnRateSummary);
    }

    [Fact]
    public async Task UsageDetailRendersSortsCurrencyAndExports()
    {
        var fake = new FakeTelemetry
        {
            Detail = new UsageDetailResult
            {
                Scope = "all",
                Window = "7d",
                Overview = new UsageOverviewDto
                {
                    TotalTokens = 1_500,
                    InputTokens = 1_000,
                    OutputTokens = 500,
                    CacheHitRate = 0.8,
                    Requests = 4,
                    Turns = 2,
                    AvgTokPerSec = 68.4,
                    P50TokPerSec = 60,
                    P95TokPerSec = 90,
                    AvgTtftMs = 800,
                    ToolCalls = 3,
                    ToolErrors = 1,
                    CostUsd = 0.01,
                    CostCny = 0.0725,
                },
                Models =
                [
                    new UsageModelDetailDto { Model = "a-model", Tokens = 1_000, CostUsd = 0.001, CostCny = 0.00725, AvgTokPerSec = 70 },
                    new UsageModelDetailDto { Model = "b-model", Tokens = 500, CostUsd = 0.9, CostCny = 6.525, AvgTokPerSec = 50 },
                ],
                Sessions = [new UsageSessionDetailDto { SessionId = "s1", Title = "Session one", Tokens = 1_500 }],
                Projects = [new UsageProjectDetailDto { ProjectId = "p1", Tokens = 1_500, Sessions = 1 }],
                Daily = [new UsageDailyPointDto { Date = "2026-12-24", Tokens = 1_500, Requests = 4, CostUsd = 0.01 }],
                Tools = [new UsageToolDetailDto { ToolName = "Bash", Category = "Bash", Calls = 3, Errors = 1 }],
            },
        };
        var vm = new UsageDetailViewModel(fake, () => "s1", () => "p1");

        await vm.RefreshAsync();
        Assert.Equal(2, vm.ModelLines.Count);
        Assert.Contains("a-model", vm.ModelLines[0]);
        Assert.Contains("68.4 tok/s", vm.RateText);
        Assert.Contains("$0.0100", vm.CostText);

        vm.SortMode = "cost";
        Assert.Contains("b-model", vm.ModelLines[0]);

        await vm.ToggleCurrencyAsync();
        Assert.True(vm.IsCny);
        Assert.StartsWith("¥", vm.CostText);

        await vm.ExportAsync("json");
        Assert.Equal("/tmp/mock-usage.json", vm.LastExportPath);
        Assert.Contains("已导出", vm.ExportStatusText);

        vm.SelectedScope = "session";
        var parameters = vm.BuildParams();
        Assert.Equal("s1", parameters.SessionId);
        Assert.Equal("CNY", parameters.Currency);

        // scope=turn resolves the newest completed turn when no explicit id is supplied.
        fake.TurnResult = new SessionTurnMetricsResult
        {
            Latest = new TurnMetricsDto { SessionId = "s1", TurnId = "t9" },
        };
        vm.SelectedScope = "turn";
        await vm.RefreshAsync();
        Assert.Equal("t9", fake.LastDetailParams!.TurnId);
        Assert.Equal("t9", vm.TurnId);
    }

    [Fact]
    public async Task MockRichExposesTelemetryUsageModelsAndProjectIcons()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            Rich = true,
            SeedMessages = 3,
        });

        var projects = await stack.Projects.ListAsync();
        Assert.Contains(projects, project => project.Icon == "🚀");
        Assert.Contains(projects, project => project.Icon == "💻");

        var icons = await stack.Projects.GetIconsAsync();
        Assert.Contains(icons.Icons, icon => icon.ProjectId == "proj-notes" && icon.Icon == "📝");
        var set = await stack.Projects.SetIconAsync("proj-ui", "🧪");
        Assert.Equal("🧪", set.Icon);

        var detail = await stack.Telemetry.GetUsageDetailAsync(new UsageDetailParams
        {
            Scope = "all",
            Window = "7d",
        });
        Assert.True(detail.Models.Length >= 3);
        Assert.True(detail.Overview.ToolErrors > 0);
        Assert.True(detail.Daily.Length >= 2);
        Assert.True(detail.Projects.Length >= 2);

        var turns = await stack.Telemetry.GetTurnMetricsAsync("sess_mock_rich_1");
        Assert.Equal(3, turns.Turns.Length);
        Assert.Equal("completed", turns.Latest!.Status);

        var providerModels = await new RpcSettingsProviderService(stack.Rpc)
            .ListModelsAsync(new ProviderListModelsParams { ProviderId = "mock" });
        Assert.Contains("glm-5", providerModels.Models);

        var exported = await stack.Telemetry.ExportUsageAsync(new UsageExportParams { Format = "csv" });
        Assert.True(exported.Rows > 0);
        Assert.Equal("csv", exported.Format);
    }

    [Fact]
    public async Task MockStreamRaisesTurnMetricsWithRatesAndCost()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 3,
        });
        var info = await stack.Sessions.CreateAsync(projectId: null, workspacePath: null);
        await stack.Sessions.SubscribeAsync(info.SessionId);

        var completed = new TaskCompletionSource<TurnMetricsDto>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        stack.Telemetry.TurnMetricsReceived += metrics =>
        {
            if (metrics.SessionId == info.SessionId && !metrics.IsRunning)
            {
                completed.TrySetResult(metrics);
            }
        };

        var receipt = await stack.Sessions.SendAsync(info.SessionId, "请总结 M7.0b 的遥测数据");
        Assert.True(receipt.Accepted);
        var metrics = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(metrics.OutputTokens > 0);
        Assert.True(metrics.DurationMs >= 1);
        Assert.Contains("tok/s", metrics.RateSummary);
        Assert.True(metrics.CostUsd >= 0);
    }
}
