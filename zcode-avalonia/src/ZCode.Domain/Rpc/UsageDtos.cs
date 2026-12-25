using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

/// <summary><c>usage.stats</c>: proxy of the agent's SQLite-backed App Usage snapshot.</summary>
public sealed record UsageStatsParams
{
    /// <summary>"all" | "7d" | "30d".</summary>
    [JsonPropertyName("range")] public string Range { get; init; } = "7d";
    [JsonPropertyName("timeZone")] public string? TimeZone { get; init; }
}

public sealed record UsageFavoriteModel
{
    [JsonPropertyName("modelId")] public string? ModelId { get; init; }
    [JsonPropertyName("totalTokens")] public double TotalTokens { get; init; }
    [JsonPropertyName("share")] public double Share { get; init; }
}

public sealed record UsageSummary
{
    [JsonPropertyName("totalTokens")] public double TotalTokens { get; init; }
    [JsonPropertyName("inputTokens")] public double InputTokens { get; init; }
    [JsonPropertyName("outputTokens")] public double OutputTokens { get; init; }
    [JsonPropertyName("reasoningTokens")] public double ReasoningTokens { get; init; }
    [JsonPropertyName("cacheCreationTokens")] public double CacheCreationTokens { get; init; }
    [JsonPropertyName("cacheReadTokens")] public double CacheReadTokens { get; init; }
    [JsonPropertyName("cacheHitRate")] public double CacheHitRate { get; init; }
    [JsonPropertyName("totalSessions")] public double TotalSessions { get; init; }
    [JsonPropertyName("totalTurns")] public double TotalTurns { get; init; }
    [JsonPropertyName("toolCallCount")] public double ToolCallCount { get; init; }
    [JsonPropertyName("toolErrorRate")] public double ToolErrorRate { get; init; }
    [JsonPropertyName("modelErrorRate")] public double ModelErrorRate { get; init; }
    [JsonPropertyName("avgTimeToFirstTokenMs")] public double? AvgTimeToFirstTokenMs { get; init; }
    [JsonPropertyName("avgTurnDurationMs")] public double? AvgTurnDurationMs { get; init; }
    [JsonPropertyName("activeDays")] public double ActiveDays { get; init; }
    [JsonPropertyName("currentStreakDays")] public double CurrentStreakDays { get; init; }
    [JsonPropertyName("longestSessionMs")] public double LongestSessionMs { get; init; }
    [JsonPropertyName("longestStreakDays")] public double LongestStreakDays { get; init; }
    [JsonPropertyName("peakDayTokens")] public double PeakDayTokens { get; init; }
    [JsonPropertyName("favoriteModel")] public UsageFavoriteModel? FavoriteModel { get; init; }
}

public sealed record UsageHeatmapCell
{
    [JsonPropertyName("date")] public string Date { get; init; } = string.Empty;
    [JsonPropertyName("level")] public int Level { get; init; }
    [JsonPropertyName("totalTokens")] public double TotalTokens { get; init; }
    [JsonPropertyName("turnCount")] public double TurnCount { get; init; }
    [JsonPropertyName("toolCallCount")] public double ToolCallCount { get; init; }
}

public sealed record UsageHeatmapWeek
{
    [JsonPropertyName("weekIndex")] public int WeekIndex { get; init; }
    [JsonPropertyName("days")] public UsageHeatmapCell?[] Days { get; init; } = [];
}

public sealed record UsageHeatmap
{
    [JsonPropertyName("startDate")] public string? StartDate { get; init; }
    [JsonPropertyName("endDate")] public string? EndDate { get; init; }
    [JsonPropertyName("maxTokens")] public double MaxTokens { get; init; }
    [JsonPropertyName("weeks")] public UsageHeatmapWeek[] Weeks { get; init; } = [];
}

public sealed record UsageDailyModelItem
{
    [JsonPropertyName("modelId")] public string? ModelId { get; init; }
    [JsonPropertyName("totalTokens")] public double TotalTokens { get; init; }
}

public sealed record UsageDailyModelUsage
{
    [JsonPropertyName("date")] public string Date { get; init; } = string.Empty;
    [JsonPropertyName("models")] public UsageDailyModelItem[] Models { get; init; } = [];
}

public sealed record UsageModelUsage
{
    [JsonPropertyName("modelId")] public string? ModelId { get; init; }
    [JsonPropertyName("totalTokens")] public double TotalTokens { get; init; }
    [JsonPropertyName("inputTokens")] public double InputTokens { get; init; }
    [JsonPropertyName("outputTokens")] public double OutputTokens { get; init; }
    [JsonPropertyName("requestCount")] public double RequestCount { get; init; }
    [JsonPropertyName("share")] public double Share { get; init; }
}

public sealed record UsageToolUsage
{
    [JsonPropertyName("toolName")] public string ToolName { get; init; } = string.Empty;
    [JsonPropertyName("callCount")] public double CallCount { get; init; }
    [JsonPropertyName("errorCount")] public double ErrorCount { get; init; }
    [JsonPropertyName("errorRate")] public double ErrorRate { get; init; }
    [JsonPropertyName("avgDurationMs")] public double? AvgDurationMs { get; init; }
}

public sealed record UsageStatsResult
{
    [JsonPropertyName("range")] public string Range { get; init; } = "7d";
    [JsonPropertyName("generatedAt")] public double GeneratedAt { get; init; }
    [JsonPropertyName("timeZone")] public string TimeZone { get; init; } = string.Empty;
    [JsonPropertyName("source")] public string Source { get; init; } = "agent-db";
    [JsonPropertyName("summary")] public UsageSummary Summary { get; init; } = new();
    [JsonPropertyName("heatmap")] public UsageHeatmap Heatmap { get; init; } = new();
    [JsonPropertyName("dailyModelUsage")] public UsageDailyModelUsage[] DailyModelUsage { get; init; } = [];
    [JsonPropertyName("models")] public UsageModelUsage[] Models { get; init; } = [];
    [JsonPropertyName("tools")] public UsageToolUsage[] Tools { get; init; } = [];
}
