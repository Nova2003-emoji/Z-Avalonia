using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;

namespace ZCode.ViewModels.Session;

/// <summary>
/// One rendered transcript row plus the optional answer-footer rate line (M7.2). The summary is
/// filled from <c>evt.session.turnMetrics</c>/<c>session.turnMetrics</c> and renders as small text,
/// e.g. <c>deepseek-v4.1 · 68.4 tok/s · TTFT 0.8s · 1,240 tok · 18.2s · ~$0.004</c>.
/// </summary>
public sealed partial class TranscriptRowViewModel : ObservableObject
{
    public TranscriptRowViewModel(TranscriptRow row, string? turnRateSummary = null)
    {
        Row = row ?? throw new ArgumentNullException(nameof(row));
        TurnRateSummary = turnRateSummary;
    }

    public TranscriptRow Row { get; }

    public string PartId => Row.PartId;

    public long RowId => Row.RowId;

    public TranscriptRole Role => Row.Role;

    public string Kind => Row.Kind;

    public string Text => Row.Text;

    public string? ToolName => Row.ToolName;

    public string? TurnId => Row.TurnId;

    /// <summary>Optional one-line rate/cost summary shown below an assistant answer.</summary>
    [ObservableProperty]
    public partial string? TurnRateSummary { get; set; }

    public bool HasTurnRateSummary => !string.IsNullOrWhiteSpace(TurnRateSummary);

    partial void OnTurnRateSummaryChanged(string? value) =>
        OnPropertyChanged(nameof(HasTurnRateSummary));

    /// <summary>Attach the metrics of this row's turn (only assistant rows show the footer).</summary>
    public void ApplyTurnMetrics(TurnMetricsDto metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        if (Role != TranscriptRole.Assistant) return;
        if (!string.IsNullOrEmpty(Row.TurnId) && !string.IsNullOrEmpty(metrics.TurnId) &&
            !string.Equals(Row.TurnId, metrics.TurnId, StringComparison.Ordinal))
        {
            return;
        }

        TurnRateSummary = FormatTurnRateSummary(metrics);
    }

    /// <summary>Stable formatting shared by tests and the future M7.2 footer renderer.</summary>
    public static string FormatTurnRateSummary(TurnMetricsDto metrics,
        IReadOnlyList<ModelDescriptor>? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        var model = ModelDisplayFormatter.Format(metrics.ModelId, catalog);
        var ttftSeconds = (metrics.TtftMs ?? metrics.DurationMs) / 1000.0;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0} · {1:0.0} tok/s · TTFT {2:0.0}s · {3:N0} tok · {4:0.0}s · ~${5:0.000}",
            model,
            metrics.TokPerSec,
            ttftSeconds,
            metrics.OutputTokens,
            metrics.DurationMs / 1000.0,
            metrics.CostUsd);
    }
}
