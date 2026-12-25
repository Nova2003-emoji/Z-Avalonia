using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Cross-platform "open in editor / file manager" (M6.4). hostd detects VS Code, Cursor and
/// Windsurf on PATH and validates/canonicalises every path before spawning an argument vector.
/// </summary>
public interface ISystemEditorsService
{
    Task<SystemEditorsResult> ListEditorsAsync(CancellationToken ct = default);

    Task<SystemOpenResult> OpenInEditorAsync(string editor, string path,
        CancellationToken ct = default);

    Task<SystemOpenResult> OpenInFileManagerAsync(string path, CancellationToken ct = default);
}

public sealed class RpcSystemEditorsService(RpcClient rpc) : ISystemEditorsService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public Task<SystemEditorsResult> ListEditorsAsync(CancellationToken ct = default) =>
        _rpc.RequestAsync(
            DomainProtocol.Methods.SystemEditors,
            null,
            ZCodeJson.Info<SystemEditorsResult>(),
            ct: ct);

    public Task<SystemOpenResult> OpenInEditorAsync(string editor, string path,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(editor);
        ArgumentException.ThrowIfNullOrEmpty(path);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.SystemOpenInEditor,
            ZCodeJson.SerializeToElement(new SystemOpenInEditorParams
            {
                Editor = editor,
                Path = path,
            }),
            ZCodeJson.Info<SystemOpenResult>(),
            ct: ct);
    }

    public Task<SystemOpenResult> OpenInFileManagerAsync(string path, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.SystemOpenInFileManager,
            ZCodeJson.SerializeToElement(new SystemOpenPathParams { Path = path }),
            ZCodeJson.Info<SystemOpenResult>(),
            ct: ct);
    }
}
