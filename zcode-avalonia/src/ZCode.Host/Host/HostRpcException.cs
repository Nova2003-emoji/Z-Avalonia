using ZCode.Domain.Rpc;

namespace ZCode.Host.Host;

/// <summary>
/// Domain-specific JSON-RPC error codes matching <c>zcode_rpc::error_codes</c> 1:1.
/// </summary>
public static class HostErrorCodes
{
    public const int ParseError = RpcErrorCodes.ParseError;
    public const int InvalidRequest = RpcErrorCodes.InvalidRequest;
    public const int MethodNotFound = RpcErrorCodes.MethodNotFound;
    public const int InvalidParams = RpcErrorCodes.InvalidParams;
    public const int InternalError = RpcErrorCodes.InternalError;

    public const int AgentUnavailable = -32010;
    public const int AgentRejected = -32011;
    public const int StorageError = -32020;
    public const int AuthError = -32030;
    public const int GitError = -32040;
    public const int WorktreeError = -32050;
    public const int PtyError = -32060;
    public const int FsError = -32070;
    public const int ProviderError = -32080;
    public const int McpError = -32090;
    public const int SkillsError = -32100;
    public const int SubagentError = -32110;
    public const int TaskGroupError = -32120;
    public const int AttachmentError = -32130;
    public const int AutomationError = -32140;
    public const int OffPeakError = -32150;
    public const int RemoteError = -32160;
    public const int MemoryError = -32170;
    public const int WorkflowError = -32180;
    public const int SystemError = -32190;
    public const int DiagnosticsError = -32200;
}

/// <summary>
/// Structured RPC failure thrown by in-process handlers and translated into a JSON-RPC error frame.
/// </summary>
public sealed class HostRpcException : Exception
{
    public HostRpcException(
        int code,
        string message,
        string? domainCode = null,
        bool retryable = false,
        int? retryAfterMs = null)
        : base(message)
    {
        Code = code;
        DomainCode = domainCode;
        Retryable = retryable;
        RetryAfterMs = retryAfterMs;
    }

    public int Code { get; }
    public string? DomainCode { get; }
    public bool Retryable { get; }
    public int? RetryAfterMs { get; }

    public RpcError ToRpcError() => new()
    {
        Code = Code,
        Message = Message,
        Data = DomainCode is null
            ? null
            : new RpcErrorData
            {
                Code = DomainCode,
                Retryable = Retryable,
                RetryAfterMs = RetryAfterMs,
            },
    };

    public static HostRpcException InvalidParams(string message) =>
        new(HostErrorCodes.InvalidParams, message);

    public static HostRpcException MethodNotFound(string method) =>
        new(HostErrorCodes.MethodNotFound, $"method not found: {method}", DomainErrorCodes.MethodNotFound);

    public static HostRpcException StorageError(string message) =>
        new(HostErrorCodes.StorageError, message, "storage.error", retryable: false);

    public static HostRpcException TaskGroupError(string message) =>
        new(HostErrorCodes.TaskGroupError, message, "task.group.error", retryable: false);

    public static HostRpcException SystemError(string domainCode, string message) =>
        new(HostErrorCodes.SystemError, message, domainCode, retryable: false);

    public static HostRpcException DiagnosticsError(string domainCode, string message) =>
        new(HostErrorCodes.DiagnosticsError, message, domainCode, retryable: false);

    public static HostRpcException AgentUnavailable(string message, int retryAfterMs = 500) =>
        new(HostErrorCodes.AgentUnavailable, message, "agent.unavailable", retryable: true, retryAfterMs: retryAfterMs);

    public static HostRpcException AgentError(string message)
    {
        var lower = message.ToLowerInvariant();
        bool unavailable = lower.Contains("timeout", StringComparison.Ordinal)
            || lower.Contains("closed", StringComparison.Ordinal)
            || lower.Contains("unavailable", StringComparison.Ordinal)
            || lower.Contains("not ready", StringComparison.Ordinal);
        return unavailable
            ? new(HostErrorCodes.AgentUnavailable, message, "agent.unavailable", retryable: true, retryAfterMs: 500)
            : new(HostErrorCodes.AgentUnavailable, message, "agent.error", retryable: false);
    }

    public static HostRpcException AgentRejected(string message, string? reasonCode = null, bool retryable = false) =>
        new(HostErrorCodes.AgentRejected, message, string.IsNullOrWhiteSpace(reasonCode) ? "agent.command.rejected" : reasonCode, retryable: retryable);

    public static HostRpcException AttachmentError(string stage, string message) =>
        new(HostErrorCodes.AttachmentError, $"attachment.{stage}: {message}", "attachment.error", retryable: false);

    public static HostRpcException InternalError(string message) =>
        new(HostErrorCodes.InternalError, message, "internal.error", retryable: false);
}
