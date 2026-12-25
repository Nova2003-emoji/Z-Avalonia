using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

/// <summary><c>evt.interaction.requested</c> — permission / userInput / plan (§4.6).</summary>
public sealed record InteractionRequestedParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("epoch")] public string Epoch { get; init; } = string.Empty;
    [JsonPropertyName("seq")] public long Seq { get; init; }

    /// <summary>v4 <c>interactionId</c>: the id <c>interaction.resolve</c> must echo.</summary>
    [JsonPropertyName("interactionId")] public string InteractionId { get; init; } = string.Empty;
    [JsonPropertyName("requestId")] public string RequestId { get; init; } = string.Empty;

    /// <summary>"permission" | "userInput" | "plan".</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "permission";
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("toolName")] public string? ToolName { get; init; }
    [JsonPropertyName("riskLevel")] public string? RiskLevel { get; init; }
    [JsonPropertyName("question")] public string? Question { get; init; }
    [JsonPropertyName("options")] public InteractionOptionDto[] Options { get; init; } = [];

    /// <summary>AskUserQuestion questions (<c>[{questionId, question, options[], multiSelect}]</c>).</summary>
    [JsonPropertyName("questions")] public InteractionQuestionDto[]? Questions { get; init; }
    [JsonPropertyName("expiresAt")] public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>The raw agent payload; keeps fields this client does not model yet.</summary>
    [JsonPropertyName("payload")] public JsonElement? Payload { get; init; }
}

public sealed record InteractionOptionDto
{
    [JsonPropertyName("optionId")] public string OptionId { get; init; } = string.Empty;

    /// <summary>The agent sends <c>name</c>; older mock payloads used <c>label</c>.</summary>
    [JsonPropertyName("label")] public string? Label { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }

    /// <summary>"allow_once" | "allow_session" | "deny" | "choice".</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "choice";
    [JsonPropertyName("description")] public string? Description { get; init; }
}

public sealed record InteractionQuestionDto
{
    [JsonPropertyName("questionId")] public string QuestionId { get; init; } = string.Empty;
    [JsonPropertyName("question")] public string? Question { get; init; }
    [JsonPropertyName("header")] public string? Header { get; init; }
    [JsonPropertyName("multiSelect")] public bool MultiSelect { get; init; }
    [JsonPropertyName("options")] public InteractionOptionDto[] Options { get; init; } = [];
}

public sealed record InteractionResolvedParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("interactionId")] public string? InteractionId { get; init; }
    [JsonPropertyName("requestId")] public string RequestId { get; init; } = string.Empty;
    [JsonPropertyName("decision")] public string? Decision { get; init; }
    [JsonPropertyName("optionId")] public string? OptionId { get; init; }
    [JsonPropertyName("by")] public string? By { get; init; }
}

/// <summary>
/// <c>interaction.resolve</c> — canonical Domain RPC v1 shape:
/// <c>{interactionId, answer:{optionId|freeText|action|content}}</c>.
/// </summary>
public sealed record InteractionResolveParams
{
    [JsonPropertyName("interactionId")] public string InteractionId { get; init; } = string.Empty;
    [JsonPropertyName("answer")] public InteractionAnswerDto Answer { get; init; } = new();
}

public sealed record InteractionAnswerDto
{
    [JsonPropertyName("optionId")] public string? OptionId { get; init; }
    [JsonPropertyName("freeText")] public string? FreeText { get; init; }

    /// <summary>"accept" | "decline" | "cancel" (plan approval / elicitation).</summary>
    [JsonPropertyName("action")] public string? Action { get; init; }

    /// <summary>AskUserQuestion answers keyed by <c>questionId</c>.</summary>
    [JsonPropertyName("content")] public Dictionary<string, string>? Content { get; init; }
}

public sealed record InteractionCancelParams
{
    [JsonPropertyName("interactionId")] public string InteractionId { get; init; } = string.Empty;
    [JsonPropertyName("reason")] public string? Reason { get; init; }
}
