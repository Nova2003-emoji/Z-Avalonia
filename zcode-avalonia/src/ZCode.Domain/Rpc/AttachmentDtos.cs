using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

/// <summary>
/// <c>attachment.upload</c>: exactly one of <see cref="FilePath"/> or
/// <see cref="ContentBase64"/>. hostd validates the file, computes a SHA-256 checksum and stages
/// the bytes through the agent's begin/chunk/commit transaction (384 KiB chunks, 20 MiB cap).
/// </summary>
public sealed record AttachmentUploadParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("filePath")] public string? FilePath { get; init; }
    [JsonPropertyName("contentBase64")] public string? ContentBase64 { get; init; }
    [JsonPropertyName("fileName")] public string? FileName { get; init; }
    [JsonPropertyName("mime")] public string? Mime { get; init; }
}

public sealed record AttachmentUploadResult
{
    [JsonPropertyName("ref")] public string Ref { get; init; } = string.Empty;
    [JsonPropertyName("uploadId")] public string UploadId { get; init; } = string.Empty;
    [JsonPropertyName("fileName")] public string FileName { get; init; } = string.Empty;
    [JsonPropertyName("mime")] public string Mime { get; init; } = string.Empty;
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; init; }
    [JsonPropertyName("chunks")] public int Chunks { get; init; }
    [JsonPropertyName("checksum")] public string Checksum { get; init; } = string.Empty;
    [JsonPropertyName("alreadyCommitted")] public bool AlreadyCommitted { get; init; }

    public AttachmentRefDto ToRef() => new()
    {
        Ref = Ref,
        FileName = FileName,
        Mime = Mime,
        Bytes = TotalBytes,
        SourceKind = "file",
    };
}

public sealed record AttachmentReadParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("ref")] public string Ref { get; init; } = string.Empty;
    [JsonPropertyName("target")] public AttachmentRowTarget? Target { get; init; }
    [JsonPropertyName("attachmentIndex")] public int? AttachmentIndex { get; init; }
    [JsonPropertyName("offset")] public long Offset { get; init; }
    [JsonPropertyName("limit")] public long Limit { get; init; } = 64 * 1024;
}

public sealed record AttachmentRowTarget
{
    [JsonPropertyName("rowId")] public long RowId { get; init; }
    [JsonPropertyName("entityId")] public string EntityId { get; init; } = string.Empty;
}

public sealed record AttachmentReadResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("ref")] public string Ref { get; init; } = string.Empty;
    [JsonPropertyName("dataBase64")] public string DataBase64 { get; init; } = string.Empty;
    [JsonPropertyName("mediaType")] public string MediaType { get; init; } = string.Empty;
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; init; }
    [JsonPropertyName("nextOffset")] public long? NextOffset { get; init; }
}

public sealed record AttachmentStatParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("ref")] public string Ref { get; init; } = string.Empty;
    [JsonPropertyName("target")] public AttachmentRowTarget? Target { get; init; }
    [JsonPropertyName("attachmentIndex")] public int? AttachmentIndex { get; init; }
}

public sealed record AttachmentStatResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("ref")] public string Ref { get; init; } = string.Empty;
    [JsonPropertyName("mediaType")] public string MediaType { get; init; } = string.Empty;
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; init; }
    [JsonPropertyName("mtimeMs")] public long? MtimeMs { get; init; }
}
