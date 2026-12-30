namespace ZCode.Domain.Models;

/// <summary>Network bind scope for the local zero-dependency Web Remote server.</summary>
public enum WebRemoteBindMode
{
    /// <summary>Bind only to 127.0.0.1 (local machine / SSH tunnel).</summary>
    Loopback = 0,

    /// <summary>Bind only to a detected local Tailscale CGNAT (100.64.0.0/10) IPv4 address.</summary>
    Tailscale = 1,

    /// <summary>Bind to 0.0.0.0 (reachable from local LAN and Tailscale interfaces).</summary>
    LanAll = 2,
}

public static class WebRemoteBindModes
{
    public const string Loopback = "loopback";
    public const string Tailscale = "tailscale";
    public const string LanAll = "lan_all";

    public static string ToWireValue(WebRemoteBindMode mode) => mode switch
    {
        WebRemoteBindMode.Tailscale => Tailscale,
        WebRemoteBindMode.LanAll => LanAll,
        _ => Loopback,
    };

    public static WebRemoteBindMode Parse(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            Tailscale => WebRemoteBindMode.Tailscale,
            LanAll or "lan" or "all" => WebRemoteBindMode.LanAll,
            _ => WebRemoteBindMode.Loopback,
        };
}

/// <summary>Non-secret persisted configuration for the local Web Remote server (<c>web-remote.json</c>).</summary>
public sealed record WebRemoteConfigState
{
    public const int DefaultPort = 18420;
    public const int MinPort = 1024;
    public const int MaxPort = 65535;

    public int Version { get; init; } = 1;

    /// <summary>Strictly OFF by default: zero sockets bound and zero background loops when false.</summary>
    public bool Enabled { get; init; }

    public string BindMode { get; init; } = WebRemoteBindModes.Loopback;

    public int Port { get; init; } = DefaultPort;
}

/// <summary>Persisted secret token envelope (<c>web-remote.secrets.json</c>, 0600 on POSIX / DPAPI on Windows).</summary>
public sealed record WebRemoteSecretState
{
    public int Version { get; init; } = 1;

    public string? AccessToken { get; init; }
}

/// <summary>One locally detected access endpoint shown to the desktop user.</summary>
public sealed record WebRemoteEndpointInfo(
    string Label,
    string Kind,
    string Url,
    string PairingUrl,
    string IpAddress);

// ── HTTP API & SSE DTOs (all source-generated in ZCodeJsonContext) ───────────────────────

public sealed record WebRemoteHealthDto
{
    public bool Ok { get; init; } = true;
    public string App { get; init; } = "ZCode Avalonia";
}

public sealed record WebRemoteErrorDto
{
    public string Error { get; init; } = string.Empty;
    public string? Code { get; init; }
}

public sealed record WebRemoteAuthLoginRequest
{
    public string? Token { get; init; }
}

public sealed record WebRemoteAuthStatusDto
{
    public bool Authenticated { get; init; }
    public string? Message { get; init; }
}

public sealed record WebRemoteProjectDto
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string PrimaryRoot { get; init; } = string.Empty;
    public string? Icon { get; init; }
}

public sealed record WebRemoteSessionSummaryDto
{
    public string SessionId { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Phase { get; init; } = "idle";
    public DateTimeOffset? UpdatedAt { get; init; }
    public bool IsActive { get; init; }
    public bool IsStreaming { get; init; }
    public string? Model { get; init; }
    public string? Mode { get; init; }
}

public sealed record WebRemotePermissionOptionDto
{
    public string OptionId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string? Description { get; init; }
}

public sealed record WebRemotePendingPermissionDto
{
    public string RequestId { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string Kind { get; init; } = "permission";
    public string? ToolName { get; init; }
    public string? RiskLevel { get; init; }
    public string? Question { get; init; }
    public string? Detail { get; init; }
    public WebRemotePermissionOptionDto[] Options { get; init; } = [];
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed record WebRemoteStateDto
{
    public string App { get; init; } = "ZCode Avalonia";
    public bool Connected { get; init; }
    public string? ActiveSessionId { get; init; }
    public bool IsStreaming { get; init; }
    public WebRemoteProjectDto[] Projects { get; init; } = [];
    public WebRemoteSessionSummaryDto[] Sessions { get; init; } = [];
    public WebRemotePendingPermissionDto[] PendingPermissions { get; init; } = [];
}

public sealed record WebRemoteMessageDto
{
    public string PartId { get; init; } = string.Empty;
    public string Role { get; init; } = "assistant";
    public string Kind { get; init; } = "text";
    public string Text { get; init; } = string.Empty;
    public string? ToolName { get; init; }
    public bool IsStreaming { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}

public sealed record WebRemoteMessagesResponseDto
{
    public string SessionId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public bool IsStreaming { get; init; }
    public string? Model { get; init; }
    public string? Mode { get; init; }
    public WebRemoteMessageDto[] Messages { get; init; } = [];
}

public sealed record WebRemoteSendRequestDto
{
    public string? Text { get; init; }
}

public sealed record WebRemoteSendResponseDto
{
    public bool Accepted { get; init; }
    public string TurnId { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
}

public sealed record WebRemoteInterruptResponseDto
{
    public bool Interrupted { get; init; }
    public string SessionId { get; init; } = string.Empty;
}

public sealed record WebRemotePermissionRespondRequestDto
{
    public string? Decision { get; init; }
}

public sealed record WebRemotePermissionRespondResponseDto
{
    public bool Resolved { get; init; }
    public string RequestId { get; init; } = string.Empty;
    public string OptionId { get; init; } = string.Empty;
}

public sealed record WebRemoteSseEventDto
{
    public string Type { get; init; } = "state_changed";
    public string? SessionId { get; init; }
    public string? PartId { get; init; }
    public string? Role { get; init; }
    public string? Kind { get; init; }
    public string? Delta { get; init; }
    public string? Text { get; init; }
    public string? ToolName { get; init; }
    public bool? IsFinal { get; init; }
    public bool? IsStreaming { get; init; }
    public string? Title { get; init; }
    public WebRemotePendingPermissionDto? PendingPermission { get; init; }
    public string? ResolvedRequestId { get; init; }
    public string? Decision { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}
