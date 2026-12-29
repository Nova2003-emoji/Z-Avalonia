using CommunityToolkit.Mvvm.ComponentModel;
using ZCode.Domain.Rpc;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// One Coding Plan quota window for the settings card: label, remaining percentage and a gentle
/// reset countdown. Pure presentation (no Avalonia types), mirroring the official
/// <c>codingPlanQuotaPresentation.ts</c>.
/// </summary>
public sealed class CodingPlanQuotaWindowViewModel : ObservableObject
{
    public CodingPlanQuotaWindowViewModel(CodingPlanQuotaWindowDto dto, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(dto);
        Kind = dto.Kind;
        Label = string.IsNullOrWhiteSpace(dto.Label) ? dto.Kind : dto.Label;
        UsedPercent = double.IsFinite(dto.UsedPercent) ? Math.Clamp(dto.UsedPercent, 0, 100) : 0;
        RemainingPercent = double.IsFinite(dto.RemainingPercent) ? Math.Clamp(dto.RemainingPercent, 0, 100) : 0;
        ResetCountdownLabel = FormatResetCountdown(dto.NextResetTimeMs, now);
    }

    /// <summary><c>five_hour</c> | <c>weekly</c> | <c>tool_monthly</c>.</summary>
    public string Kind { get; }

    public string Label { get; }

    public double UsedPercent { get; }

    public double RemainingPercent { get; }

    /// <summary>e.g. <c>"剩余 75%"</c>.</summary>
    public string RemainingLabel => $"剩余 {Math.Round(RemainingPercent):0}%";

    /// <summary>e.g. <c>"3 小时 20 分钟后重置"</c>, <c>"即将重置"</c> or empty when unknown.</summary>
    public string ResetCountdownLabel { get; }

    /// <summary>
    /// Pure, testable reset countdown: hours+minutes for long gaps, minutes-only under an hour,
    /// <c>"即将重置"</c> inside the next minute (or for a just-expired reset), and empty when the
    /// server did not provide a reset timestamp.
    /// </summary>
    private static readonly long MinUnixMs = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
    private static readonly long MaxUnixMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    public static string FormatResetCountdown(long? nextResetTimeMs, DateTimeOffset now)
    {
        if (nextResetTimeMs is not { } resetMs || resetMs <= 0 || resetMs < MinUnixMs || resetMs > MaxUnixMs)
            return string.Empty;

        var remaining = DateTimeOffset.FromUnixTimeMilliseconds(resetMs) - now;
        if (remaining <= TimeSpan.FromMinutes(1)) return "即将重置";

        if (remaining >= TimeSpan.FromDays(1))
        {
            var days = (int)remaining.TotalDays;
            var hours = remaining.Hours;
            return hours > 0 ? $"{days} 天 {hours} 小时后重置" : $"{days} 天后重置";
        }

        if (remaining >= TimeSpan.FromHours(1))
        {
            var hours = (int)remaining.TotalHours;
            var minutes = remaining.Minutes;
            return minutes > 0 ? $"{hours} 小时 {minutes} 分钟后重置" : $"{hours} 小时后重置";
        }

        return $"{Math.Max(1, remaining.Minutes)} 分钟后重置";
    }
}
