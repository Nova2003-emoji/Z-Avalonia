using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// `setting.*` / `provider.*` — mirror `zcode_rpc::Setting*` / `Provider*`
// (crates/zcode-rpc/src/lib.rs). The settings object is open-ended (owned by the official
// agent), so it travels as a `JsonElement`; every provider shape is typed.

public sealed record SettingGetParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record SettingResult
{
    [JsonPropertyName("settings")] public JsonElement Settings { get; init; }
    [JsonPropertyName("revision")] public long Revision { get; init; }
}

public sealed record SettingUpdateParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("patch")] public Dictionary<string, JsonElement> Patch { get; init; } = [];
}

public sealed record UserInstructionsParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record UserInstructionsResult
{
    [JsonPropertyName("content")] public string Content { get; init; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("exists")] public bool Exists { get; init; }
}

public sealed record SaveUserInstructionsParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("content")] public string Content { get; init; } = string.Empty;
}

public sealed record ProviderListParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record ProviderModelDto
{
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;
    [JsonPropertyName("displayName")] public string DisplayName { get; init; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
    [JsonPropertyName("contextWindow")] public long ContextWindow { get; init; }
    [JsonPropertyName("supportsVision")] public bool SupportsVision { get; init; }
    [JsonPropertyName("matchedSmartConfig")] public bool MatchedSmartConfig { get; init; }
    /// <summary><c>"builtin"</c> | <c>"models.dev"</c> | <c>null</c>.</summary>
    [JsonPropertyName("configSource")] public string? ConfigSource { get; init; }
    /// <summary>Effective output token cap (saved rule, else smart config); null when unknown.</summary>
    [JsonPropertyName("maxOutputTokens")] public long? MaxOutputTokens { get; init; }
    /// <summary>Reasoning levels the model accepts (<c>disabled/low/high/max</c>); null when not a reasoning model.</summary>
    [JsonPropertyName("reasoningLevels")] public string[]? ReasoningLevels { get; init; }
    [JsonPropertyName("supportsPdf")] public bool SupportsPdf { get; init; }
    [JsonPropertyName("supportsAudio")] public bool SupportsAudio { get; init; }
    [JsonPropertyName("supportsVideo")] public bool SupportsVideo { get; init; }
    [JsonPropertyName("supportsToolCall")] public bool SupportsToolCall { get; init; }
    [JsonPropertyName("supportsJsonSchemaOutput")] public bool SupportsJsonSchemaOutput { get; init; }
    [JsonPropertyName("supportsNativeWebSearch")] public bool SupportsNativeWebSearch { get; init; }
    [JsonPropertyName("supportsMidConversationSystem")] public bool SupportsMidConversationSystem { get; init; }
}

public sealed record ProviderDto
{
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
    [JsonPropertyName("providerName")] public string ProviderName { get; init; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("baseUrl")] public string BaseUrl { get; init; } = string.Empty;
    [JsonPropertyName("apiType")] public string ApiType { get; init; } = "openai-chat-completions";
    [JsonPropertyName("hasApiKey")] public bool HasApiKey { get; init; }
    [JsonPropertyName("models")] public ProviderModelDto[] Models { get; init; } = [];
}

public sealed record ProviderListResult
{
    [JsonPropertyName("providers")] public ProviderDto[] Providers { get; init; } = [];
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("defaultProviderId")] public string? DefaultProviderId { get; init; }
}

/// <summary>
/// One <c>models[]</c> element of <c>provider.save</c>. Every capability beyond <see cref="ModelId"/>
/// is optional and patched partially: a null field leaves the saved model rule untouched.
/// </summary>
public sealed record ProviderModelInput
{
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;
    [JsonPropertyName("contextWindow")] public long? ContextWindow { get; init; }
    [JsonPropertyName("supportsVision")] public bool? SupportsVision { get; init; }
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("maxOutputTokens")] public long? MaxOutputTokens { get; init; }
    [JsonPropertyName("reasoningLevels")] public string[]? ReasoningLevels { get; init; }
    [JsonPropertyName("supportsPdf")] public bool? SupportsPdf { get; init; }
    [JsonPropertyName("supportsAudio")] public bool? SupportsAudio { get; init; }
    [JsonPropertyName("supportsVideo")] public bool? SupportsVideo { get; init; }
    [JsonPropertyName("supportsToolCall")] public bool? SupportsToolCall { get; init; }
    [JsonPropertyName("supportsJsonSchemaOutput")] public bool? SupportsJsonSchemaOutput { get; init; }
    [JsonPropertyName("supportsNativeWebSearch")] public bool? SupportsNativeWebSearch { get; init; }
    [JsonPropertyName("supportsMidConversationSystem")] public bool? SupportsMidConversationSystem { get; init; }
}

public sealed record ProviderSaveParams
{
    [JsonPropertyName("providerId")] public string? ProviderId { get; init; }
    [JsonPropertyName("providerName")] public string ProviderName { get; init; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
    [JsonPropertyName("baseUrl")] public string BaseUrl { get; init; } = string.Empty;
    [JsonPropertyName("apiType")] public string ApiType { get; init; } = "openai-chat-completions";
    /// <summary>Plaintext key; hostd seals it with credsec and never stores it verbatim.</summary>
    [JsonPropertyName("apiKey")] public string? ApiKey { get; init; }
    [JsonPropertyName("clearApiKey")] public bool ClearApiKey { get; init; }
    [JsonPropertyName("models")] public ProviderModelInput[] Models { get; init; } = [];
}

public sealed record ProviderSaveResult
{
    [JsonPropertyName("provider")] public ProviderDto Provider { get; init; } = new();
    [JsonPropertyName("revision")] public long Revision { get; init; }
}

public sealed record ProviderDeleteParams
{
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
}

public sealed record ProviderDeleteResult
{
    [JsonPropertyName("deleted")] public string Deleted { get; init; } = string.Empty;
    [JsonPropertyName("revision")] public long Revision { get; init; }
}

public sealed record ProviderSetEnabledParams
{
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
}

public sealed record ProviderSetEnabledResult
{
    [JsonPropertyName("provider")] public ProviderDto Provider { get; init; } = new();
    [JsonPropertyName("revision")] public long Revision { get; init; }
}

public sealed record ProviderTestParams
{
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
    [JsonPropertyName("modelId")] public string? ModelId { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record ProviderTestResult
{
    [JsonPropertyName("success")] public bool Success { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
}
