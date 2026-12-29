using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Avalonia.Media;
using StreamMark.Avalonia.Transcript;
using ZCode.ViewModels.Session;

namespace ZCode.Controls;

/// <summary>
/// Transcript rendering contract. The app only talks to this interface so the renderer
/// (StreamMark's virtualized transcript today) can be swapped without touching ViewModels or the
/// shell.
/// </summary>
public interface ITranscriptRenderer : IDisposable
{
    /// <summary>Avalonia control to host inside the transcript pane.</summary>
    Control View { get; }

    /// <summary>Replace the card timeline. Card instances are reused by key while streaming.</summary>
    void SetCards(IReadOnlyList<TranscriptCardViewModel> cards);

    /// <summary>Force pending visual work out (tests, screenshots).</summary>
    void Flush();

    /// <summary>Copy the current selection (Ctrl+C is also handled natively by StreamMark).</summary>
    Task CopySelectionAsync(bool asMarkdown = false);

    void SelectAll();

    /// <summary>True when the transcript currently has a selection.</summary>
    bool HasSelection { get; }

    /// <summary>In-document search. Returns the number of matches.</summary>
    int Find(string query);

    /// <summary>Move active highlight to the next search match.</summary>
    int FindNext();

    /// <summary>Move active highlight to the previous search match.</summary>
    int FindPrevious();

    /// <summary>1-based active match index (0 when none).</summary>
    int ActiveMatchIndex { get; }

    /// <summary>Total search match occurrences.</summary>
    int MatchCount { get; }

    void ScrollToEnd();
}

/// <summary>
/// M7.2 card transcript renderer: StreamMark's virtualized <see cref="TranscriptView"/> hosts one
/// <see cref="ContentEntry"/> per card. Only rows near the viewport are realized, so the document
/// window (≤300 rows) stays cheap even with tall Markdown answers.
/// <para>
/// The reading column is capped at 960px and padded (16,12,16,24) so the last row is never clipped
/// against the composer; the scrollbar appears whenever the timeline overflows.
/// </para>
/// </summary>
public sealed class ArcTranscriptRenderer : ITranscriptRenderer
{
    public const double ReadingColumnWidth = 780;
    public const double BottomEpsilonPx = 48.0;

    private readonly TranscriptView _view;
    private readonly Border _root;
    private readonly List<TranscriptCardViewModel> _cards = [];
    private readonly List<ContentEntry> _entries = [];
    private ScrollViewer? _scrollViewer;
    private bool _stickToBottom = true;
    private bool _selectAll;
    private readonly List<int> _matchCardIndices = [];
    private int _activeMatchPos = -1;
    private int _totalMatchCount;
    private bool _disposed;

    /// <summary>Raised whenever the viewport switches between pinned-to-bottom and scrolled-up.</summary>
    public event Action<bool>? PinnedToBottomChanged;

    public ArcTranscriptRenderer()
    {
        _view = new TranscriptView
        {
            MaxContentWidth = ReadingColumnWidth,
            EntrySpacing = 12,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _view.Panel.Margin = new Thickness(16, 16, 16, 24);
        _view.AttachedToVisualTree += OnViewAttachedToVisualTree;

        _root = new Border
        {
            Child = _view,
            Background = Brushes.Transparent,
            ClipToBounds = true,
        };
    }

    private void OnViewAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e) =>
        EnsureScrollHooked();

    public Control View => _root;

    /// <summary>Realized row count (tests/diagnostics: proves virtualization is active).</summary>
    public int RealizedCount => _view.Panel.RealizedCount;

    public int RowCount => _view.Panel.RowCount;

    public bool IsPinnedToBottom => _view.IsPinnedToBottom;

    public void SetCards(IReadOnlyList<TranscriptCardViewModel> cards)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(cards);

        EnsureScrollHooked();
        _cards.Clear();
        _cards.AddRange(cards);

        // Same entries (key AND reused instance): the cards already raised property changes, so the
        // virtualized entries update in place (no visual churn while an answer streams).
        if (SequenceEquals(_entries, cards))
        {
            if (_stickToBottom && cards.Count > 0 && cards[^1].IsStreaming)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(ScrollToEnd,
                    Avalonia.Threading.DispatcherPriority.Background);
            }
            return;
        }

        var prefix = 0;
        while (prefix < _entries.Count && prefix < cards.Count &&
               IsSameEntry(_entries[prefix], cards[prefix]))
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < _entries.Count - prefix && suffix < cards.Count - prefix &&
               IsSameEntry(_entries[^(suffix + 1)], cards[^(suffix + 1)]))
        {
            suffix++;
        }

        var wasEmpty = _entries.Count == 0;
        if (wasEmpty || cards.Count == 0 || (prefix == 0 && suffix == 0))
        {
            _selectAll = false;
        }

        for (var i = _entries.Count - suffix - 1; i >= prefix; i--)
        {
            _view.Entries.RemoveAt(i);
            _entries.RemoveAt(i);
        }

        for (var i = prefix; i < cards.Count - suffix; i++)
        {
            var entry = new ContentEntry(cards[i]);
            _entries.Insert(i, entry);
            _view.Entries.Insert(i, entry);
        }

        if (cards.Count == 0)
        {
            SetStickToBottom(true);
        }
        else if (wasEmpty)
        {
            // A freshly opened session starts pinned to the newest row, exactly like the old
            // MarkdownView path (no "looks like there is nothing below" confusion at 1280×800).
            SetStickToBottom(true);
            Avalonia.Threading.Dispatcher.UIThread.Post(ScrollToEnd,
                Avalonia.Threading.DispatcherPriority.Loaded);
        }
        else if (_stickToBottom)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(ScrollToEnd,
                Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    private void EnsureScrollHooked()
    {
        if (_scrollViewer is not null) return;
        _scrollViewer = _view.FindDescendantOfType<ScrollViewer>();
        if (_scrollViewer is not null)
        {
            _scrollViewer.ScrollChanged += OnScrollChanged;
        }
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        var distance = sv.Extent.Height - sv.Viewport.Height - sv.Offset.Y;
        if (distance <= BottomEpsilonPx || sv.Extent.Height <= sv.Viewport.Height + 1.0)
        {
            SetStickToBottom(true);
        }
        else if (e.OffsetDelta.Y < -0.5)
        {
            SetStickToBottom(false);
        }
    }

    private void SetStickToBottom(bool pinned)
    {
        if (_stickToBottom == pinned) return;
        _stickToBottom = pinned;
        PinnedToBottomChanged?.Invoke(pinned);
    }

    public void Flush() => _view.Panel.ApplyLatest();

    public int ActiveMatchIndex => _activeMatchPos >= 0 ? _activeMatchPos + 1 : 0;

    public int MatchCount => _totalMatchCount;

    public async Task CopySelectionAsync(bool asMarkdown = false)
    {
        if (_disposed) return;
        Flush();

        var selected = GetActiveSelectedText();
        var text = !string.IsNullOrEmpty(selected)
            ? selected
            : BuildPlainText(asMarkdown);
        var clipboard = TopLevel.GetTopLevel(_view)?.Clipboard;
        if (clipboard is null || text.Length == 0) return;
        try
        {
            await clipboard.SetTextAsync(text).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Clipboard access can be denied by the platform; copy must never crash the UI.
        }
    }

    private string? GetActiveSelectedText()
    {
        var focused = TopLevel.GetTopLevel(_view)?.FocusManager?.GetFocusedElement();
        if (focused is SelectableTextBlock stb && !string.IsNullOrEmpty(stb.SelectedText))
        {
            return stb.SelectedText;
        }
        if (focused is TextBox tb && !string.IsNullOrEmpty(tb.SelectedText))
        {
            return tb.SelectedText;
        }
        foreach (var descendant in _view.GetVisualDescendants())
        {
            if (descendant is SelectableTextBlock childStb && !string.IsNullOrEmpty(childStb.SelectedText))
            {
                return childStb.SelectedText;
            }
            if (descendant is TextBox childTb && !string.IsNullOrEmpty(childTb.SelectedText))
            {
                return childTb.SelectedText;
            }
        }
        return null;
    }

    public void SelectAll() => _selectAll = true;

    public bool HasSelection => _selectAll || !string.IsNullOrEmpty(GetActiveSelectedText());

    private static int CountMatches(string field, string query)
    {
        if (field.Length == 0) return 0;
        var span = field.AsSpan();
        var stride = Math.Max(1, query.Length);
        var matches = 0;
        for (var index = span.IndexOf(query, StringComparison.OrdinalIgnoreCase); index >= 0;
             index = span.IndexOf(query, StringComparison.OrdinalIgnoreCase))
        {
            matches++;
            span = span[(index + stride)..];
        }
        return matches;
    }

    public int Find(string query)
    {
        Flush();
        ClearSearchHighlights();
        if (string.IsNullOrWhiteSpace(query)) return 0;

        var count = 0;
        for (var cardIdx = 0; cardIdx < _cards.Count; cardIdx++)
        {
            var card = _cards[cardIdx];
            // Search the three fields in place: a per-card `Text + "\n" + Summary + "\n" + ToolName`
            // string was the only allocation on the (per-keystroke) search path.
            var cardMatches = CountMatches(card.Text, query)
                + CountMatches(card.Summary, query)
                + CountMatches(card.ToolName, query);

            if (cardMatches > 0)
            {
                card.IsSearchMatch = true;
                _matchCardIndices.Add(cardIdx);
                count += cardMatches;
            }
        }

        _totalMatchCount = count;
        if (_matchCardIndices.Count > 0)
        {
            _activeMatchPos = 0;
            ActivateCurrentMatch();
        }
        return count;
    }

    public int FindNext()
    {
        if (_matchCardIndices.Count == 0) return 0;
        _cards[_matchCardIndices[_activeMatchPos]].IsActiveSearchMatch = false;
        _activeMatchPos = (_activeMatchPos + 1) % _matchCardIndices.Count;
        ActivateCurrentMatch();
        return _activeMatchPos + 1;
    }

    public int FindPrevious()
    {
        if (_matchCardIndices.Count == 0) return 0;
        _cards[_matchCardIndices[_activeMatchPos]].IsActiveSearchMatch = false;
        _activeMatchPos = (_activeMatchPos - 1 + _matchCardIndices.Count) % _matchCardIndices.Count;
        ActivateCurrentMatch();
        return _activeMatchPos + 1;
    }

    private void ClearSearchHighlights()
    {
        foreach (var card in _cards)
        {
            card.IsSearchMatch = false;
            card.IsActiveSearchMatch = false;
        }
        _matchCardIndices.Clear();
        _activeMatchPos = -1;
        _totalMatchCount = 0;
    }

    private void ActivateCurrentMatch()
    {
        if (_activeMatchPos < 0 || _activeMatchPos >= _matchCardIndices.Count) return;
        var cardIdx = _matchCardIndices[_activeMatchPos];
        _cards[cardIdx].IsActiveSearchMatch = true;
        try
        {
            var entry = cardIdx < _entries.Count ? _entries[cardIdx] : null;
            if (entry is not null)
            {
                var scrollViewer = _view.FindDescendantOfType<ScrollViewer>();
                if (scrollViewer is not null && _cards.Count > 1)
                {
                    var ratio = (double)cardIdx / Math.Max(1, _cards.Count - 1);
                    var maxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                    scrollViewer.Offset = new Vector(scrollViewer.Offset.X, maxOffset * ratio);
                }
            }
        }
        catch
        {
            // Best-effort scroll; highlight flag stays accurate even if layout is not realized.
        }
    }

    public void ScrollToEnd()
    {
        SetStickToBottom(true);
        _view.ScrollToEnd();
    }

    private static bool SequenceEquals(IReadOnlyList<ContentEntry> entries,
        IReadOnlyList<TranscriptCardViewModel> cards)
    {
        if (entries.Count != cards.Count) return false;
        for (var i = 0; i < cards.Count; i++)
        {
            if (!IsSameEntry(entries[i], cards[i])) return false;
        }

        return true;
    }

    private static bool IsSameEntry(ContentEntry entry, TranscriptCardViewModel card) =>
        ReferenceEquals(entry.Content, card);

    private string BuildPlainText(bool asMarkdown)
    {
        var builder = new StringBuilder(4096);
        foreach (var card in _cards)
        {
            switch (card.Kind)
            {
                case TranscriptCardKind.User:
                    if (asMarkdown)
                        builder.Append("### 你\n\n").Append(card.Text).Append("\n\n");
                    else
                        builder.Append("你: ").Append(card.Text).Append("\n\n");
                    break;
                case TranscriptCardKind.Thinking:
                    builder.Append("> 思考过程").Append(string.IsNullOrEmpty(card.Meta)
                        ? string.Empty
                        : " · " + card.Meta).Append("\n>\n> ")
                        .Append(card.Text.Replace("\n", "\n> ", StringComparison.Ordinal))
                        .Append("\n\n");
                    break;
                case TranscriptCardKind.Tool:
                    builder.Append("> **").Append(card.ToolName).Append("** ")
                        .Append(card.Summary).Append("\n\n");
                    break;
                case TranscriptCardKind.ToolGroup:
                    builder.Append("> ").Append(card.Summary).Append("\n\n");
                    break;
                case TranscriptCardKind.Compression:
                    builder.Append("---\n上下文已压缩 · ").Append(card.Meta).Append("\n\n");
                    break;
                case TranscriptCardKind.System:
                    builder.Append("> ").Append(card.Text).Append("\n\n");
                    break;
                default:
                    if (card.Text.Length > 0) builder.Append(card.Text).Append("\n\n");
                    break;
            }
        }

        return builder.ToString().TrimEnd();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _view.AttachedToVisualTree -= OnViewAttachedToVisualTree;
        if (_scrollViewer is not null)
        {
            _scrollViewer.ScrollChanged -= OnScrollChanged;
            _scrollViewer = null;
        }
        _view.Entries.Clear();
        _entries.Clear();
        _cards.Clear();
    }
}
