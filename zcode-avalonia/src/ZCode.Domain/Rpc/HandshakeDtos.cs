using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

/// <summary><c>host.hello</c> request (contract §4.2).</summary>
public sealed record HelloParams
{
    [JsonPropertyName("protocol")] public string Protocol { get; init; } = DomainProtocol.Name;
    [JsonPropertyName("client")] public ClientInfo Client { get; init; } = new();
    [JsonPropertyName("capabilities")] public string[] Capabilities { get; init; } = [];
}

public sealed record ClientInfo
{
    [JsonPropertyName("name")] public string Name { get; init; } = "ZCode.Avalonia";
    [JsonPropertyName("version")] public string Version { get; init; } = DomainProtocol.ProductVersion;
}

/// <summary><c>host.hello</c> response.</summary>
public sealed record HelloResult
{
    [JsonPropertyName("protocol")] public string Protocol { get; init; } = DomainProtocol.Name;
    [JsonPropertyName("hostd")] public string Hostd { get; init; } = "0.0.0";
    [JsonPropertyName("pid")] public int Pid { get; init; }
    [JsonPropertyName("agent")] public AgentStateDto Agent { get; init; } = new();
    [JsonPropertyName("limits")] public HostLimits Limits { get; init; } = new();
    [JsonPropertyName("capabilities")] public string[] Capabilities { get; init; } = [];
}

public sealed record AgentStateDto
{
    [JsonPropertyName("state")] public string State { get; init; } = "cold";
    [JsonPropertyName("pid")] public int? Pid { get; init; }
    [JsonPropertyName("rssMb")] public double? RssMb { get; init; }
    [JsonPropertyName("workspaces")] public int Workspaces { get; init; }
    [JsonPropertyName("lastError")] public string? LastError { get; init; }
}

public sealed record HostLimits
{
    [JsonPropertyName("maxFrameBytes")] public int MaxFrameBytes { get; init; } = DomainProtocol.MaxFrameBytes;
    [JsonPropertyName("ptyChunkBytes")] public int PtyChunkBytes { get; init; } = DomainProtocol.DefaultPtyChunkBytes;
    [JsonPropertyName("eventBuffer")] public int EventBuffer { get; init; } = DomainProtocol.DefaultEventBuffer;
}

public sealed record PingParams
{
    [JsonPropertyName("echo")] public string? Echo { get; init; }
}

public sealed record PingResult
{
    [JsonPropertyName("pong")] public bool Pong { get; init; } = true;
    [JsonPropertyName("echo")] public string? Echo { get; init; }
    [JsonPropertyName("serverTimeMs")] public long ServerTimeMs { get; init; }
}

public sealed record ShutdownParams
{
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("deadlineMs")] public int? DeadlineMs { get; init; }
}

public sealed record AppInfoResult
{
    [JsonPropertyName("name")] public string Name { get; init; } = "zcode-host";
    [JsonPropertyName("version")] public string Version { get; init; } = "0.0.0";
    [JsonPropertyName("platform")] public string Platform { get; init; } = "unknown";
}

/// <summary>Common empty ack (<c>{ "ok": true }</c>).</summary>
public sealed record AckResult
{
    [JsonPropertyName("ok")] public bool Ok { get; init; } = true;
}

public sealed record MetricsProcessDto
{
    [JsonPropertyName("pid")] public int Pid { get; init; }
    [JsonPropertyName("rssMb")] public double? RssMb { get; init; }
    [JsonPropertyName("privateMb")] public double? PrivateMb { get; init; }
    [JsonPropertyName("threads")] public long? Threads { get; init; }
    [JsonPropertyName("uptimeMs")] public long UptimeMs { get; init; }
}

/// <summary><c>host.metrics</c> result (hostd process + agent snapshot).</summary>
public sealed record MetricsResult
{
    [JsonPropertyName("hostd")] public MetricsProcessDto Hostd { get; init; } = new();
    [JsonPropertyName("agent")] public AgentStateDto Agent { get; init; } = new();
}
