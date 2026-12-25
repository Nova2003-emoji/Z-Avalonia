using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// M6.3 composer completion: `commands.query` and `mentions.query`.
// Mirrors crates/zcode-hostd/src/methods/composer.rs. `commands.query` has two shapes:
//  * status probe  — `commands` keys forwarded verbatim to the agent's `v4/commands/query`;
//  * catalog read  — no `commands` key, answered from the session's own `slashCommands`.

public sealed record CommandKeyDto
{
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("commandId")] public string CommandId { get; init; } = string.Empty;
}

public sealed record CommandsQueryParams
{
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("query")] public string? Query { get; init; }
    [JsonPropertyName("limit")] public int? Limit { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }

    /// <summary>Status keys. When present the request is forwarded, not served from the catalog.</summary>
    [JsonPropertyName("commands")] public CommandKeyDto[]? Commands { get; init; }

    /// <summary>Global-only latency probe (`clock:true`); the agent rejects it with a session key.</summary>
    [JsonPropertyName("clock")] public bool? Clock { get; init; }
}

public sealed record CommandQueryTurnDto
{
    [JsonPropertyName("turnId")] public string TurnId { get; init; } = string.Empty;
    [JsonPropertyName("state")] public string State { get; init; } = string.Empty;
}

public sealed record CommandQueryItemDto
{
    [JsonPropertyName("key")] public CommandKeyDto? Key { get; init; }

    /// <summary>Command ACK object, or the literal string <c>"unknown"</c>.</summary>
    [JsonPropertyName("result")] public System.Text.Json.JsonElement Result { get; init; }

    [JsonPropertyName("turn")] public CommandQueryTurnDto? Turn { get; init; }
}

/// <summary>One `/` catalog entry (the agent's <c>snapshot.slashCommands</c> item).</summary>
public sealed record SlashCommandDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("inputHint")] public string? InputHint { get; init; }
    [JsonPropertyName("source")] public string? Source { get; init; }
}

public sealed record CommandsQueryResult
{
    /// <summary><c>agent</c> for forwarded status probes, <c>snapshot</c> for the catalog.</summary>
    [JsonPropertyName("source")] public string Source { get; init; } = "snapshot";

    [JsonPropertyName("results")] public CommandQueryItemDto[] Results { get; init; } = [];

    [JsonPropertyName("commands")] public SlashCommandDto[] Commands { get; init; } = [];

    [JsonPropertyName("clock")] public System.Text.Json.JsonElement Clock { get; init; }

    /// <summary>False when the session has not delivered a conversation snapshot yet.</summary>
    [JsonPropertyName("cached")] public bool Cached { get; init; }
}

public sealed record MentionsQueryParams
{
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("query")] public string? Query { get; init; }
    [JsonPropertyName("limit")] public int? Limit { get; init; }

    /// <summary>Narrow to one plugin tool (<c>plugins/mentionItems</c>); both are required together.</summary>
    [JsonPropertyName("pluginId")] public string? PluginId { get; init; }
    [JsonPropertyName("tool")] public string? Tool { get; init; }
}

public sealed record MentionItemDto
{
    /// <summary><c>file</c> | <c>skill</c> | <c>plugin</c> | <c>pluginItem</c>.</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "file";
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("label")] public string Label { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("insertText")] public string? InsertText { get; init; }
    [JsonPropertyName("source")] public string? Source { get; init; }
}

public sealed record MentionSourceCountsDto
{
    [JsonPropertyName("files")] public int Files { get; init; }
    [JsonPropertyName("skills")] public int Skills { get; init; }
    [JsonPropertyName("plugins")] public int Plugins { get; init; }
    [JsonPropertyName("pluginItems")] public int PluginItems { get; init; }
}

public sealed record MentionsQueryResult
{
    [JsonPropertyName("items")] public MentionItemDto[] Items { get; init; } = [];
    [JsonPropertyName("sources")] public MentionSourceCountsDto Sources { get; init; } = new();
    [JsonPropertyName("warnings")] public string[] Warnings { get; init; } = [];
}
