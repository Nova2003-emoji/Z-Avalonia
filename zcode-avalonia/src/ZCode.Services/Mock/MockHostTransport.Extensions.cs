using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services.Mock;

public sealed partial class MockHostTransport : IHostTransport
{
    private void HandleProviderListModels(RpcRequestEnvelope request)
    {
        var providerId = ReadString(request, "providerId");
        var models = _options.Rich
            ? new[] { "mock-model", "deepseek-v4.1-flash", "glm-5", "claude-sonnet-4", "gpt-4.1", "qwen3" }
            : new[] { "mock-model", "mock-model-mini" };
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProviderListModelsResult
        {
            ProviderId = providerId,
            BaseUrl = ReadString(request, "baseUrl") ?? "https://mock.invalid/v1",
            Models = models,
        }));
    }

    private void HandleProviderResolveModelConfig(RpcRequestEnvelope request)
    {
        var modelId = ReadString(request, "modelId") ?? string.Empty;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProviderResolveModelConfigResult
        {
            ModelId = modelId,
            MatchedSmartConfig = false,
        }));
    }

    private void HandleProviderRefreshModelsCatalog(RpcRequestEnvelope request)
    {
        var rich = _options.Rich;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProviderRefreshModelsCatalogResult
        {
            Success = true,
            ProviderCount = rich ? 24 : 3,
            ModelCount = rich ? 320 : 12,
            FromCache = false,
            FetchedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Message = null,
        }));
    }

    /// <summary>Deterministic local usage detail: rich mode exercises every M7.1 dimension.</summary>
    private UsageDetailResult BuildUsageDetail(RpcRequestEnvelope request)
    {
        var scope = ReadString(request, "scope") ?? "all";
        var window = ReadString(request, "window") ?? "7d";
        var currency = ReadString(request, "currency") ?? "USD";
        if (!_options.Rich)
        {
            return new UsageDetailResult
            {
                Scope = scope,
                Window = window,
                Currency = currency,
                GeneratedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                FromMs = 0,
                ToMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
        }

        return new UsageDetailResult
        {
            Scope = scope,
            Window = window,
            Currency = currency,
            GeneratedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            FromMs = 0,
            ToMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Overview = new UsageOverviewDto
            {
                TotalTokens = 1_284_000,
                InputTokens = 1_040_000,
                OutputTokens = 244_000,
                CacheReadTokens = 812_000,
                CacheWriteTokens = 12_000,
                CacheHitRate = 0.78,
                Requests = 96,
                Turns = 18,
                AvgTtftMs = 820,
                AvgTokPerSec = 68.4,
                AvgDurationMs = 18_200,
                P50TokPerSec = 66.2,
                P95TokPerSec = 92.7,
                P50DurationMs = 15_400,
                P95DurationMs = 38_900,
                ToolCalls = 74,
                ToolErrors = 3,
                CostUsd = 0.4123,
                CostCny = 2.9892,
            },
            Models =
            [
                new UsageModelDetailDto { ProviderId = "mock", Model = "deepseek-v4.1-flash", Requests = 48, Tokens = 812_000, InputTokens = 640_000, OutputTokens = 172_000, CacheHitRate = 0.81, AvgTokPerSec = 72.5, CostUsd = 0.2145, CostCny = 1.5551 },
                new UsageModelDetailDto { ProviderId = "mock", Model = "glm-5", Requests = 26, Tokens = 302_000, InputTokens = 250_000, OutputTokens = 52_000, CacheHitRate = 0.69, AvgTokPerSec = 58.1, CostUsd = 0.1186, CostCny = 0.8599 },
                new UsageModelDetailDto { ProviderId = "mock", Model = "claude-sonnet-4", Requests = 22, Tokens = 170_000, InputTokens = 150_000, OutputTokens = 20_000, CacheHitRate = 0.74, AvgTokPerSec = 64.8, CostUsd = 0.0792, CostCny = 0.5742 },
            ],
            Sessions =
            [
                new UsageSessionDetailDto { SessionId = "sess_mock_rich_1", Title = "M7 主题与布局", ProjectId = "proj-zcode", Directory = "/mock/zcode", Requests = 34, Tokens = 502_000, AvgTokPerSec = 70.2, CostUsd = 0.1618, CostCny = 1.1731 },
                new UsageSessionDetailDto { SessionId = "sess_mock_rich_2", Title = "统计中心数据源", ProjectId = "proj-zcode", Directory = "/mock/zcode", Requests = 22, Tokens = 318_000, AvgTokPerSec = 66.1, CostUsd = 0.1004, CostCny = 0.7279 },
            ],
            Projects =
            [
                new UsageProjectDetailDto { ProjectId = "proj-zcode", Sessions = 2, Requests = 56, Tokens = 820_000, CostUsd = 0.2622, CostCny = 1.9010 },
                new UsageProjectDetailDto { ProjectId = "proj-notes", Sessions = 1, Requests = 40, Tokens = 464_000, CostUsd = 0.1501, CostCny = 1.0882 },
            ],
            Daily =
            [
                new UsageDailyPointDto { Date = "2026-12-22", Tokens = 410_000, Requests = 30, CostUsd = 0.1315 },
                new UsageDailyPointDto { Date = "2026-12-23", Tokens = 502_000, Requests = 38, CostUsd = 0.1618 },
                new UsageDailyPointDto { Date = "2026-12-24", Tokens = 372_000, Requests = 28, CostUsd = 0.1190 },
            ],
            Tools =
            [
                new UsageToolDetailDto { ToolName = "Bash", Category = "Bash", Calls = 32, Errors = 1, ErrorRate = 0.031, AvgDurationMs = 1_240 },
                new UsageToolDetailDto { ToolName = "Edit", Category = "Edit", Calls = 18, Errors = 2, ErrorRate = 0.111, AvgDurationMs = 420 },
                new UsageToolDetailDto { ToolName = "Read", Category = "Read", Calls = 15, Errors = 0, ErrorRate = 0, AvgDurationMs = 90 },
                new UsageToolDetailDto { ToolName = "WebSearch", Category = "Search", Calls = 9, Errors = 0, ErrorRate = 0, AvgDurationMs = 680 },
            ],
        };
    }

    private void HandleModelSelect(RpcRequestEnvelope request)
    {
        string providerId = "zcode";
        string modelId = "default";

        if (request.Params is { } parameters)
        {
            if (parameters.TryGetProperty("providerId", out var p) && p.ValueKind == JsonValueKind.String)
            {
                providerId = p.GetString() ?? providerId;
            }

            if (parameters.TryGetProperty("modelId", out var m) && m.ValueKind == JsonValueKind.String)
            {
                modelId = m.GetString() ?? modelId;
            }
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ModelSelectResult
        {
            ProviderId = providerId,
            ModelId = modelId,
        }));
    }

    private static OffPeakSupportDto MockOffPeakSupport() => new()
    {
        Supported = false,
        Reason = "coding-plan-remote-unsupported",
        TicketService = false,
        LocalCapabilities = ["list", "update", "pause", "resume", "delete"],
    };

    private void HandleAutomationCreate(RpcRequestEnvelope request)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var automation = new AutomationDto
        {
            AutomationId = "automation-mock-" + (++_automationCounter),
            Title = ReadString(request, "title") ?? "Mock automation",
            Prompt = ReadString(request, "prompt") ?? string.Empty,
            CronExpr = ReadString(request, "cronExpr") ?? string.Empty,
            WorkspacePath = ReadString(request, "workspacePath") ?? "/mock/workspace",
            Recurring = true,
            Enabled = true,
            LifecycleStatus = "active",
            NextRunAt = now + 3_600_000,
            DispatchStatus = "idle",
            CreatedAt = now,
            UpdatedAt = now,
        };
        _automations.Insert(0, automation);
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AutomationResult
        {
            Automation = automation,
        }));
    }

    private void HandleAutomationUpdate(RpcRequestEnvelope request)
    {
        var id = ReadString(request, "automationId") ?? string.Empty;
        var index = _automations.FindIndex(item => item.AutomationId == id);
        if (index < 0)
        {
            EnqueueError(request.Id, -32140, "automation.not-found: " + id, "automation.not-found");
            return;
        }

        var current = _automations[index];
        _automations[index] = current with
        {
            Title = ReadString(request, "title") ?? current.Title,
            Prompt = ReadString(request, "prompt") ?? current.Prompt,
            CronExpr = ReadString(request, "cronExpr") ?? current.CronExpr,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AutomationResult
        {
            Automation = _automations[index],
        }));
    }

    private void HandleAutomationEnabled(RpcRequestEnvelope request, bool enabled)
    {
        var id = ReadString(request, "automationId") ?? string.Empty;
        var index = _automations.FindIndex(item => item.AutomationId == id);
        if (index < 0)
        {
            EnqueueError(request.Id, -32140, "automation.not-found: " + id, "automation.not-found");
            return;
        }

        _automations[index] = _automations[index] with
        {
            Enabled = enabled,
            LifecycleStatus = enabled ? "active" : "paused",
        };
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AutomationResult
        {
            Automation = _automations[index],
        }));
    }

    private void HandleAutomationDelete(RpcRequestEnvelope request)
    {
        var id = ReadString(request, "automationId") ?? string.Empty;
        var deleted = _automations.RemoveAll(item => item.AutomationId == id) > 0;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AutomationDeleteResult
        {
            AutomationId = id,
            Deleted = deleted,
        }));
    }

    private void HandleOffPeakUpdate(RpcRequestEnvelope request)
    {
        var id = ReadString(request, "offPeakTaskId") ?? string.Empty;
        var index = _offPeakTasks.FindIndex(item => item.OffPeakTaskId == id);
        if (index < 0)
        {
            EnqueueError(request.Id, -32150, "offpeak.not-found: " + id, "offpeak.not-found");
            return;
        }

        if (_offPeakTasks[index].Status is not ("queued" or "paused"))
        {
            EnqueueError(request.Id, -32150,
                "offpeak.not-editable: " + _offPeakTasks[index].Status, "offpeak.not-editable");
            return;
        }

        _offPeakTasks[index] = _offPeakTasks[index] with
        {
            Title = ReadString(request, "title") ?? _offPeakTasks[index].Title,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new OffPeakTaskResult
        {
            Task = _offPeakTasks[index],
        }));
    }

    private void HandleOffPeakState(RpcRequestEnvelope request, bool resume)
    {
        var id = ReadString(request, "offPeakTaskId") ?? string.Empty;
        var index = _offPeakTasks.FindIndex(item => item.OffPeakTaskId == id);
        if (index < 0)
        {
            EnqueueError(request.Id, -32150, "offpeak.not-found: " + id, "offpeak.not-found");
            return;
        }

        var expected = resume ? "paused" : "queued";
        if (_offPeakTasks[index].Status != expected)
        {
            EnqueueError(request.Id, -32150,
                "offpeak.invalid-state: " + _offPeakTasks[index].Status, "offpeak.invalid-state");
            return;
        }

        _offPeakTasks[index] = _offPeakTasks[index] with { Status = resume ? "queued" : "paused" };
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new OffPeakTaskResult
        {
            Task = _offPeakTasks[index],
        }));
    }

    private void HandleOffPeakDelete(RpcRequestEnvelope request)
    {
        var id = ReadString(request, "offPeakTaskId") ?? string.Empty;
        var deleted = _offPeakTasks.RemoveAll(item => item.OffPeakTaskId == id) > 0;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new OffPeakDeleteResult
        {
            OffPeakTaskId = id,
            Deleted = deleted,
        }));
    }
}
