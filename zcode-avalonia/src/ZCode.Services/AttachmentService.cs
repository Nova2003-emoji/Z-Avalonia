using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Attachment transport over Domain RPC v1. Uploads are transactional on the agent side: hostd
/// stages chunks through <c>v4/attachment/{begin,chunk,commit}</c> and aborts on any failure. The
/// UI only ever holds the returned committed ref, never the bytes.
/// </summary>
public interface IAttachmentService
{
    Task<AttachmentUploadResult> UploadFileAsync(string sessionId, string filePath, CancellationToken ct = default);

    Task<AttachmentReadResult> ReadAsync(string sessionId, string reference, long offset = 0,
        long limit = 64 * 1024, AttachmentRowTarget? target = null, int? attachmentIndex = null,
        CancellationToken ct = default);

    Task<AttachmentStatResult> StatAsync(string sessionId, string reference,
        AttachmentRowTarget? target = null, int? attachmentIndex = null, CancellationToken ct = default);
}

public sealed class RpcAttachmentService : IAttachmentService
{
    private readonly RpcClient _rpc;

    public RpcAttachmentService(RpcClient rpc)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
    }

    public async Task<AttachmentUploadResult> UploadFileAsync(string sessionId, string filePath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        var parameters = ZCodeJson.SerializeToElement(new AttachmentUploadParams
        {
            SessionId = sessionId,
            FilePath = filePath,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.AttachmentUpload,
            parameters,
            ZCodeJson.Info<AttachmentUploadResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<AttachmentReadResult> ReadAsync(string sessionId, string reference,
        long offset = 0, long limit = 64 * 1024, AttachmentRowTarget? target = null,
        int? attachmentIndex = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(reference);

        var parameters = ZCodeJson.SerializeToElement(new AttachmentReadParams
        {
            SessionId = sessionId,
            Ref = reference,
            Offset = offset,
            Limit = limit,
            Target = target,
            AttachmentIndex = attachmentIndex,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.AttachmentRead,
            parameters,
            ZCodeJson.Info<AttachmentReadResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<AttachmentStatResult> StatAsync(string sessionId, string reference,
        AttachmentRowTarget? target = null, int? attachmentIndex = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(reference);

        var parameters = ZCodeJson.SerializeToElement(new AttachmentStatParams
        {
            SessionId = sessionId,
            Ref = reference,
            Target = target,
            AttachmentIndex = attachmentIndex,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.AttachmentStat,
            parameters,
            ZCodeJson.Info<AttachmentStatResult>(),
            ct: ct).ConfigureAwait(false);
    }
}
