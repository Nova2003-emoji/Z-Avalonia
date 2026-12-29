using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>Models, providers and OAuth (MVP subset of the 71-method v1 table).</summary>
public interface IAuthModelService
{
    Task<IReadOnlyList<ModelDescriptor>> ListModelsAsync(string? sessionId = null, CancellationToken ct = default);

    Task<AuthStatus> GetStatusAsync(CancellationToken ct = default);

    Task<ModelSelection> SelectAsync(
        string providerId,
        string modelId,
        string scope = "session",
        string? sessionId = null,
        CancellationToken ct = default);

    Task<ModelSelection> SelectAsync(
        string providerId,
        string modelId,
        string scope,
        string? sessionId,
        string? thoughtLevel,
        CancellationToken ct = default) =>
        SelectAsync(providerId, modelId, scope, sessionId, ct);

    Task<AuthFlow> StartAuthAsync(string provider, CancellationToken ct = default);

    Task<AuthPoll> PollAuthAsync(string flowId, CancellationToken ct = default);

    Task CancelAuthAsync(string? flowId = null, CancellationToken ct = default);

    Task LogoutAsync(string? provider = null, CancellationToken ct = default);

    /// <summary>Forward a <c>zcode://oauth/callback</c> to hostd for attribution.</summary>
    Task<AuthPoll> NotifyCallbackAsync(string state, string? code = null, string? flowId = null,
        CancellationToken ct = default);
}

public sealed class RpcAuthModelService(RpcClient rpc) : IAuthModelService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<IReadOnlyList<ModelDescriptor>> ListModelsAsync(string? sessionId = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new ModelListParams { SessionId = sessionId });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.ModelList,
            parameters,
            ZCodeJson.Info<ModelListResult>(),
            ct: ct).ConfigureAwait(false);

        return result.Models
            .Select(m => new ModelDescriptor(
                m.ProviderId,
                m.ModelId,
                m.DisplayName,
                m.Description,
                m.Selected,
                m.Available,
                m.ProviderName,
                m.ReasoningLevels,
                m.ReasoningLevel))
            .ToArray();
    }

    public async Task<AuthStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new AuthStatusParams());
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.AuthStatus,
            parameters,
            ZCodeJson.Info<AuthStatusResult>(),
            ct: ct).ConfigureAwait(false);

        return new AuthStatus(
            result.SignedIn,
            result.Account,
            result.Provider,
            result.ExpiresAt,
            result.Providers
                .Select(provider => new AuthProvider(provider.Id, provider.DisplayName, provider.Enabled))
                .ToArray());
    }

    public Task<ModelSelection> SelectAsync(
        string providerId,
        string modelId,
        string scope = "session",
        string? sessionId = null,
        CancellationToken ct = default) =>
        SelectAsync(providerId, modelId, scope, sessionId, thoughtLevel: null, ct);

    public async Task<ModelSelection> SelectAsync(
        string providerId,
        string modelId,
        string scope,
        string? sessionId,
        string? thoughtLevel,
        CancellationToken ct = default)
    {
        // hostd's `model.select` is session-scoped by contract: a global switch would rewrite the
        // profile's default model, which the GUI does not own. Fail fast instead of a server error.
        if (string.Equals(scope, "session", StringComparison.Ordinal) && string.IsNullOrEmpty(sessionId))
        {
            throw new InvalidOperationException(
                "model.select requires sessionId: model switching is session-scoped (hostd rejects a global switch)");
        }

        var parameters = ZCodeJson.SerializeToElement(new ModelSelectParams
        {
            ProviderId = providerId,
            ModelId = modelId,
            Scope = scope,
            SessionId = sessionId,
            ThoughtLevel = thoughtLevel,
        });

        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.ModelSelect,
            parameters,
            ZCodeJson.Info<ModelSelectResult>(),
            ct: ct).ConfigureAwait(false);

        return new ModelSelection(result.ProviderId, result.ModelId);
    }

    public async Task<AuthFlow> StartAuthAsync(string provider, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new AuthStartParams { Provider = provider });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.AuthStart,
            parameters,
            ZCodeJson.Info<AuthStartResult>(),
            ct: ct).ConfigureAwait(false);

        return new AuthFlow(result.FlowId, result.VerificationUrl, result.ExpiresAt);
    }

    public async Task<AuthPoll> PollAuthAsync(string flowId, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new AuthPollParams { FlowId = flowId });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.AuthPoll,
            parameters,
            ZCodeJson.Info<AuthPollResult>(),
            ct: ct).ConfigureAwait(false);

        return new AuthPoll(result.State, result.Account, result.Error);
    }

    public async Task CancelAuthAsync(string? flowId = null, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new AuthCancelParams { FlowId = flowId });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.AuthCancel,
            parameters,
            ZCodeJson.Info<AckResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task LogoutAsync(string? provider = null, CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new AuthLogoutParams { Provider = provider });
        await _rpc.RequestAsync(
            DomainProtocol.Methods.AuthLogout,
            parameters,
            ZCodeJson.Info<AckResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<AuthPoll> NotifyCallbackAsync(string state, string? code = null, string? flowId = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(new AuthCallbackParams
        {
            State = state,
            Code = code,
            FlowId = flowId,
        });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.AuthCallback,
            parameters,
            ZCodeJson.Info<AuthCallbackResult>(),
            ct: ct).ConfigureAwait(false);
        return new AuthPoll(result.FlowState, result.Account, null);
    }
}
