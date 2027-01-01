using System.Text.Json.Serialization;

namespace ZCode.Domain.Models;

/// <summary>Stable IDs for first-party Avalonia client extension plugins.</summary>
public static class ClientPluginIds
{
    public const string SystemMonitor = "zcode.client.system-monitor";
    public const string ContextInsights = "zcode.client.context-insights";
    public const string AutonomousDecision = "zcode.client.autonomous-decision";
    public const string WebPreviewStudio = "zcode.client.web-preview-studio";
}

/// <summary>Static catalog metadata for one native Avalonia client plugin.</summary>
public sealed record ClientPluginDescriptor(
    string Id,
    string Name,
    string Version,
    string Category,
    string Description,
    bool HasConfiguration,
    bool DefaultInstalled,
    bool DefaultEnabled);

/// <summary>Persisted per-plugin install, enable, and non-secret option state.</summary>
public sealed record ClientPluginEntryState
{
    [JsonPropertyName("installed")] public bool Installed { get; init; }
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("options")] public Dictionary<string, string>? Options { get; init; }
}

/// <summary>Root JSON document persisted at <c>$ZCODE_HOME/avalonia-plugins.json</c>.</summary>
public sealed record ClientPluginStoreState
{
    [JsonPropertyName("version")] public int Version { get; init; } = 1;
    [JsonPropertyName("plugins")] public Dictionary<string, ClientPluginEntryState> Plugins { get; init; } = new(StringComparer.Ordinal);

    [JsonPropertyName("optedOutMarketplaces")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? OptedOutMarketplaces { get; init; }
}

/// <summary>Separate local secret file persisted at <c>$ZCODE_HOME/avalonia-plugins.secrets.json</c> (0600 on Unix).</summary>
public sealed record ClientPluginSecretsState
{
    [JsonPropertyName("version")] public int Version { get; init; } = 1;
    [JsonPropertyName("secrets")] public Dictionary<string, string> Secrets { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>Non-secret configuration for the Autonomous Decision Gate plugin (<c>POST /v1/decisions</c>).</summary>
public sealed record AutonomousDecisionConfig
{
    public string BaseUrl { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string ApiKeyEnvVar { get; init; } = "ZCODE_DECISION_API_KEY";
    public double AutoApproveMinProbability { get; init; } = 0.85;
    public double MaxAutoApproveRiskScore { get; init; } = 0.60;
    public double DenyMinProbability { get; init; } = 0.85;
    public int TimeoutMs { get; init; } = 3000;
    public int MaxConsecutiveDenies { get; init; } = 3;
    public bool ApplyOnlyInAutonomousMode { get; init; } = true;
    public string TrustedCommandPrefixes { get; init; } = "dotnet test\ndotnet build\ngit status\ngit diff\ngit log";
    public string BlockedPatterns { get; init; } = string.Empty;

    public static AutonomousDecisionConfig Default { get; } = new();
}

/// <summary>Non-secret configuration for the Web Preview Studio client plugin.</summary>
public sealed record WebPreviewStudioConfig
{
    public const string EngineAuto = "auto";
    public const string EngineNativeWebView = "native-webview";
    public const string EngineExternalBrowser = "external-browser";
    public const int MinIdleRecycleSeconds = 5;
    public const int MaxIdleRecycleSeconds = 300;
    public const string FallbackDevServerUrl = "http://localhost:5173";

    public string EnginePreference { get; init; } = EngineAuto;
    public int IdleRecycleSeconds { get; init; } = 20;
    public bool AllowCdnScripts { get; init; } = true;
    public bool CaptureConsoleErrors { get; init; } = true;
    public string DefaultDevServerUrl { get; init; } = FallbackDevServerUrl;

    public static WebPreviewStudioConfig Default { get; } = new();

    public static string NormalizeEnginePreference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return EngineAuto;
        return value.Trim().ToLowerInvariant() switch
        {
            EngineNativeWebView => EngineNativeWebView,
            EngineExternalBrowser => EngineExternalBrowser,
            _ => EngineAuto,
        };
    }

    public static int ClampIdleRecycleSeconds(int seconds) =>
        Math.Clamp(seconds, MinIdleRecycleSeconds, MaxIdleRecycleSeconds);
}

// ── OpenAI-compatible POST /v1/decisions wire DTOs (AOT-safe) ──

public sealed record DecisionApiChoiceOption
{
    [JsonPropertyName("value")] public string Value { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; init; } = string.Empty;
}

public sealed record DecisionApiScoreLevel
{
    [JsonPropertyName("value")] public string Value { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; init; } = string.Empty;
}

public sealed record DecisionApiQuestion
{
    [JsonPropertyName("type")] public string Type { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("instructions")] public string Instructions { get; init; } = string.Empty;

    [JsonPropertyName("choices")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DecisionApiChoiceOption[]? Choices { get; init; }

    [JsonPropertyName("levels")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DecisionApiScoreLevel[]? Levels { get; init; }
}

public sealed record DecisionApiRequest
{
    [JsonPropertyName("model")] public string Model { get; init; } = string.Empty;
    [JsonPropertyName("input")] public string Input { get; init; } = string.Empty;
    [JsonPropertyName("questions")] public DecisionApiQuestion[] Questions { get; init; } = [];
}

public sealed record DecisionApiProbabilityEntry
{
    [JsonPropertyName("value")] public System.Text.Json.JsonElement Value { get; init; }
    [JsonPropertyName("probability")] public double Probability { get; init; }
    [JsonPropertyName("label")] public string? Label { get; init; }
}

public sealed record DecisionApiAnswer
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("type")] public string Type { get; init; } = string.Empty;
    [JsonPropertyName("probability")] public double? Probability { get; init; }
    [JsonPropertyName("choice")] public string? Choice { get; init; }
    [JsonPropertyName("score")] public double? Score { get; init; }
    [JsonPropertyName("confidence")] public double? Confidence { get; init; }
    [JsonPropertyName("probabilities")] public DecisionApiProbabilityEntry[]? Probabilities { get; init; }
}

public sealed record DecisionApiUsage
{
    [JsonPropertyName("input_tokens")] public int InputTokens { get; init; }
    [JsonPropertyName("output_tokens")] public int OutputTokens { get; init; }
    [JsonPropertyName("total_tokens")] public int TotalTokens { get; init; }
}

public sealed record DecisionApiResponse
{
    [JsonPropertyName("model")] public string? Model { get; init; }
    [JsonPropertyName("answers")] public DecisionApiAnswer[] Answers { get; init; } = [];
    [JsonPropertyName("usage")] public DecisionApiUsage? Usage { get; init; }
}

/// <summary>Reasoning-blind structured input serialized to the decision model.</summary>
public sealed record DecisionEvaluationInput
{
    [JsonPropertyName("mode")] public string Mode { get; init; } = "autonomous (build)";
    [JsonPropertyName("workspace_root")] public string WorkspaceRoot { get; init; } = string.Empty;
    [JsonPropertyName("user_request")] public string UserRequest { get; init; } = string.Empty;
    [JsonPropertyName("tool_name")] public string ToolName { get; init; } = string.Empty;
    [JsonPropertyName("risk_level")] public string? RiskLevel { get; init; }
    [JsonPropertyName("question")] public string? Question { get; init; }
    [JsonPropertyName("payload")] public string? Payload { get; init; }
}
