using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

public sealed record ModelListParams
{
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("includeUnavailable")] public bool IncludeUnavailable { get; init; }
}

public sealed record ModelListResult
{
    [JsonPropertyName("models")] public ModelDto[] Models { get; init; } = [];
    [JsonPropertyName("defaultModelId")] public string? DefaultModelId { get; init; }
}

public sealed record ModelDto
{
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
    [JsonPropertyName("providerName")] public string? ProviderName { get; init; }
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;
    [JsonPropertyName("displayName")] public string DisplayName { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("selected")] public bool Selected { get; init; }
    [JsonPropertyName("available")] public bool Available { get; init; } = true;
    [JsonPropertyName("reasoningLevels")] public string[]? ReasoningLevels { get; init; }
    [JsonPropertyName("reasoningLevel")] public string? ReasoningLevel { get; init; }
}

public sealed record ModelSelectParams
{
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;

    /// <summary>"session" | "global".</summary>
    [JsonPropertyName("scope")] public string Scope { get; init; } = "session";
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("thoughtLevel")] public string? ThoughtLevel { get; init; }
}

public sealed record ModelSelectResult
{
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;
    [JsonPropertyName("thoughtLevel")] public string? ThoughtLevel { get; init; }
}

public sealed record AuthStatusParams
{
    [JsonPropertyName("provider")] public string? Provider { get; init; }
}

public sealed record AuthStatusResult
{
    [JsonPropertyName("signedIn")] public bool SignedIn { get; init; }
    [JsonPropertyName("account")] public string? Account { get; init; }
    [JsonPropertyName("provider")] public string? Provider { get; init; }
    [JsonPropertyName("expiresAt")] public DateTimeOffset? ExpiresAt { get; init; }
    [JsonPropertyName("providers")] public AuthProviderDto[] Providers { get; init; } = [];
    [JsonPropertyName("activeProvider")] public string? ActiveProvider { get; init; }
}

public sealed record AuthProviderDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("displayName")] public string DisplayName { get; init; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
}

public sealed record AuthCancelParams
{
    [JsonPropertyName("flowId")] public string? FlowId { get; init; }
}

public sealed record AuthLogoutParams
{
    [JsonPropertyName("provider")] public string? Provider { get; init; }
}

public sealed record AuthCallbackParams
{
    [JsonPropertyName("state")] public string State { get; init; } = string.Empty;
    [JsonPropertyName("code")] public string? Code { get; init; }
    [JsonPropertyName("flowId")] public string? FlowId { get; init; }
}

public sealed record AuthCallbackResult
{
    [JsonPropertyName("attributed")] public bool Attributed { get; init; }
    [JsonPropertyName("state")] public string State { get; init; } = string.Empty;
    /// <summary><c>pending</c> | <c>done</c>.</summary>
    [JsonPropertyName("flowState")] public string FlowState { get; init; } = "pending";
    [JsonPropertyName("account")] public string? Account { get; init; }
}

public sealed record AuthStartParams
{
    [JsonPropertyName("provider")] public string Provider { get; init; } = string.Empty;
}

public sealed record AuthStartResult
{
    [JsonPropertyName("flowId")] public string FlowId { get; init; } = string.Empty;
    [JsonPropertyName("verificationUrl")] public string? VerificationUrl { get; init; }
    [JsonPropertyName("expiresAt")] public DateTimeOffset ExpiresAt { get; init; }
}

public sealed record AuthPollParams
{
    [JsonPropertyName("flowId")] public string FlowId { get; init; } = string.Empty;
}

public sealed record AuthPollResult
{
    /// <summary>"pending" | "done" | "failed".</summary>
    [JsonPropertyName("state")] public string State { get; init; } = "pending";
    [JsonPropertyName("account")] public string? Account { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }
}
