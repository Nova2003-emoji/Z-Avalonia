using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// `pty.*` — the client never spawns a shell. Every byte goes through hostd's PTY.

public sealed record PtyOpenParams
{
    [JsonPropertyName("cwd")] public string? Cwd { get; init; }
    [JsonPropertyName("cols")] public int Cols { get; init; } = 120;
    [JsonPropertyName("rows")] public int Rows { get; init; } = 32;
}

public sealed record PtyOpenResult
{
    [JsonPropertyName("ptyId")] public string PtyId { get; init; } = string.Empty;
    [JsonPropertyName("shell")] public string Shell { get; init; } = string.Empty;
    [JsonPropertyName("cols")] public int Cols { get; init; }
    [JsonPropertyName("rows")] public int Rows { get; init; }
    [JsonPropertyName("cwd")] public string Cwd { get; init; } = string.Empty;
}

public sealed record PtyWriteParams
{
    [JsonPropertyName("ptyId")] public string PtyId { get; init; } = string.Empty;
    [JsonPropertyName("data")] public string Data { get; init; } = string.Empty;
}

public sealed record PtyResizeParams
{
    [JsonPropertyName("ptyId")] public string PtyId { get; init; } = string.Empty;
    [JsonPropertyName("cols")] public int Cols { get; init; }
    [JsonPropertyName("rows")] public int Rows { get; init; }
}

public sealed record PtyCloseParams
{
    [JsonPropertyName("ptyId")] public string PtyId { get; init; } = string.Empty;
}

public sealed record PtyWriteResult
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("bytes")] public int Bytes { get; init; }
}

public sealed record PtyCloseResult
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("closed")] public bool Closed { get; init; }
}
