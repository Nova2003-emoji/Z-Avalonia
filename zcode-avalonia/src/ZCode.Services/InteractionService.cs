using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>Permission / AskUserQuestion / plan prompts (§4.6).</summary>
public interface IInteractionService
{
    event Action<PermissionRequest>? Requested;

    event Action<InteractionResolution>? Resolved;

    Task ResolveAsync(InteractionDecision decision, CancellationToken ct = default);

    Task CancelAsync(string interactionId, string? reason = null, CancellationToken ct = default);
}

public sealed class RpcInteractionService : IInteractionService, IDisposable
{
    private readonly RpcClient _rpc;
    private readonly IRpcLogger _log;
    private readonly IDisposable _requestedSubscription;
    private readonly IDisposable _resolvedSubscription;

    public RpcInteractionService(RpcClient rpc, IRpcLogger? logger = null)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _log = logger ?? NullRpcLogger.Instance;
        _requestedSubscription = _rpc.On(DomainProtocol.Events.InteractionRequested, OnRequested);
        _resolvedSubscription = _rpc.On(DomainProtocol.Events.InteractionResolved, OnResolved);
    }

    public event Action<PermissionRequest>? Requested;
    public event Action<InteractionResolution>? Resolved;

    /// <summary>
    /// Canonical envelope: <c>{interactionId, answer:{optionId|freeText|action|content}}</c>.
    /// AskUser answers travel as <c>content{questionId: value}</c> with <c>action:"accept"</c>;
    /// permission/plan approvals travel as <c>optionId</c>.
    /// </summary>
    public async Task ResolveAsync(InteractionDecision decision, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(decision.InteractionId);

        var answer = new InteractionAnswerDto { OptionId = decision.OptionId };
        if (decision.Answers is { Count: > 0 } answers)
        {
            answer = answer with
            {
                Action = "accept",
                Content = new Dictionary<string, string>(answers, StringComparer.Ordinal),
            };
        }

        var parameters = ZCodeJson.SerializeToElement(new InteractionResolveParams
        {
            InteractionId = decision.InteractionId,
            Answer = answer,
        });

        await _rpc.RequestAsync(
            DomainProtocol.Methods.InteractionResolve,
            parameters,
            ZCodeJson.Info<AckResult>(),
            ct: ct).ConfigureAwait(false);

        _log.Log(RpcLogLevel.Info,
            $"interaction {decision.InteractionId} resolved kind={decision.Kind} option={decision.OptionId ?? "(answers)"}");
    }

    public async Task CancelAsync(string interactionId, string? reason = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(interactionId);
        var parameters = ZCodeJson.SerializeToElement(new InteractionCancelParams
        {
            InteractionId = interactionId,
            Reason = reason,
        });

        await _rpc.RequestAsync(
            DomainProtocol.Methods.InteractionCancel,
            parameters,
            ZCodeJson.Info<AckResult>(),
            ct: ct).ConfigureAwait(false);
    }

    private void OnRequested(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        var dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<InteractionRequestedParams>());
        if (dto is null) return;
        Requested?.Invoke(DtoMapping.ToRequest(dto));
    }

    private void OnResolved(JsonElement? parameters)
    {
        if (parameters is not { } json) return;
        var dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<InteractionResolvedParams>());
        if (dto is null) return;
        var id = dto.InteractionId ?? dto.RequestId;
        Resolved?.Invoke(new InteractionResolution(id, dto.Decision ?? dto.OptionId, dto.By));
    }

    public void Dispose()
    {
        _requestedSubscription.Dispose();
        _resolvedSubscription.Dispose();
    }
}
