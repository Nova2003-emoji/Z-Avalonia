using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// M7.0b native telemetry, local usage-detail statistics, provider model discovery and project icons.

/// <summary><c>session.turnMetrics</c>: live/recent turn telemetry for one session.</summary>
public sealed record SessionTurnMetricsParams
{
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("turnId")] public string? TurnId { get; init; }
}

/// <summary>Per-tool-category call/error counters (Bash/Edit/Read/Search/Agent/Other).</summary>
public sealed record ToolStatDto
{
    [JsonPropertyName("calls")] public long Calls { get; init; }
    [JsonPropertyName("errors")] public long Errors { get; init; }
}

/// <summary>
/// One turn's metrics. Used both for <c>session.turnMetrics</c> entries and for the flattened
/// <c>evt.session.turnMetrics</c> payload (the envelope's <c>v/epoch/seq</c> fields are ignored).
/// </summary>
public sealed record TurnMetricsDto
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("turnId")] public string TurnId { get; init; } = string.Empty;
    [JsonPropertyName("status")] public string Status { get; init; } = "running";
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;
    [JsonPropertyName("startedAt")] public long StartedAt { get; init; }
    [JsonPropertyName("updatedAt")] public long UpdatedAt { get; init; }
    [JsonPropertyName("durationMs")] public long DurationMs { get; init; }
    [JsonPropertyName("ttftMs")] public long? TtftMs { get; init; }
    [JsonPropertyName("thinkingMs")] public long ThinkingMs { get; init; }
    [JsonPropertyName("toolMs")] public long ToolMs { get; init; }
    [JsonPropertyName("outputChars")] public long OutputChars { get; init; }
    [JsonPropertyName("outputTokens")] public long OutputTokens { get; init; }
    [JsonPropertyName("tokPerSec")] public double TokPerSec { get; init; }
    [JsonPropertyName("peakTokPerSec")] public double PeakTokPerSec { get; init; }
    [JsonPropertyName("avgTokPerSec")] public double AvgTokPerSec { get; init; }
    [JsonPropertyName("toolCalls")] public long ToolCalls { get; init; }
    [JsonPropertyName("toolErrors")] public long ToolErrors { get; init; }
    [JsonPropertyName("toolStats")] public Dictionary<string, ToolStatDto> ToolStats { get; init; } = [];
    [JsonPropertyName("inputTokens")] public long InputTokens { get; init; }
    [JsonPropertyName("cacheReadTokens")] public long CacheReadTokens { get; init; }
    [JsonPropertyName("cacheWriteTokens")] public long CacheWriteTokens { get; init; }
    [JsonPropertyName("costUsd")] public double CostUsd { get; init; }
    [JsonPropertyName("costCny")] public double CostCny { get; init; }
    [JsonPropertyName("currency")] public string Currency { get; init; } = "USD";
    [JsonPropertyName("rateSummary")] public string RateSummary { get; init; } = string.Empty;

    [JsonIgnore] public bool IsRunning => string.Equals(Status, "running", StringComparison.Ordinal);
}

public sealed record SessionTurnMetricsResult
{
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("active")] public TurnMetricsDto? Active { get; init; }
    [JsonPropertyName("latest")] public TurnMetricsDto? Latest { get; init; }
    [JsonPropertyName("turns")] public TurnMetricsDto[] Turns { get; init; } = [];
}

/// <summary><c>usage.detail</c>: local read-only SQLite multi-dimensional statistics.</summary>
public sealed record UsageDetailParams
{
    /// <summary>"turn" | "session" | "project" | "all".</summary>
    [JsonPropertyName("scope")] public string Scope { get; init; } = "all";
    /// <summary>"today" | "7d" | "30d" | "90d" | "365d" | "all".</summary>
    [JsonPropertyName("window")] public string Window { get; init; } = "7d";
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("turnId")] public string? TurnId { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    /// <summary>"USD" | "CNY".</summary>
    [JsonPropertyName("currency")] public string Currency { get; init; } = "USD";
    [JsonPropertyName("tzOffsetMinutes")] public int? TzOffsetMinutes { get; init; }
}

public sealed record UsageOverviewDto
{
    [JsonPropertyName("totalTokens")] public long TotalTokens { get; init; }
    [JsonPropertyName("inputTokens")] public long InputTokens { get; init; }
    [JsonPropertyName("outputTokens")] public long OutputTokens { get; init; }
    [JsonPropertyName("cacheReadTokens")] public long CacheReadTokens { get; init; }
    [JsonPropertyName("cacheWriteTokens")] public long CacheWriteTokens { get; init; }
    [JsonPropertyName("cacheHitRate")] public double CacheHitRate { get; init; }
    [JsonPropertyName("requests")] public long Requests { get; init; }
    [JsonPropertyName("turns")] public long Turns { get; init; }
    [JsonPropertyName("avgTtftMs")] public double AvgTtftMs { get; init; }
    [JsonPropertyName("avgTokPerSec")] public double AvgTokPerSec { get; init; }
    [JsonPropertyName("avgDurationMs")] public double AvgDurationMs { get; init; }
    [JsonPropertyName("p50TokPerSec")] public double P50TokPerSec { get; init; }
    [JsonPropertyName("p95TokPerSec")] public double P95TokPerSec { get; init; }
    [JsonPropertyName("p50DurationMs")] public double P50DurationMs { get; init; }
    [JsonPropertyName("p95DurationMs")] public double P95DurationMs { get; init; }
    [JsonPropertyName("toolCalls")] public long ToolCalls { get; init; }
    [JsonPropertyName("toolErrors")] public long ToolErrors { get; init; }
    [JsonPropertyName("costUsd")] public double CostUsd { get; init; }
    [JsonPropertyName("costCny")] public double CostCny { get; init; }
}

public sealed record UsageModelDetailDto
{
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
    [JsonPropertyName("model")] public string Model { get; init; } = string.Empty;
    [JsonPropertyName("requests")] public long Requests { get; init; }
    [JsonPropertyName("tokens")] public long Tokens { get; init; }
    [JsonPropertyName("inputTokens")] public long InputTokens { get; init; }
    [JsonPropertyName("outputTokens")] public long OutputTokens { get; init; }
    [JsonPropertyName("cacheHitRate")] public double CacheHitRate { get; init; }
    [JsonPropertyName("avgTokPerSec")] public double AvgTokPerSec { get; init; }
    [JsonPropertyName("costUsd")] public double CostUsd { get; init; }
    [JsonPropertyName("costCny")] public double CostCny { get; init; }
}

public sealed record UsageSessionDetailDto
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    [JsonPropertyName("directory")] public string Directory { get; init; } = string.Empty;
    [JsonPropertyName("requests")] public long Requests { get; init; }
    [JsonPropertyName("tokens")] public long Tokens { get; init; }
    [JsonPropertyName("avgTokPerSec")] public double AvgTokPerSec { get; init; }
    [JsonPropertyName("costUsd")] public double CostUsd { get; init; }
    [JsonPropertyName("costCny")] public double CostCny { get; init; }
}

public sealed record UsageProjectDetailDto
{
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    [JsonPropertyName("sessions")] public long Sessions { get; init; }
    [JsonPropertyName("requests")] public long Requests { get; init; }
    [JsonPropertyName("tokens")] public long Tokens { get; init; }
    [JsonPropertyName("costUsd")] public double CostUsd { get; init; }
    [JsonPropertyName("costCny")] public double CostCny { get; init; }
}

public sealed record UsageDailyPointDto
{
    [JsonPropertyName("date")] public string Date { get; init; } = string.Empty;
    [JsonPropertyName("tokens")] public long Tokens { get; init; }
    [JsonPropertyName("requests")] public long Requests { get; init; }
    [JsonPropertyName("costUsd")] public double CostUsd { get; init; }
}

public sealed record UsageToolDetailDto
{
    [JsonPropertyName("toolName")] public string ToolName { get; init; } = string.Empty;
    [JsonPropertyName("category")] public string Category { get; init; } = "Other";
    [JsonPropertyName("calls")] public long Calls { get; init; }
    [JsonPropertyName("errors")] public long Errors { get; init; }
    [JsonPropertyName("errorRate")] public double ErrorRate { get; init; }
    [JsonPropertyName("avgDurationMs")] public double AvgDurationMs { get; init; }
}

public sealed record UsageDetailResult
{
    [JsonPropertyName("scope")] public string Scope { get; init; } = "all";
    [JsonPropertyName("window")] public string Window { get; init; } = "7d";
    [JsonPropertyName("currency")] public string Currency { get; init; } = "USD";
    [JsonPropertyName("exchangeRate")] public double ExchangeRate { get; init; } = 7.25;
    [JsonPropertyName("generatedAt")] public long GeneratedAt { get; init; }
    [JsonPropertyName("source")] public string Source { get; init; } = "local-db";
    [JsonPropertyName("fromMs")] public long? FromMs { get; init; }
    [JsonPropertyName("toMs")] public long? ToMs { get; init; }
    [JsonPropertyName("overview")] public UsageOverviewDto Overview { get; init; } = new();
    [JsonPropertyName("models")] public UsageModelDetailDto[] Models { get; init; } = [];
    [JsonPropertyName("sessions")] public UsageSessionDetailDto[] Sessions { get; init; } = [];
    [JsonPropertyName("projects")] public UsageProjectDetailDto[] Projects { get; init; } = [];
    [JsonPropertyName("daily")] public UsageDailyPointDto[] Daily { get; init; } = [];
    [JsonPropertyName("tools")] public UsageToolDetailDto[] Tools { get; init; } = [];
}

public sealed record UsageExportParams
{
    [JsonPropertyName("scope")] public string Scope { get; init; } = "all";
    [JsonPropertyName("window")] public string Window { get; init; } = "7d";
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("turnId")] public string? TurnId { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("currency")] public string Currency { get; init; } = "USD";
    [JsonPropertyName("tzOffsetMinutes")] public int? TzOffsetMinutes { get; init; }
    /// <summary>"csv" | "json".</summary>
    [JsonPropertyName("format")] public string Format { get; init; } = "csv";
    /// <summary>Optional relative name under <c>$ZCODE_HOME/exports/</c> or a safe absolute path.</summary>
    [JsonPropertyName("path")] public string? Path { get; init; }
}

public sealed record UsageExportResult
{
    [JsonPropertyName("format")] public string Format { get; init; } = "csv";
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("rows")] public long Rows { get; init; }
    [JsonPropertyName("bytes")] public long Bytes { get; init; }
}

/// <summary>
/// One Coding Plan quota window (<c>five_hour</c> | <c>weekly</c> | <c>tool_monthly</c>), mirroring
/// the official <c>bigmodelUsageQuotaProvider.ts</c> projection.
/// </summary>
public sealed record CodingPlanQuotaWindowDto
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = string.Empty;
    [JsonPropertyName("label")] public string Label { get; init; } = string.Empty;
    [JsonPropertyName("usedPercent")] public double UsedPercent { get; init; }
    [JsonPropertyName("remainingPercent")] public double RemainingPercent { get; init; }
    [JsonPropertyName("currentValue")] public double? CurrentValue { get; init; }
    [JsonPropertyName("usage")] public double? Usage { get; init; }
    [JsonPropertyName("remaining")] public double? Remaining { get; init; }
    [JsonPropertyName("nextResetTimeMs")] public long? NextResetTimeMs { get; init; }
}

/// <summary>
/// <c>usage.codingPlanQuota</c>: the official Coding Plan quota for the signed-in account.
/// <c>status</c> is one of <c>ok</c> | <c>unauthenticated</c> | <c>not_configured</c> |
/// <c>no_plan</c> | <c>unavailable</c>.
/// </summary>
public sealed record CodingPlanQuotaResult
{
    [JsonPropertyName("status")] public string Status { get; init; } = "unauthenticated";
    [JsonPropertyName("provider")] public string? Provider { get; init; }
    [JsonPropertyName("planName")] public string? PlanName { get; init; }
    [JsonPropertyName("windows")] public CodingPlanQuotaWindowDto[] Windows { get; init; } = [];
    [JsonPropertyName("message")] public string? Message { get; init; }
    [JsonPropertyName("fetchedAtMs")] public long FetchedAtMs { get; init; }
}

/// <summary><c>provider.listModels</c>: probe a saved (or temporary) provider's `/v1/models`.</summary>
public sealed record ProviderListModelsParams
{
    [JsonPropertyName("providerId")] public string? ProviderId { get; init; }
    [JsonPropertyName("baseUrl")] public string? BaseUrl { get; init; }
    /// <summary>Temporary key, in memory only; hostd never logs or persists it.</summary>
    [JsonPropertyName("apiKey")] public string? ApiKey { get; init; }
    [JsonPropertyName("apiType")] public string? ApiType { get; init; }
}

public sealed record ProviderFetchedModelDto
{
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;
    [JsonPropertyName("contextWindow")] public long? ContextWindow { get; init; }
    [JsonPropertyName("supportsVision")] public bool SupportsVision { get; init; }
    [JsonPropertyName("matchedSmartConfig")] public bool MatchedSmartConfig { get; init; }
    [JsonPropertyName("maxOutputTokens")] public long? MaxOutputTokens { get; init; }
    /// <summary><c>"builtin"</c> | <c>"models.dev"</c> | <c>"upstream"</c> | <c>null</c>.</summary>
    [JsonPropertyName("configSource")] public string? ConfigSource { get; init; }
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("reasoningLevels")] public string[]? ReasoningLevels { get; init; }
    [JsonPropertyName("supportsPdf")] public bool SupportsPdf { get; init; }
    [JsonPropertyName("supportsAudio")] public bool SupportsAudio { get; init; }
    [JsonPropertyName("supportsVideo")] public bool SupportsVideo { get; init; }
    [JsonPropertyName("supportsToolCall")] public bool SupportsToolCall { get; init; }
    [JsonPropertyName("supportsJsonSchemaOutput")] public bool SupportsJsonSchemaOutput { get; init; }
    [JsonPropertyName("supportsNativeWebSearch")] public bool SupportsNativeWebSearch { get; init; }
    [JsonPropertyName("supportsMidConversationSystem")] public bool SupportsMidConversationSystem { get; init; }
}

public sealed record ProviderListModelsResult
{
    [JsonPropertyName("providerId")] public string? ProviderId { get; init; }
    [JsonPropertyName("baseUrl")] public string BaseUrl { get; init; } = string.Empty;
    [JsonPropertyName("models")] public string[] Models { get; init; } = [];
    [JsonPropertyName("modelDetails")] public ProviderFetchedModelDto[] ModelDetails { get; init; } = [];
}

public sealed record ProviderResolveModelConfigParams
{
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;
    [JsonPropertyName("apiType")] public string? ApiType { get; init; }
    [JsonPropertyName("baseUrl")] public string? BaseUrl { get; init; }
    [JsonPropertyName("providerName")] public string? ProviderName { get; init; }
}

public sealed record ProviderResolveModelConfigResult
{
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;
    [JsonPropertyName("matchedSmartConfig")] public bool MatchedSmartConfig { get; init; }
    [JsonPropertyName("matchedPattern")] public string? MatchedPattern { get; init; }
    [JsonPropertyName("contextWindow")] public long? ContextWindow { get; init; }
    [JsonPropertyName("supportsVision")] public bool SupportsVision { get; init; }
    [JsonPropertyName("maxOutputTokens")] public long? MaxOutputTokens { get; init; }
    /// <summary><c>"builtin"</c> | <c>"models.dev"</c> | <c>null</c>.</summary>
    [JsonPropertyName("configSource")] public string? ConfigSource { get; init; }
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("reasoningLevels")] public string[]? ReasoningLevels { get; init; }
    [JsonPropertyName("supportsPdf")] public bool SupportsPdf { get; init; }
    [JsonPropertyName("supportsAudio")] public bool SupportsAudio { get; init; }
    [JsonPropertyName("supportsVideo")] public bool SupportsVideo { get; init; }
    [JsonPropertyName("supportsToolCall")] public bool SupportsToolCall { get; init; }
    [JsonPropertyName("supportsJsonSchemaOutput")] public bool SupportsJsonSchemaOutput { get; init; }
    [JsonPropertyName("supportsNativeWebSearch")] public bool SupportsNativeWebSearch { get; init; }
    [JsonPropertyName("supportsMidConversationSystem")] public bool SupportsMidConversationSystem { get; init; }
}

/// <summary><c>provider.refreshModelsCatalog</c>: sync the models.dev smart model catalog.</summary>
public sealed record ProviderRefreshModelsCatalogParams
{
    [JsonPropertyName("force")] public bool Force { get; init; } = true;
}

public sealed record ProviderRefreshModelsCatalogResult
{
    [JsonPropertyName("success")] public bool Success { get; init; }
    [JsonPropertyName("providerCount")] public int ProviderCount { get; init; }
    [JsonPropertyName("modelCount")] public int ModelCount { get; init; }
    [JsonPropertyName("fromCache")] public bool FromCache { get; init; }
    /// <summary>Unix epoch milliseconds, or <c>null</c> when never fetched successfully.</summary>
    [JsonPropertyName("fetchedAtUtc")] public long? FetchedAtUtc { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
}

public sealed record ProjectSetIconParams
{
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    /// <summary>Emoji/built-in icon name; null or empty clears the icon.</summary>
    [JsonPropertyName("icon")] public string? Icon { get; init; }
}

public sealed record ProjectSetIconResult
{
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    [JsonPropertyName("icon")] public string? Icon { get; init; }
}

public sealed record ProjectIconDto
{
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    [JsonPropertyName("icon")] public string Icon { get; init; } = string.Empty;
}

public sealed record ProjectIconsResult
{
    [JsonPropertyName("icons")] public ProjectIconDto[] Icons { get; init; } = [];
}
