using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Automation + off-peak management over Domain RPC v1 (<c>automation.*</c> / <c>offpeak.*</c>).
/// <para>
/// Storage and scheduling stay in hostd (<c>zcode_core::automation</c> / <c>offpeak</c>); this
/// client never opens <c>tasks-index.sqlite</c>. Off-peak creation is deliberately absent: the
/// ticket service is remote and <see cref="GetOffPeakSupportAsync"/> reports the honest boundary.
/// </para>
/// </summary>
public interface IAutomationOffPeakService
{
    Task<AutomationListResult> ListAutomationsAsync(string? workspacePath = null,
        CancellationToken ct = default);

    Task<AutomationDto> CreateAutomationAsync(AutomationSaveParams automation,
        CancellationToken ct = default);

    Task<AutomationDto> UpdateAutomationAsync(AutomationSaveParams automation,
        CancellationToken ct = default);

    Task<bool> DeleteAutomationAsync(string automationId, string? workspacePath = null,
        CancellationToken ct = default);

    Task<AutomationDto> PauseAutomationAsync(string automationId, CancellationToken ct = default);

    Task<AutomationDto> ResumeAutomationAsync(string automationId, CancellationToken ct = default);

    Task<AutomationDto> RestartAutomationAsync(string automationId, CancellationToken ct = default);

    Task<AutomationRunNowResult> RunAutomationNowAsync(string automationId,
        CancellationToken ct = default);

    Task<AutomationRunsResult> ListAutomationRunsAsync(string automationId,
        CancellationToken ct = default);

    Task<OffPeakListResult> ListOffPeakAsync(CancellationToken ct = default);

    Task<OffPeakSupportDto> GetOffPeakSupportAsync(CancellationToken ct = default);

    Task<OffPeakTaskDto> UpdateOffPeakAsync(OffPeakUpdateParams update,
        CancellationToken ct = default);

    Task<OffPeakTaskDto> PauseOffPeakAsync(string offPeakTaskId, CancellationToken ct = default);

    Task<OffPeakTaskDto> ResumeOffPeakAsync(string offPeakTaskId, CancellationToken ct = default);

    Task<bool> DeleteOffPeakAsync(string offPeakTaskId, CancellationToken ct = default);
}

public sealed class RpcAutomationOffPeakService(RpcClient rpc) : IAutomationOffPeakService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    public async Task<AutomationListResult> ListAutomationsAsync(string? workspacePath = null,
        CancellationToken ct = default)
    {
        var parameters = ZCodeJson.SerializeToElement(
            new AutomationListParams { WorkspacePath = workspacePath });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.AutomationList,
            parameters,
            ZCodeJson.Info<AutomationListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<AutomationDto> CreateAutomationAsync(AutomationSaveParams automation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(automation);
        Validate(automation);
        var parameters = ZCodeJson.SerializeToElement(automation);
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.AutomationCreate,
            parameters,
            ZCodeJson.Info<AutomationResult>(),
            ct: ct).ConfigureAwait(false);
        return result.Automation;
    }

    public async Task<AutomationDto> UpdateAutomationAsync(AutomationSaveParams automation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(automation);
        ArgumentException.ThrowIfNullOrEmpty(automation.AutomationId);
        if (string.IsNullOrWhiteSpace(automation.Title))
        {
            throw new ArgumentException("automation title is required", nameof(automation));
        }

        var parameters = ZCodeJson.SerializeToElement(automation);
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.AutomationUpdate,
            parameters,
            ZCodeJson.Info<AutomationResult>(),
            ct: ct).ConfigureAwait(false);
        return result.Automation;
    }

    public async Task<bool> DeleteAutomationAsync(string automationId,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(automationId);
        var parameters = ZCodeJson.SerializeToElement(new AutomationDeleteParams
        {
            AutomationId = automationId,
            WorkspacePath = workspacePath,
        });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.AutomationDelete,
            parameters,
            ZCodeJson.Info<AutomationDeleteResult>(),
            ct: ct).ConfigureAwait(false);
        return result.Deleted;
    }

    public Task<AutomationDto> PauseAutomationAsync(string automationId,
        CancellationToken ct = default) => MutateAutomationAsync(
        DomainProtocol.Methods.AutomationPause, automationId, ct);

    public Task<AutomationDto> ResumeAutomationAsync(string automationId,
        CancellationToken ct = default) => MutateAutomationAsync(
        DomainProtocol.Methods.AutomationResume, automationId, ct);

    public Task<AutomationDto> RestartAutomationAsync(string automationId,
        CancellationToken ct = default) => MutateAutomationAsync(
        DomainProtocol.Methods.AutomationRestart, automationId, ct);

    public async Task<AutomationRunNowResult> RunAutomationNowAsync(string automationId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(automationId);
        var parameters = ZCodeJson.SerializeToElement(new AutomationIdParams
        {
            AutomationId = automationId,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.AutomationRunNow,
            parameters,
            ZCodeJson.Info<AutomationRunNowResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<AutomationRunsResult> ListAutomationRunsAsync(string automationId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(automationId);
        var parameters = ZCodeJson.SerializeToElement(new AutomationRunsParams
        {
            AutomationId = automationId,
        });
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.AutomationRuns,
            parameters,
            ZCodeJson.Info<AutomationRunsResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task<OffPeakListResult> ListOffPeakAsync(CancellationToken ct = default)
    {
        return await _rpc.RequestAsync(
            DomainProtocol.Methods.OffPeakList,
            null,
            ZCodeJson.Info<OffPeakListResult>(),
            ct: ct).ConfigureAwait(false);
    }

    public Task<OffPeakSupportDto> GetOffPeakSupportAsync(CancellationToken ct = default) =>
        _rpc.RequestAsync(
            DomainProtocol.Methods.OffPeakSupport,
            null,
            ZCodeJson.Info<OffPeakSupportDto>(),
            ct: ct);

    public async Task<OffPeakTaskDto> UpdateOffPeakAsync(OffPeakUpdateParams update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentException.ThrowIfNullOrEmpty(update.OffPeakTaskId);
        var parameters = ZCodeJson.SerializeToElement(update);
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.OffPeakUpdate,
            parameters,
            ZCodeJson.Info<OffPeakTaskResult>(),
            ct: ct).ConfigureAwait(false);
        return result.Task ?? throw new RpcException(
            RpcErrorCodes.InternalError, DomainErrorCodes.OffPeakNotEditable,
            "hostd returned no off-peak task after update");
    }

    public Task<OffPeakTaskDto> PauseOffPeakAsync(string offPeakTaskId,
        CancellationToken ct = default) => MutateOffPeakAsync(
        DomainProtocol.Methods.OffPeakPause, offPeakTaskId, ct);

    public Task<OffPeakTaskDto> ResumeOffPeakAsync(string offPeakTaskId,
        CancellationToken ct = default) => MutateOffPeakAsync(
        DomainProtocol.Methods.OffPeakResume, offPeakTaskId, ct);

    public async Task<bool> DeleteOffPeakAsync(string offPeakTaskId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(offPeakTaskId);
        var parameters = ZCodeJson.SerializeToElement(new OffPeakTaskParams
        {
            OffPeakTaskId = offPeakTaskId,
        });
        var result = await _rpc.RequestAsync(
            DomainProtocol.Methods.OffPeakDelete,
            parameters,
            ZCodeJson.Info<OffPeakDeleteResult>(),
            ct: ct).ConfigureAwait(false);
        return result.Deleted;
    }

    private async Task<AutomationDto> MutateAutomationAsync(string method, string automationId,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(automationId);
        var parameters = ZCodeJson.SerializeToElement(new AutomationIdParams
        {
            AutomationId = automationId,
        });
        var result = await _rpc.RequestAsync(
            method,
            parameters,
            ZCodeJson.Info<AutomationResult>(),
            ct: ct).ConfigureAwait(false);
        return result.Automation;
    }

    private async Task<OffPeakTaskDto> MutateOffPeakAsync(string method, string offPeakTaskId,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(offPeakTaskId);
        var parameters = ZCodeJson.SerializeToElement(new OffPeakTaskParams
        {
            OffPeakTaskId = offPeakTaskId,
        });
        var result = await _rpc.RequestAsync(
            method,
            parameters,
            ZCodeJson.Info<OffPeakTaskResult>(),
            ct: ct).ConfigureAwait(false);
        return result.Task ?? throw new RpcException(
            RpcErrorCodes.InternalError, DomainErrorCodes.OffPeakNotFound,
            "hostd returned no off-peak task after mutation");
    }

    private static void Validate(AutomationSaveParams automation)
    {
        if (string.IsNullOrWhiteSpace(automation.Title))
        {
            throw new ArgumentException("automation title is required", nameof(automation));
        }

        if (string.IsNullOrWhiteSpace(automation.Prompt))
        {
            throw new ArgumentException("automation prompt is required", nameof(automation));
        }

        if (string.IsNullOrWhiteSpace(automation.CronExpr) &&
            automation.RelativeDelayMinutes is null)
        {
            throw new ArgumentException(
                "cronExpr (or relativeDelayMinutes) is required", nameof(automation));
        }
    }
}
