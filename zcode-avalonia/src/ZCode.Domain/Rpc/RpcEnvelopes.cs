using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

/// <summary>Outgoing JSON-RPC 2.0 request. <c>id</c> is always a string.</summary>
public sealed record RpcRequestEnvelope
{
    [JsonPropertyName("jsonrpc")] public string JsonRpc { get; init; } = "2.0";
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("method")] public string Method { get; init; } = string.Empty;

    /// <summary>Always an object per contract; <c>null</c> only for parameterless methods.</summary>
    [JsonPropertyName("params")] public JsonElement? Params { get; init; }
}

/// <summary>Outgoing JSON-RPC 2.0 notification (used for <c>rpc.flow</c> style messages).</summary>
public sealed record RpcNotificationEnvelope
{
    [JsonPropertyName("jsonrpc")] public string JsonRpc { get; init; } = "2.0";
    [JsonPropertyName("method")] public string Method { get; init; } = string.Empty;
    [JsonPropertyName("params")] public JsonElement? Params { get; init; }
}

/// <summary>
/// Incoming frame. hostd answers requests and pushes notifications; it never sends
/// requests of its own (contract §4.2), so one envelope shape covers both directions.
/// </summary>
public sealed record RpcIncomingEnvelope
{
    [JsonPropertyName("jsonrpc")] public string? JsonRpc { get; init; }
    [JsonPropertyName("id")] public JsonElement? Id { get; init; }
    [JsonPropertyName("method")] public string? Method { get; init; }
    [JsonPropertyName("result")] public JsonElement? Result { get; init; }
    [JsonPropertyName("error")] public RpcError? Error { get; init; }
    [JsonPropertyName("params")] public JsonElement? Params { get; init; }

    [JsonIgnore] public bool IsNotification => Method is not null;
    [JsonIgnore] public bool IsError => Error is not null;
}

/// <summary>Error object, including the stable domain fields in <c>data</c>.</summary>
public sealed record RpcError
{
    [JsonPropertyName("code")] public int Code { get; init; }
    [JsonPropertyName("message")] public string Message { get; init; } = string.Empty;
    [JsonPropertyName("data")] public RpcErrorData? Data { get; init; }
}

public sealed record RpcErrorData
{
    /// <summary>Stable machine-readable code, e.g. <c>agent.starting</c>.</summary>
    [JsonPropertyName("code")] public string? Code { get; init; }
    [JsonPropertyName("retryable")] public bool Retryable { get; init; }
    [JsonPropertyName("retryAfterMs")] public int? RetryAfterMs { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
}

/// <summary>Normalized id key: hostd may echo string or numeric ids.</summary>
public static class RpcId
{
    public static string ToKey(JsonElement? id)
    {
        if (id is not { } value) return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            _ => value.GetRawText(),
        };
    }
}
