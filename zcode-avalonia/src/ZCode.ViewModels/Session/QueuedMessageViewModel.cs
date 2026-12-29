using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using ZCode.Domain.Rpc;

namespace ZCode.ViewModels.Session;

/// <summary>
/// Immutable snapshot of a follow-up prompt queued while a session turn is streaming or paused.
/// Captures text, cloned attachment refs, and reasoning level at enqueue time so subsequent edits
/// to the composer never mutate already-queued entries.
/// </summary>
public sealed partial class QueuedMessageViewModel : ObservableObject
{
    private const int MaxPreviewLength = 160;

    public QueuedMessageViewModel(
        string sessionId,
        string text,
        IReadOnlyList<AttachmentRefDto>? attachments,
        string? reasoningLevel,
        DateTimeOffset? enqueuedAtUtc = null,
        string? id = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id;
        SessionId = sessionId;
        Text = text ?? string.Empty;
        Attachments = CloneAttachmentList(attachments);
        ReasoningLevel = string.IsNullOrWhiteSpace(reasoningLevel) ? null : reasoningLevel.Trim();
        EnqueuedAtUtc = enqueuedAtUtc ?? DateTimeOffset.UtcNow;
        PreviewText = BuildPreview(Text, Attachments);
    }

    public string Id { get; }

    public string SessionId { get; }

    public string Text { get; }

    public IReadOnlyList<AttachmentRefDto> Attachments { get; }

    public string? ReasoningLevel { get; }

    public DateTimeOffset EnqueuedAtUtc { get; }

    public string PreviewText { get; }

    public int AttachmentCount => Attachments.Count;

    public bool HasAttachments => Attachments.Count > 0;

    public bool HasReasoningLevel => !string.IsNullOrWhiteSpace(ReasoningLevel);

    public string ReasoningLevelLabel => ComposerViewModel.FormatReasoningLevel(ReasoningLevel);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OrderLabel))]
    [NotifyPropertyChangedFor(nameof(CanMoveUp))]
    public partial int OrderIndex { get; set; } = 1;

    public string OrderLabel => OrderIndex.ToString(CultureInfo.InvariantCulture);

    public bool CanMoveUp => OrderIndex > 1;

    public IReadOnlyList<AttachmentRefDto> CloneAttachments() => CloneAttachmentList(Attachments);

    internal static IReadOnlyList<AttachmentRefDto> CloneAttachmentList(IReadOnlyList<AttachmentRefDto>? source)
    {
        if (source is not { Count: > 0 }) return Array.Empty<AttachmentRefDto>();
        var copy = new AttachmentRefDto[source.Count];
        for (var i = 0; i < source.Count; i++)
        {
            copy[i] = source[i] with { };
        }
        return Array.AsReadOnly(copy);
    }

    internal static string BuildPreview(string text, IReadOnlyList<AttachmentRefDto> attachments)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            var trimmed = text.Trim();
            var sb = new StringBuilder(Math.Min(trimmed.Length, MaxPreviewLength + 2));
            var inWhitespace = false;
            foreach (var ch in trimmed)
            {
                if (char.IsWhiteSpace(ch))
                {
                    if (!inWhitespace)
                    {
                        sb.Append(' ');
                        inWhitespace = true;
                    }
                }
                else
                {
                    sb.Append(ch);
                    inWhitespace = false;
                }

                if (sb.Length >= MaxPreviewLength)
                {
                    sb.Append('…');
                    break;
                }
            }

            return sb.ToString();
        }

        if (attachments.Count == 1)
        {
            return $"[附件] {attachments[0].FileName}";
        }

        if (attachments.Count > 1)
        {
            return $"[{attachments.Count} 个附件] {attachments[0].FileName}";
        }

        return string.Empty;
    }
}
