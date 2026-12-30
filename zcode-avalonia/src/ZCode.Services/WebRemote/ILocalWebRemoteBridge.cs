using ZCode.Domain.Models;

namespace ZCode.Services.WebRemote;

/// <summary>
/// Decoupled bridge between the pure-.NET <see cref="LocalWebRemoteServer"/> and the live desktop
/// host/ViewModel session &amp; permission state. Keeps <c>ZCode.Services</c> free of ViewModel
/// dependencies and makes the HTTP/SSE server trivially testable with in-memory fakes.
/// </summary>
public interface ILocalWebRemoteBridge
{
    /// <summary>Raised whenever live session deltas, status changes, or permission prompts occur.</summary>
    event Action<WebRemoteSseEventDto>? EventRaised;

    Task<WebRemoteStateDto> GetStateAsync(CancellationToken ct = default);

    Task<WebRemoteMessagesResponseDto?> GetSessionMessagesAsync(
        string sessionId,
        int limit = 100,
        CancellationToken ct = default);

    Task<WebRemoteSendResponseDto> SendMessageAsync(
        string sessionId,
        string text,
        CancellationToken ct = default);

    Task<WebRemoteInterruptResponseDto> InterruptSessionAsync(
        string sessionId,
        CancellationToken ct = default);

    Task<WebRemotePermissionRespondResponseDto> RespondPermissionAsync(
        string requestId,
        string decision,
        CancellationToken ct = default);
}
