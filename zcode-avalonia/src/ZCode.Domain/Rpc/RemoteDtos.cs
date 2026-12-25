using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// `remote.*` — SSH remote workspaces (M6.2). Mirrors `zcode_core::remote::list_hosts` /
// `save_host` / `add_project`; the Rust side validates targets and persists state in
// `<home>/remote-state.json`. Passwords/passphrases never cross this boundary.

public sealed record RemoteHostTargetDto
{
    [JsonPropertyName("host")] public string? Host { get; init; }
    [JsonPropertyName("username")] public string? Username { get; init; }
    [JsonPropertyName("port")] public int? Port { get; init; }
    [JsonPropertyName("sshConfigAlias")] public string? SshConfigAlias { get; init; }
    [JsonPropertyName("privateKeyPath")] public string? PrivateKeyPath { get; init; }
}

public sealed record RemoteRootDto
{
    [JsonPropertyName("rootPath")] public string RootPath { get; init; } = string.Empty;
    [JsonPropertyName("position")] public int Position { get; init; }
    [JsonPropertyName("isPrimary")] public bool IsPrimary { get; init; }
}

public sealed record RemoteHostDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("membershipId")] public string? MembershipId { get; init; }
    [JsonPropertyName("kind")] public string Kind { get; init; } = "ssh";
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("target")] public RemoteHostTargetDto? Target { get; init; }
    [JsonPropertyName("position")] public int Position { get; init; }
    [JsonPropertyName("connectionStatus")] public string ConnectionStatus { get; init; } = "offline";
    [JsonPropertyName("lastConnectionStatus")] public string? LastConnectionStatus { get; init; }

    /// <summary>Best-effort label: display name, alias, then <c>user@host</c>.</summary>
    public string Label => !string.IsNullOrWhiteSpace(DisplayName)
        ? DisplayName!
        : !string.IsNullOrWhiteSpace(Target?.SshConfigAlias)
            ? Target!.SshConfigAlias!
            : !string.IsNullOrWhiteSpace(Target?.Host)
                ? (string.IsNullOrWhiteSpace(Target!.Username)
                    ? Target.Host!
                    : $"{Target.Username}@{Target.Host}")
                : Id;

    public bool Online => string.Equals(ConnectionStatus, "online", StringComparison.Ordinal);
}

public sealed record RemoteProjectEntryDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("hostId")] public string HostId { get; init; } = string.Empty;
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("roots")] public RemoteRootDto[] Roots { get; init; } = [];
    [JsonPropertyName("lastSyncedAt")] public long LastSyncedAt { get; init; }
    [JsonPropertyName("deleted")] public bool Deleted { get; init; }
}

public sealed record RemoteListHostsResult
{
    [JsonPropertyName("hosts")] public RemoteHostDto[] Hosts { get; init; } = [];
    [JsonPropertyName("entries")] public RemoteProjectEntryDto[] Entries { get; init; } = [];
    [JsonPropertyName("autoReconnect")] public bool AutoReconnect { get; init; } = true;
}

public sealed record RemoteSaveHostParams
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("target")] public RemoteHostTargetDto Target { get; init; } = new();
}

public sealed record RemoteHostIdParams
{
    [JsonPropertyName("hostId")] public string HostId { get; init; } = string.Empty;
}

/// <summary>Empty parameters for no-argument <c>remote.*</c> calls (AOT-safe, no anonymous types).</summary>
public sealed record RemoteEmptyParams;

public sealed record RemoteProjectDto
{
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("roots")] public RemoteRootDto[] Roots { get; init; } = [];
}

public sealed record RemoteAddProjectParams
{
    [JsonPropertyName("hostId")] public string HostId { get; init; } = string.Empty;
    [JsonPropertyName("project")] public RemoteProjectDto Project { get; init; } = new();
}

public sealed record RemoteEntryIdParams
{
    [JsonPropertyName("entryId")] public string EntryId { get; init; } = string.Empty;
}

public sealed record RemoteRemoveHostResult
{
    [JsonPropertyName("removed")] public string Removed { get; init; } = string.Empty;
    [JsonPropertyName("hosts")] public RemoteHostDto[] Hosts { get; init; } = [];
}

public sealed record RemoteRemoveProjectResult
{
    [JsonPropertyName("removed")] public string Removed { get; init; } = string.Empty;
}

public sealed record RemoteDisconnectResult
{
    [JsonPropertyName("hostId")] public string HostId { get; init; } = string.Empty;
    [JsonPropertyName("connectionStatus")] public string ConnectionStatus { get; init; } = "offline";
    [JsonPropertyName("alreadyDisconnected")] public bool AlreadyDisconnected { get; init; }
}

public sealed record RemoteAutoReconnectParams
{
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
}

public sealed record RemoteAutoReconnectResult
{
    [JsonPropertyName("autoReconnect")] public bool AutoReconnect { get; init; }
}

/// <summary><c>evt.remote.status</c> payload (a device transitioned online/offline).</summary>
public sealed record RemoteStatusEvent
{
    [JsonPropertyName("profileId")] public string? ProfileId { get; init; }
    [JsonPropertyName("sourceServerId")] public string? SourceServerId { get; init; }
    [JsonPropertyName("state")] public string State { get; init; } = "offline";
    [JsonPropertyName("updatedAt")] public long UpdatedAt { get; init; }
}

/// <summary><c>evt.remote.closed</c> payload (this process released a tunnel).</summary>
public sealed record RemoteClosedEvent
{
    [JsonPropertyName("remoteSessionId")] public string RemoteSessionId { get; init; } = string.Empty;
    [JsonPropertyName("reason")] public string Reason { get; init; } = string.Empty;
}
