using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Rpc;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Official Coding Plan quota card state (BigModel / Z.AI). Loads through
/// <c>usage.codingPlanQuota</c>, which the host answers from the user's own signed-in OAuth session.
/// </summary>
public sealed partial class SettingsViewModel
{
    /// <summary>
    /// Refresh the Coding Plan quota. A signed-out user short-circuits locally (zero RPC and zero
    /// HTTP): the card is hidden and the status is <c>unauthenticated</c>.
    /// </summary>
    [RelayCommand]
    public async Task RefreshCodingPlanQuotaAsync(CancellationToken ct = default)
    {
        if (!SignedIn || _telemetry is null)
        {
            ResetCodingPlanQuota();
            return;
        }

        var generation = Interlocked.Increment(ref _quotaGeneration);
        CancelQuotaRequest();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _quotaCts = linked;
        IsLoadingCodingPlanQuota = true;
        try
        {
            var result = await _telemetry.GetCodingPlanQuotaAsync(linked.Token).ConfigureAwait(true);
            if (!SignedIn || generation != Volatile.Read(ref _quotaGeneration))
            {
                if (!SignedIn) ResetCodingPlanQuota();
                return;
            }

            ApplyCodingPlanQuota(result);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // Superseded by logout, provider switch, or a newer refresh.
        }
        catch (Exception ex)
        {
            if (!SignedIn || generation != Volatile.Read(ref _quotaGeneration))
            {
                if (!SignedIn) ResetCodingPlanQuota();
                return;
            }

            CodingPlanQuotaStatus = "unavailable";
            CodingPlanPlanName = string.Empty;
            CodingPlanQuotaWindows.Clear();
            CodingPlanQuotaMessage = CodingPlanUnavailableMessage;
            Error ??= ex.Message;
            OnPropertyChanged(nameof(HasCodingPlanQuotaWindows));
            OnPropertyChanged(nameof(ShowCodingPlanQuotaCard));
        }
        finally
        {
            if (ReferenceEquals(_quotaCts, linked))
            {
                _quotaCts = null;
            }
            linked.Dispose();
            if (generation == Volatile.Read(ref _quotaGeneration))
            {
                IsLoadingCodingPlanQuota = false;
            }
        }
    }

    private void CancelQuotaRequest()
    {
        var cts = _quotaCts;
        _quotaCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ApplyCodingPlanQuota(CodingPlanQuotaResult result)
    {
        CodingPlanQuotaStatus = string.IsNullOrWhiteSpace(result.Status) ? "unavailable" : result.Status;
        CodingPlanPlanName = string.Equals(CodingPlanQuotaStatus, "ok", StringComparison.Ordinal)
            ? result.PlanName ?? string.Empty
            : string.Empty;

        CodingPlanQuotaWindows.Clear();
        if (string.Equals(CodingPlanQuotaStatus, "ok", StringComparison.Ordinal) &&
            result.Windows is { Length: > 0 } windows)
        {
            var now = _utcNow();
            foreach (var window in windows)
            {
                CodingPlanQuotaWindows.Add(new CodingPlanQuotaWindowViewModel(window, now));
            }
        }

        CodingPlanQuotaMessage = CodingPlanQuotaStatus switch
        {
            "ok" => CodingPlanQuotaWindows.Count == 0 ? "套餐暂时没有可展示的额度窗口" : string.Empty,
            "no_plan" => CodingPlanNoPlanMessage,
            CodingPlanQuotaClientStatusUnauthenticated => string.Empty,
            _ => CodingPlanUnavailableMessage,
        };

        OnPropertyChanged(nameof(HasCodingPlanQuotaWindows));
        OnPropertyChanged(nameof(ShowCodingPlanQuotaCard));
    }

    /// <summary>Clear the card immediately (logout, provider switch, sign-out): no stale quota.</summary>
    private void ResetCodingPlanQuota()
    {
        Interlocked.Increment(ref _quotaGeneration);
        CancelQuotaRequest();
        CodingPlanQuotaWindows.Clear();
        CodingPlanPlanName = string.Empty;
        CodingPlanQuotaStatus = CodingPlanQuotaClientStatusUnauthenticated;
        CodingPlanQuotaMessage = string.Empty;
        IsLoadingCodingPlanQuota = false;
        OnPropertyChanged(nameof(HasCodingPlanQuotaWindows));
        OnPropertyChanged(nameof(ShowCodingPlanQuotaCard));
    }
}
