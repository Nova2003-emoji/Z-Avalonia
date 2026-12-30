using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Localization;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;

namespace ZCode.ViewModels.Session;

/// <summary>What one rendered transcript card represents (M7.2 product timeline).</summary>
public enum TranscriptCardKind
{
    /// <summary>User message bubble (collapsible above 120px).</summary>
    User,

    /// <summary>Assistant answer body (Markdown + ZCodeBox rate footer).</summary>
    Assistant,

    /// <summary>Collapsed reasoning capsule (`思考过程 · 4.2s`).</summary>
    Thinking,

    /// <summary>One Edit / Bash / MCP tool call summary card.</summary>
    Tool,

    /// <summary>One-line aggregate of a consecutive read-only/search tool run.</summary>
    ToolGroup,

    /// <summary>Compaction divider (`128.4k → 41.7k · 3.2s`).</summary>
    Compression,

    /// <summary>Any other system line.</summary>
    System,
}

/// <summary>One colored diff row inside an expanded Edit card.</summary>
public sealed record TranscriptDiffLine(string Text, bool IsAdded, bool IsRemoved, bool IsHeader)
{
    /// <summary>Unchanged context line (no tinted background).</summary>
    public bool IsPlain => !IsAdded && !IsRemoved && !IsHeader;

    public bool IsHeaderRow => IsHeader;
}

/// <summary>One source row inside an expanded tool/activity group.</summary>
public sealed record TranscriptToolRow(
    string Name,
    string Detail,
    bool IsThinking = false,
    bool IsStreaming = false,
    bool HasError = false)
{
    public bool IsTool => !IsThinking;

    public bool ShowThinkingIcon => IsThinking && !IsStreaming;

    public bool ShowToolIcon => !IsThinking && !IsStreaming;
}

/// <summary>
/// One card in the conversation timeline. Reused across streaming flushes by <see cref="Key"/>, so
/// a running answer mutates in place instead of recreating the visual tree.
/// </summary>
public sealed partial class TranscriptCardViewModel : ObservableObject
{
    public const double CollapsedUserHeight = 120;
    public const int UserCollapseChars = 280;

    public TranscriptCardViewModel(string key, TranscriptCardKind kind, string partId, long rowId,
        string? turnId = null)
    {
        Key = key;
        Kind = kind;
        PartId = partId;
        RowId = rowId;
        TurnId = turnId;
    }

    /// <summary>Stable identity across flushes (`partId#suffix`).</summary>
    public string Key { get; }

    public TranscriptCardKind Kind { get; }

    public string PartId { get; }

    /// <summary>Absolute transcript row id of the first source row (checkpoint target).</summary>
    public long RowId { get; private set; }

    public string? TurnId { get; private set; }

    /// <summary>
    /// True only when this card was created during a live incremental update (not on initial
    /// session load or history paging), so entrance motion feels calm and never flashes history.
    /// </summary>
    public bool IsLiveInserted { get; internal set; }

    public bool IsUser => Kind == TranscriptCardKind.User;

    public bool IsAssistant => Kind == TranscriptCardKind.Assistant;

    public bool IsThinking => Kind == TranscriptCardKind.Thinking;

    public bool IsTool => Kind == TranscriptCardKind.Tool;

    public bool IsToolGroup => Kind == TranscriptCardKind.ToolGroup;

    public bool IsCompression => Kind == TranscriptCardKind.Compression;

    public bool IsSystem => Kind == TranscriptCardKind.System;

    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    /// <summary>Markdown body for assistant cards (same value as <see cref="Text"/>).</summary>
    [ObservableProperty]
    public partial string Markdown { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Summary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Meta { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ToolName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ToolIcon { get; set; } = "◈";

    [ObservableProperty]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    public partial bool IsStreaming { get; set; }

    [ObservableProperty]
    public partial string DiffBadge { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasDiff { get; set; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    public partial string? RateSummary { get; set; }

    [ObservableProperty]
    public partial bool IsSearchMatch { get; set; }

    [ObservableProperty]
    public partial bool IsActiveSearchMatch { get; set; }

    public ObservableCollection<TranscriptDiffLine> DiffLines { get; } = [];

    public ObservableCollection<TranscriptToolRow> GroupRows { get; } = [];

    public bool HasRateSummary => !string.IsNullOrWhiteSpace(RateSummary);

    public bool HasMeta => !string.IsNullOrWhiteSpace(Meta);

    public bool HasText => Text.Length > 0;

    /// <summary>True when a user bubble exceeds the 120px reading budget.</summary>
    public bool CanCollapse => IsUser &&
        (Text.Length > UserCollapseChars || CountLines(Text) > 5);

    public bool IsBodyVisible => !(IsUser && CanCollapse && !IsExpanded);

    public double UserBodyMaxHeight => IsBodyVisible ? double.PositiveInfinity : CollapsedUserHeight;

    public string ExpandLabel => IsExpanded ? AppStrings.Pick("收起", "Collapse") : AppStrings.Pick("展开", "Expand");

    public string ExpandGlyph => IsExpanded ? "⌃" : "⌄";

    /// <summary>Assistant footer (rate line + soft actions) hides while the answer streams.</summary>
    public bool ShowFooter => !IsStreaming;

    public bool IsSuccess => !HasError;

    /// <summary>Tool bodies are truncated before they reach the visual tree.</summary>
    public string PreviewText => Text.Length <= 2400 ? Text : Text[..2400] + "\n…";

    public string GroupSummary => Summary;

    partial void OnTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasText));
        OnPropertyChanged(nameof(CanCollapse));
        OnPropertyChanged(nameof(IsBodyVisible));
        OnPropertyChanged(nameof(UserBodyMaxHeight));
        OnPropertyChanged(nameof(PreviewText));
    }

    partial void OnSummaryChanged(string value) => OnPropertyChanged(nameof(GroupSummary));

    partial void OnMetaChanged(string value) => OnPropertyChanged(nameof(HasMeta));

    partial void OnRateSummaryChanged(string? value) => OnPropertyChanged(nameof(HasRateSummary));

    partial void OnIsStreamingChanged(bool value) => OnPropertyChanged(nameof(ShowFooter));

    partial void OnHasErrorChanged(bool value) => OnPropertyChanged(nameof(IsSuccess));

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsBodyVisible));
        OnPropertyChanged(nameof(UserBodyMaxHeight));
        OnPropertyChanged(nameof(ExpandLabel));
        OnPropertyChanged(nameof(ExpandGlyph));
    }

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;

    /// <summary>Plain text this card contributes to copy/export actions.</summary>
    public string CopyText => IsThinking
        ? $"思考过程（{Meta}）\n{Text}"
        : Text;

    internal void SetRateSummary(string? summary) => RateSummary = summary;

    /// <summary>Apply a freshly parsed draft without touching the visual values that did not change.</summary>
    internal void Apply(TranscriptCardDraft draft)
    {
        Title = draft.Title;
        Summary = draft.Summary;
        Meta = draft.Meta;
        ToolName = draft.ToolName;
        ToolIcon = draft.ToolIcon;
        HasError = draft.HasError;
        IsStreaming = draft.IsStreaming;
        DiffBadge = draft.DiffBadge;
        HasDiff = draft.HasDiff;
        Text = draft.Text;
        if (IsAssistant) Markdown = draft.Text;

        // A row can be re-identified in place (optimistic row adopted by the server row id, or a
        // turn id that only lands with the final row): keep the checkpoint target current.
        if (RowId != draft.RowId)
        {
            RowId = draft.RowId;
            OnPropertyChanged(nameof(RowId));
        }

        if (!string.Equals(TurnId, draft.TurnId, StringComparison.Ordinal))
        {
            TurnId = draft.TurnId;
            OnPropertyChanged(nameof(TurnId));
        }

        SyncLines(DiffLines, draft.Lines);
        SyncRows(GroupRows, draft.Rows);
    }

    private static void SyncLines(ObservableCollection<TranscriptDiffLine> target,
        IReadOnlyList<TranscriptDiffLine> source)
    {
        var same = target.Count == source.Count;
        for (var i = 0; same && i < source.Count; i++) same = target[i] == source[i];
        if (same) return;
        target.Clear();
        foreach (var line in source) target.Add(line);
    }

    private static void SyncRows(ObservableCollection<TranscriptToolRow> target,
        IReadOnlyList<TranscriptToolRow> source)
    {
        var same = target.Count == source.Count;
        for (var i = 0; same && i < source.Count; i++) same = target[i] == source[i];
        if (same) return;
        target.Clear();
        foreach (var row in source) target.Add(row);
    }

    private static int CountLines(string text)
    {
        var lines = 1;
        foreach (var ch in text)
        {
            if (ch == '\n') lines++;
        }

        return lines;
    }
}

/// <summary>Parsed card payload before it is bound to a reusable <see cref="TranscriptCardViewModel"/>.</summary>
public sealed record TranscriptCardDraft(
    string Key,
    TranscriptCardKind Kind,
    string PartId,
    long RowId,
    string? TurnId,
    string Text,
    string Title,
    string Summary,
    string Meta,
    string ToolName,
    string ToolIcon,
    bool HasError,
    bool IsStreaming,
    string DiffBadge = "",
    bool HasDiff = false,
    IReadOnlyList<TranscriptDiffLine>? DiffLines = null,
    IReadOnlyList<TranscriptToolRow>? GroupRows = null,
    bool ReadOnly = false)
{
    public IReadOnlyList<TranscriptDiffLine> Lines => DiffLines ?? [];

    public IReadOnlyList<TranscriptToolRow> Rows => GroupRows ?? [];
}

/// <summary>
/// Turns the UTF-8 transcript rows into the M7.2 card timeline. Pure model (no Avalonia): the shell
/// binds these cards into StreamMark's virtualized <c>TranscriptView</c>, and every visual rule
/// (thinking capsule, tool aggregation, user collapse, compaction divider) is unit-testable here.
/// </summary>
public sealed partial class TranscriptCardsViewModel : ObservableObject
{
    private readonly Dictionary<string, TranscriptCardViewModel> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedRow> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _rateByTurn = new(StringComparer.Ordinal);
    private IReadOnlyList<ModelDescriptor>? _modelCatalog;

    public void SetModelCatalog(IReadOnlyList<ModelDescriptor>? catalog) => _modelCatalog = catalog;

    private sealed record CachedRow(string Text, TranscriptRole Role, string? ToolName, string? Kind,
        bool IsStreaming, IReadOnlyList<TranscriptCardDraft> Drafts, long RowId, string? TurnId);

    // Reusable per-Sync scratch buffers. Sync only ever runs on the UI thread, so a flat 33ms tick
    // over the 300-row window no longer allocates four fresh collections.
    private readonly List<TranscriptCardDraft> _scratchDrafts = [];
    private readonly List<TranscriptCardDraft> _scratchAggregated = [];
    private readonly HashSet<string> _scratchSeen = new(StringComparer.Ordinal);
    private readonly List<TranscriptCardViewModel> _scratchNext = [];
    private readonly HashSet<string> _scratchKeepKeys = new(StringComparer.Ordinal);
    private readonly List<string> _scratchStale = [];

    public ObservableCollection<TranscriptCardViewModel> Cards { get; } = [];

    /// <summary>Raised after every sync so the renderer can patch its virtualized entries.</summary>
    public event Action? Changed;

    public int CardCount => Cards.Count;

    public int TotalChars { get; private set; }

    /// <summary>Cards of the newest assistant answer (footer/rate line targets).</summary>
    public TranscriptCardViewModel? LastAssistant =>
        Cards.LastOrDefault(card => card.IsAssistant);

    /// <summary>Replace the timeline from a resident transcript window.</summary>
    public void Sync(IReadOnlyList<TranscriptMessage> rows, int windowStart) =>
        Sync(rows, windowStart, animateNewCards: false);

    /// <summary>Replace the timeline from a resident transcript window, optionally flagging newly added cards for live entrance motion.</summary>
    public void Sync(IReadOnlyList<TranscriptMessage> rows, int windowStart, bool animateNewCards)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var drafts = _scratchDrafts;
        var seen = _scratchSeen;
        var next = _scratchNext;
        var keepKeys = _scratchKeepKeys;
        drafts.Clear();
        seen.Clear();
        next.Clear();
        keepKeys.Clear();

        try
        {
            var totalChars = 0;
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (string.IsNullOrEmpty(row.PartId)) continue;
                if (!seen.Add(row.PartId)) continue;
                drafts.AddRange(DraftsFor(row, windowStart + i));
                totalChars += row.Text.Length;
            }

            TotalChars = totalChars;

            // Aggregate consecutive thinking / tool trace runs into one calm collapsible step group.
            var normalized = AggregateTraceRuns(drafts, _scratchAggregated);

            foreach (var draft in normalized)
            {
                if (!_byKey.TryGetValue(draft.Key, out var card))
                {
                    card = new TranscriptCardViewModel(draft.Key, draft.Kind, draft.PartId, draft.RowId,
                        draft.TurnId)
                    {
                        IsLiveInserted = animateNewCards,
                    };
                    _byKey[draft.Key] = card;
                }

                card.Apply(draft);
                if (card.IsAssistant && card.TurnId is { Length: > 0 } turn &&
                    _rateByTurn.TryGetValue(turn, out var rate))
                {
                    card.SetRateSummary(rate);
                }

                next.Add(card);
                keepKeys.Add(card.Key);
            }

            // Drop cards (and parsed drafts) that left the window: a long session must not grow the
            // side caches while the resident window stays capped at 300 rows.
            if (_byKey.Count != keepKeys.Count)
            {
                var stale = _scratchStale;
                foreach (var key in _byKey.Keys)
                {
                    if (!keepKeys.Contains(key)) stale.Add(key);
                }
                foreach (var key in stale) _byKey.Remove(key);
                stale.Clear();
            }

            if (_cache.Count > seen.Count)
            {
                var stale = _scratchStale;
                foreach (var key in _cache.Keys)
                {
                    if (!seen.Contains(key)) stale.Add(key);
                }
                foreach (var key in stale) _cache.Remove(key);
                stale.Clear();
            }

            if (_rateByTurn.Count > 120)
            {
                var stale = _scratchStale;
                var drop = _rateByTurn.Count - 120;
                foreach (var key in _rateByTurn.Keys)
                {
                    if (stale.Count >= drop) break;
                    stale.Add(key);
                }
                foreach (var key in stale) _rateByTurn.Remove(key);
                stale.Clear();
            }

            ApplyCollectionOrder(next);
        }
        finally
        {
            // Never keep ViewModel/draft/key references alive on the scratch lists across a sync
            // (or a session switch / Clear()).
            drafts.Clear();
            _scratchAggregated.Clear();
            next.Clear();
            keepKeys.Clear();
            _scratchSeen.Clear();
            _scratchStale.Clear();
        }

        OnPropertyChanged(nameof(CardCount));
        Changed?.Invoke();
    }

    /// <summary>Attach a turn's rate summary to its assistant card (or the running answer).</summary>
    public void ApplyTurnMetrics(TurnMetricsDto metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        var rate = string.IsNullOrWhiteSpace(metrics.RateSummary)
            ? TranscriptRowViewModel.FormatTurnRateSummary(metrics, _modelCatalog)
            : ModelDisplayFormatter.FormatRateSummary(metrics.RateSummary, _modelCatalog);
        if (!string.IsNullOrEmpty(metrics.TurnId)) _rateByTurn[metrics.TurnId] = rate;

        var target = (!string.IsNullOrEmpty(metrics.TurnId)
                         ? Cards.LastOrDefault(card => card.IsAssistant && card.TurnId == metrics.TurnId)
                         : null)
                     ?? (metrics.IsRunning
                         ? Cards.LastOrDefault(card => card.IsAssistant && card.IsStreaming)
                         : null);
        target?.SetRateSummary(rate);
    }

    /// <summary>Seed the cards after <c>session.turnMetrics</c> returns the recent turn history.</summary>
    public void ApplyTurnMetrics(IEnumerable<TurnMetricsDto> history)
    {
        foreach (var metrics in history) ApplyTurnMetrics(metrics);
    }

    public void Clear()
    {
        _cache.Clear();
        _byKey.Clear();
        _rateByTurn.Clear();
        _scratchDrafts.Clear();
        _scratchAggregated.Clear();
        _scratchSeen.Clear();
        _scratchNext.Clear();
        _scratchKeepKeys.Clear();
        _scratchStale.Clear();
        TotalChars = 0;
        Cards.Clear();
        Changed?.Invoke();
    }

    private void ApplyCollectionOrder(IReadOnlyList<TranscriptCardViewModel> next)
    {
        var prefix = 0;
        while (prefix < Cards.Count && prefix < next.Count &&
               string.Equals(Cards[prefix].Key, next[prefix].Key, StringComparison.Ordinal))
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < Cards.Count - prefix && suffix < next.Count - prefix &&
               string.Equals(Cards[Cards.Count - 1 - suffix].Key, next[next.Count - 1 - suffix].Key,
                   StringComparison.Ordinal))
        {
            suffix++;
        }

        // Remove the middle slice [prefix, Cards.Count - suffix), then insert the new middle.
        for (var i = Cards.Count - suffix - 1; i >= prefix; i--) Cards.RemoveAt(i);
        for (var i = prefix; i < next.Count - suffix; i++) Cards.Insert(i, next[i]);
    }

    private IReadOnlyList<TranscriptCardDraft> DraftsFor(TranscriptMessage row, long rowId)
    {
        if (_cache.TryGetValue(row.PartId, out var cached) &&
            string.Equals(cached.Text, row.Text, StringComparison.Ordinal) &&
            cached.Role == row.Role &&
            string.Equals(cached.ToolName, row.ToolName, StringComparison.Ordinal) &&
            string.Equals(cached.Kind, row.Kind, StringComparison.Ordinal) &&
            cached.IsStreaming == row.IsStreaming)
        {
            // Unchanged row (the normal case for a 300-row window on a 33ms tick): hand back the
            // cached drafts untouched, zero allocations, unless the row position/identity moved.
            if (cached.RowId == rowId &&
                string.Equals(cached.TurnId, row.TurnId, StringComparison.Ordinal))
            {
                return cached.Drafts;
            }

            var rebound = CloneDrafts(cached.Drafts, rowId, row.TurnId);
            _cache[row.PartId] = cached with { Drafts = rebound, RowId = rowId, TurnId = row.TurnId };
            return rebound;
        }

        var drafts = Parse(row, rowId);
        _cache[row.PartId] = new CachedRow(row.Text, row.Role, row.ToolName, row.Kind, row.IsStreaming,
            drafts, rowId, row.TurnId);
        return drafts;
    }

    private static TranscriptCardDraft[] CloneDrafts(IReadOnlyList<TranscriptCardDraft> drafts, long rowId,
        string? turnId)
    {
        var clone = new TranscriptCardDraft[drafts.Count];
        for (var i = 0; i < clone.Length; i++)
        {
            clone[i] = drafts[i] with { RowId = rowId, TurnId = turnId };
        }
        return clone;
    }

    private static List<TranscriptCardDraft> Parse(TranscriptMessage row, long rowId)
    {
        var list = new List<TranscriptCardDraft>(2);
        switch (row.Role)
        {
            case TranscriptRole.User:
                list.Add(new TranscriptCardDraft(
                    row.PartId + "#user", TranscriptCardKind.User, row.PartId, rowId, row.TurnId,
                    row.Text, "你", string.Empty, string.Empty, string.Empty, "◉", false,
                    row.IsStreaming));
                break;

            case TranscriptRole.Tool:
                list.Add(ToolDraft(row, rowId));
                break;

            case TranscriptRole.System:
                if (string.IsNullOrWhiteSpace(row.Text)) break;
                list.Add(IsCompaction(row.Text)
                    ? CompressionDraft(row, rowId)
                    : new TranscriptCardDraft(
                        row.PartId + "#system", TranscriptCardKind.System, row.PartId, rowId, row.TurnId,
                        row.Text, "系统", FirstLine(row.Text), string.Empty, string.Empty, "⚙", false,
                        row.IsStreaming));
                break;

            default:
                var isReasoning = string.Equals(row.Kind, "reasoning", StringComparison.OrdinalIgnoreCase);
                var thinking = ThinkingParser.Split(row.Text);
                if (thinking.HasThinking || isReasoning)
                {
                    list.Add(new TranscriptCardDraft(
                        row.PartId + "#thinking", TranscriptCardKind.Thinking, row.PartId, rowId,
                        row.TurnId,
                        thinking.HasThinking ? thinking.Thinking : row.Text.Trim(),
                        "思考过程", string.Empty, thinking.HasThinking ? thinking.DurationLabel : string.Empty,
                        string.Empty, "🧠", false, row.IsStreaming));
                }

                if (!isReasoning && !string.IsNullOrWhiteSpace(thinking.Body))
                {
                    list.Add(new TranscriptCardDraft(
                        row.PartId + "#assistant", TranscriptCardKind.Assistant, row.PartId, rowId,
                        row.TurnId, thinking.Body, "回答", string.Empty, string.Empty, string.Empty, "◆",
                        false, row.IsStreaming));
                }

                break;
        }

        return list;
    }

    private static TranscriptCardDraft ToolDraft(TranscriptMessage row, long rowId)
    {
        var name = ShortToolName(row.ToolName);
        var icon = ToolIconFor(name);
        var summary = ToolSummary(name, row.Text);
        var (added, removed) = DiffStats(row.Text);
        // Only diff-capable tools (or an explicit unified diff body) get the +N -M badge; a shell
        // command's own flags must never look like a file change.
        var hasDiff = (name is "Edit" or "Write" or "Patch" or "ApplyPatch" ||
                       row.Text.Contains("diff --git", StringComparison.Ordinal) ||
                       row.Text.Contains("\n@@ ", StringComparison.Ordinal)) &&
                      (added > 0 || removed > 0);
        var error = LooksLikeError(row.Text);
        var readOnly = IsReadOnlyTool(name);
        return new TranscriptCardDraft(
            row.PartId + "#tool", TranscriptCardKind.Tool, row.PartId, rowId, row.TurnId,
            row.Text, name, summary, ContentLengthLabel(row.Text), name, icon, error, row.IsStreaming,
            hasDiff ? $"+{added} -{removed}" : string.Empty, hasDiff,
            hasDiff ? DiffLines(row.Text) : null, null, readOnly);
    }

    private static TranscriptCardDraft CompressionDraft(TranscriptMessage row, long rowId)
    {
        var (before, after, duration) = CompactionParser.Parse(row.Text);
        var meta = string.IsNullOrEmpty(before)
            ? duration
            : $"{before} → {after}" + (string.IsNullOrEmpty(duration) ? string.Empty : $" · {duration}");
        return new TranscriptCardDraft(
            row.PartId + "#compaction", TranscriptCardKind.Compression, row.PartId, rowId, row.TurnId,
            row.Text, "上下文已压缩", "上下文已压缩", meta, string.Empty, "⇣", false, row.IsStreaming);
    }

    private static bool IsTraceDraft(TranscriptCardDraft draft) =>
        draft.Kind is TranscriptCardKind.Thinking or TranscriptCardKind.Tool;

    private static List<TranscriptCardDraft> AggregateTraceRuns(List<TranscriptCardDraft> drafts,
        List<TranscriptCardDraft> result)
    {
        result.Clear();
        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            if (!IsTraceDraft(draft))
            {
                result.Add(draft);
                continue;
            }

            var end = i;
            while (end + 1 < drafts.Count && IsTraceDraft(drafts[end + 1]))
            {
                end++;
            }

            var count = end - i + 1;
            if (count == 1)
            {
                result.Add(draft);
                i = end;
                continue;
            }

            var run = drafts.GetRange(i, count);
            var allReadOnlyTools = run.All(item => item.Kind == TranscriptCardKind.Tool && item.ReadOnly);
            var anyStreaming = run.Any(item => item.IsStreaming);
            var anyError = run.Any(item => item.HasError);

            if (allReadOnlyTools)
            {
                var files = 0;
                var searches = 0;
                var rows = new List<TranscriptToolRow>(count);
                foreach (var tool in run)
                {
                    var name = tool.ToolName;
                    if (IsSearchTool(name)) searches++;
                    else files += CountPathLines(tool.Text);
                    rows.Add(new TranscriptToolRow(name, tool.Summary, false, tool.IsStreaming, tool.HasError));
                }

                var parts = new List<string>(2);
                if (files > 0) parts.Add($"探索了 {files} 个文件");
                if (searches > 0) parts.Add($"{searches} 次搜索");
                if (parts.Count == 0) parts.Add($"{count} 次只读调用");

                var summary = anyStreaming
                    ? ActiveStepSummary(run)
                    : string.Join(" · ", parts);

                var key = run[0].PartId + "#toolgroup";
                result.Add(new TranscriptCardDraft(
                    key, TranscriptCardKind.ToolGroup, run[0].PartId, run[0].RowId, run[0].TurnId,
                    string.Join("\n", run.Select(tool => tool.Text)), summary,
                    summary,
                    $"{count} 次", string.Empty, "⌕", anyError, anyStreaming,
                    string.Empty, false, null, rows));
                i = end;
                continue;
            }

            var thinkingCount = 0;
            var toolCount = 0;
            var shellCount = 0;
            var editCount = 0;
            var readOnlyCount = 0;
            var totalAdded = 0;
            var totalRemoved = 0;
            var traceRows = new List<TranscriptToolRow>(count);
            var combinedText = new StringBuilder();

            foreach (var item in run)
            {
                if (combinedText.Length > 0) combinedText.AppendLine().AppendLine("---");
                if (item.Kind == TranscriptCardKind.Thinking)
                {
                    thinkingCount++;
                    var detail = SummarizeThinkingLine(item.Text);
                    traceRows.Add(new TranscriptToolRow("思考", detail, IsThinking: true,
                        IsStreaming: item.IsStreaming, HasError: false));
                    combinedText.AppendLine("[思考过程]").AppendLine(item.Text);
                }
                else
                {
                    toolCount++;
                    if (IsShellTool(item.ToolName)) shellCount++;
                    else if (IsEditTool(item.ToolName)) editCount++;
                    else if (item.ReadOnly) readOnlyCount++;

                    if (item.HasDiff)
                    {
                        var (added, removed) = DiffStats(item.Text);
                        totalAdded += added;
                        totalRemoved += removed;
                    }

                    var detail = item.HasDiff && !string.IsNullOrEmpty(item.DiffBadge)
                        ? string.IsNullOrEmpty(item.Summary)
                            ? item.DiffBadge
                            : $"{item.Summary} · {item.DiffBadge}"
                        : item.Summary;
                    traceRows.Add(new TranscriptToolRow(item.ToolName, detail, IsThinking: false,
                        IsStreaming: item.IsStreaming, HasError: item.HasError));
                    combinedText.Append('[').Append(item.ToolName).AppendLine("]").AppendLine(item.Text);
                }
            }

            var groupSummary = anyStreaming
                ? ActiveStepSummary(run)
                : CompletedTraceSummary(thinkingCount, toolCount, shellCount, editCount, readOnlyCount);
            var diffSummary = totalAdded > 0 || totalRemoved > 0
                ? $"+{totalAdded} -{totalRemoved}"
                : string.Empty;
            var meta = string.IsNullOrEmpty(diffSummary)
                ? $"{count} 步"
                : $"{count} 步 · {diffSummary}";

            var groupKey = run[0].PartId + "#toolgroup";
            result.Add(new TranscriptCardDraft(
                groupKey, TranscriptCardKind.ToolGroup, run[0].PartId, run[0].RowId, run[0].TurnId,
                combinedText.ToString().TrimEnd(), groupSummary, groupSummary, meta,
                string.Empty, "◈", anyError, anyStreaming,
                diffSummary, totalAdded > 0 || totalRemoved > 0, null, traceRows));
            i = end;
        }

        return result;
    }

    private static string ActiveStepSummary(IReadOnlyList<TranscriptCardDraft> run)
    {
        var active = run.LastOrDefault(item => item.IsStreaming) ?? run[^1];
        if (active.Kind == TranscriptCardKind.Thinking) return "正在思考…";
        return FormatActiveToolLabel(active.ToolName, active.Summary);
    }

    internal static string FormatActiveToolLabel(string toolName, string? summary)
    {
        var verb = toolName switch
        {
            "Bash" or "Shell" or "Execute" or "Terminal" => AppStrings.Pick("正在运行命令", "Running command"),
            "Read" or "View" or "Open" => AppStrings.Pick("正在读取文件", "Reading file"),
            "Edit" or "Write" or "Patch" or "ApplyPatch" or "NotebookEdit" => AppStrings.Pick("正在修改文件", "Editing file"),
            "Search" or "Grep" or "Find" or "Glob" or "List" or "LS" => AppStrings.Pick("正在搜索代码", "Searching code"),
            "WebSearch" or "WebFetch" => AppStrings.Pick("正在检索网页", "Searching web"),
            _ => string.IsNullOrWhiteSpace(toolName)
                ? AppStrings.Pick("正在执行工具", "Running tool")
                : AppStrings.Pick($"正在调用 {toolName}", $"Running {toolName}"),
        };

        if (string.IsNullOrWhiteSpace(summary)) return verb + "…";
        var compact = summary.Length <= 56 ? summary : summary[..56] + "…";
        return $"{verb} · {compact}";
    }

    private static string CompletedTraceSummary(int thinkingCount, int toolCount, int shellCount,
        int editCount, int readOnlyCount)
    {
        if (AppStrings.IsEnglish)
        {
            if (toolCount == 0) return $"Reasoning · {thinkingCount} step(s)";
            if (thinkingCount == 0)
            {
                if (shellCount == toolCount) return $"Ran {shellCount} command(s)";
                if (editCount == toolCount) return $"Edited {editCount} file(s)";
                return $"Completed {toolCount} action(s)";
            }
            if (shellCount == toolCount) return $"Thought & ran {shellCount} command(s)";
            if (editCount == toolCount) return $"Thought & edited {editCount} file(s)";
            if (readOnlyCount == toolCount) return $"Thought & explored {readOnlyCount} item(s)";
            return $"Thought & completed {toolCount} action(s)";
        }

        if (toolCount == 0) return $"思考过程 · {thinkingCount} 段";
        if (thinkingCount == 0)
        {
            if (shellCount == toolCount) return $"执行了 {shellCount} 次命令";
            if (editCount == toolCount) return $"修改了 {editCount} 处文件";
            return $"执行了 {toolCount} 项操作";
        }

        if (shellCount == toolCount) return $"已思考并执行 {shellCount} 次命令";
        if (editCount == toolCount) return $"已思考并修改 {editCount} 处文件";
        if (readOnlyCount == toolCount) return $"已思考并探索 {readOnlyCount} 项";
        return $"已思考并执行 {toolCount} 次操作";
    }

    private static string SummarizeThinkingLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "推理过程";
        var line = FirstLine(text);
        if (line.Length == 0) return "推理过程";
        return line.Length <= 84 ? line : line[..84] + "…";
    }

    private static bool IsShellTool(string name) => name is
        "Bash" or "Shell" or "Execute" or "Terminal";

    private static bool IsEditTool(string name) => name is
        "Edit" or "Write" or "Patch" or "ApplyPatch" or "NotebookEdit";

    private static bool IsCompaction(string text) =>
        text.Contains("compaction", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("compacted", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("压缩", StringComparison.Ordinal);

    private static bool IsSearchTool(string name) => name is
        "Search" or "Grep" or "WebSearch" or "WebFetch" or "Find" or "Glob" or "List" or "LS";

    private static bool IsReadOnlyTool(string name) => name is
        "Read" or "View" or "Open" or "Search" or "Grep" or "WebSearch" or "WebFetch" or "Find" or
        "Glob" or "List" or "LS" or "TodoRead";

    private static string ShortToolName(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return "tool";
        var name = toolName.Trim();
        if (name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            var parts = name.Split("__", StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3) return parts[^1];
        }

        return name;
    }

    private static string ToolIconFor(string name) => name switch
    {
        "Read" or "View" or "Open" => "▤",
        "Edit" or "Write" or "Patch" or "ApplyPatch" => "✎",
        "Shell" or "Bash" or "Execute" or "Terminal" => "›_",
        "Search" or "Grep" or "WebSearch" or "WebFetch" or "Find" or "Glob" or "List" or "LS" => "⌕",
        _ => "◈",
    };

    private static string ToolSummary(string name, string text)
    {
        if (TryExtractJsonToolSummary(name, text, out var jsonSummary))
        {
            return jsonSummary.Length <= 110 ? jsonSummary : jsonSummary[..110] + "…";
        }

        var first = FirstLine(text);
        if (first.StartsWith("$ ", StringComparison.Ordinal)) first = first[2..];
        if (name is "Read" or "View" or "Open" or "Glob" or "List" or "LS")
        {
            var fileCount = FileCountPattern().Match(text);
            if (fileCount.Success) first = $"{fileCount.Groups[1].Value} 个文件";
            else if (CountPathLines(text) > 1) first = $"{CountPathLines(text)} 个文件";
        }
        return first.Length <= 110 ? first : first[..110] + "…";
    }

    private static bool TryExtractJsonToolSummary(string name, string text, out string summary)
    {
        summary = string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith('{')) return false;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            var root = doc.RootElement;

            if (IsShellTool(name))
            {
                if (TryGetJsonString(root, "description", out var desc))
                {
                    summary = CollapseWhitespace(desc);
                    return true;
                }
                if (TryGetJsonString(root, "command", out var cmd))
                {
                    summary = CollapseWhitespace(cmd);
                    return true;
                }
            }

            if (name is "Read" or "View" or "Open" or "Edit" or "Write" or "Patch" or "ApplyPatch" or "NotebookEdit")
            {
                if (TryGetFirstJsonString(root, out var filePath, "file_path", "path", "target_file", "notebook_path"))
                {
                    summary = ShortenPath(filePath);
                    return true;
                }
            }

            if (IsSearchTool(name))
            {
                if (TryGetFirstJsonString(root, out var query, "pattern", "query", "url"))
                {
                    if (TryGetFirstJsonString(root, out var scopePath, "path", "directory"))
                    {
                        summary = $"{CollapseWhitespace(query)} · {ShortenPath(scopePath)}";
                    }
                    else
                    {
                        summary = CollapseWhitespace(query);
                    }
                    return true;
                }
                if (TryGetFirstJsonString(root, out var dirPath, "path", "directory"))
                {
                    summary = ShortenPath(dirPath);
                    return true;
                }
            }

            if (TryGetFirstJsonString(root, out var fallback,
                    "description", "summary", "prompt", "command", "file_path", "path", "query", "pattern", "url"))
            {
                summary = fallback.Contains('/') || fallback.Contains('\\')
                    ? ShortenPath(fallback)
                    : CollapseWhitespace(fallback);
                return true;
            }
        }
        catch (JsonException)
        {
            // Streaming tool arguments may be truncated mid-JSON; extract the first readable string key safely.
            var match = PartialJsonSummaryPattern().Match(trimmed);
            if (match.Success)
            {
                var raw = match.Groups["val"].Value
                    .Replace("\\\"", "\"", StringComparison.Ordinal)
                    .Replace("\\\\", "\\", StringComparison.Ordinal)
                    .Replace("\\n", " ", StringComparison.Ordinal);
                var cleaned = CollapseWhitespace(raw);
                if (cleaned.Length > 0)
                {
                    summary = match.Groups["key"].Value is "file_path" or "path" or "target_file"
                        ? ShortenPath(cleaned)
                        : cleaned;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryGetJsonString(JsonElement obj, string key, out string value)
    {
        if (obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString()?.Trim();
            if (!string.IsNullOrEmpty(s))
            {
                value = s;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private static bool TryGetFirstJsonString(JsonElement obj, out string value, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryGetJsonString(obj, key, out value)) return true;
        }
        value = string.Empty;
        return false;
    }

    private static string ShortenPath(string rawPath)
    {
        var normalized = rawPath.Trim().Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length <= 2) return normalized;
        return $"{segments[^2]}/{segments[^1]}";
    }

    private static string CollapseWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        var prevSpace = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString();
    }

    private static string ContentLengthLabel(string text) =>
        text.Length >= 1024 ? $"{text.Length / 1024.0:0.#} KB" : $"{text.Length} B";

    private static bool LooksLikeError(string text) =>
        text.Contains("\"isError\":true", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("error:", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("权限被拒绝", StringComparison.Ordinal);

    private static int CountPathLines(string text)
    {
        var count = 0;
        foreach (var line in text.Split('\n'))
        {
            var value = line.Trim();
            if (value.Length == 0 || value.StartsWith('—') || value.StartsWith('>') ||
                value.StartsWith('$')) continue;
            if (value.Contains('/') || value.Contains('\\')) count++;
        }

        return count == 0 ? 1 : count;
    }

    private static (int Added, int Removed) DiffStats(string text)
    {
        var added = 0;
        var removed = 0;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("+++", StringComparison.Ordinal) ||
                line.StartsWith("---", StringComparison.Ordinal)) continue;
            if (line.StartsWith('+')) added++;
            else if (line.StartsWith('-')) removed++;
        }

        return (added, removed);
    }

    private static IReadOnlyList<TranscriptDiffLine> DiffLines(string text)
    {
        var lines = new List<TranscriptDiffLine>();
        foreach (var line in text.Split('\n'))
        {
            if (lines.Count >= 300) break;
            if (line.StartsWith("+++", StringComparison.Ordinal) ||
                line.StartsWith("---", StringComparison.Ordinal) ||
                line.StartsWith("diff --git", StringComparison.Ordinal) ||
                line.StartsWith("@@", StringComparison.Ordinal))
            {
                lines.Add(new TranscriptDiffLine(line, false, false, true));
            }
            else if (line.StartsWith('+'))
            {
                lines.Add(new TranscriptDiffLine(line, true, false, false));
            }
            else if (line.StartsWith('-'))
            {
                lines.Add(new TranscriptDiffLine(line, false, true, false));
            }
            else
            {
                lines.Add(new TranscriptDiffLine(line, false, false, false));
            }
        }

        return lines;
    }

    private static string FirstLine(string text)
    {
        var index = text.IndexOf('\n');
        return (index < 0 ? text : text[..index]).Trim();
    }

    [GeneratedRegex(@"(\d+)\s+files?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileCountPattern();

    [GeneratedRegex("""\"(?<key>description|command|file_path|path|target_file|pattern|query|url)\"\s*:\s*\"(?<val>(?:[^\"\\]|\\.){1,160})""",
        RegexOptions.CultureInvariant)]
    private static partial Regex PartialJsonSummaryPattern();
}

/// <summary>
/// Splits the agent's leading `&gt; 🧠 Thinking · 7s` blockquote from the answer body so the shell can
/// render it as a collapsed reasoning capsule.
/// </summary>
public static partial class ThinkingParser
{
    public sealed record Result(bool HasThinking, string Thinking, string Body, string DurationLabel);

    public static Result Split(string text)
    {
        if (string.IsNullOrEmpty(text)) return new Result(false, string.Empty, string.Empty, string.Empty);

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var index = 0;
        while (index < lines.Length && lines[index].Trim().Length == 0) index++;
        if (index >= lines.Length || !lines[index].TrimStart().StartsWith('>'))
        {
            return new Result(false, string.Empty, text, string.Empty);
        }

        var header = lines[index].TrimStart().TrimStart('>').Trim();
        if (!header.Contains("thinking", StringComparison.OrdinalIgnoreCase) &&
            !header.Contains("思考", StringComparison.Ordinal) &&
            !header.Contains("reasoning", StringComparison.OrdinalIgnoreCase))
        {
            return new Result(false, string.Empty, text, string.Empty);
        }

        var builder = new StringBuilder();
        var cursor = index;
        while (cursor < lines.Length)
        {
            var line = lines[cursor];
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith('>'))
            {
                var content = trimmed.TrimStart('>');
                if (content.StartsWith(' ')) content = content[1..];
                if (builder.Length > 0) builder.Append('\n');
                builder.Append(content);
                cursor++;
                continue;
            }

            if (trimmed.Length == 0 && cursor + 1 < lines.Length &&
                lines[cursor + 1].TrimStart().StartsWith('>'))
            {
                cursor++;
                continue;
            }

            break;
        }

        // Drop the "Thinking · Ns" header line itself from the reasoning body.
        var body = builder.ToString();
        var firstBreak = body.IndexOf('\n');
        if (firstBreak >= 0 && IsHeaderLine(body[..firstBreak])) body = body[(firstBreak + 1)..];
        else if (IsHeaderLine(body)) body = string.Empty;

        var rest = string.Join('\n', lines[cursor..]).TrimStart('\n');
        var duration = ExtractDuration(header);
        return new Result(true, body.Trim(), rest, duration);
    }

    private static bool IsHeaderLine(string line) =>
        line.Contains("thinking", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("思考", StringComparison.Ordinal) ||
        line.Contains("reasoning", StringComparison.OrdinalIgnoreCase);

    private static string ExtractDuration(string header)
    {
        var match = DurationPattern().Match(header);
        if (!match.Success) return string.Empty;
        var unit = match.Groups[2].Value;
        return unit == "ms" ? $"{match.Groups[1].Value}ms" : $"{match.Groups[1].Value}s";
    }

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(ms|s|秒)", RegexOptions.CultureInvariant)]
    internal static partial Regex DurationPattern();
}

/// <summary>Parses the compaction divider numbers (`before → after · duration`).</summary>
public static partial class CompactionParser
{
    public sealed record Result(string Before, string After, string Duration);

    public static (string Before, string After, string Duration) Parse(string text)
    {
        var arrow = ArrowPattern().Match(text);
        var duration = ThinkingParser.DurationPattern().Match(text);
        var durationLabel = duration.Success
            ? duration.Groups[2].Value == "ms"
                ? $"{duration.Groups[1].Value}ms"
                : $"{duration.Groups[1].Value}s"
            : string.Empty;
        return arrow.Success
            ? (Compact(arrow.Groups[1].Value), Compact(arrow.Groups[2].Value), durationLabel)
            : (string.Empty, string.Empty, durationLabel);
    }

    [GeneratedRegex(@"([\d.,]+\s*[kKmM千]?)\s*(?:→|->|=>|至)\s*([\d.,]+\s*[kKmM千]?)", RegexOptions.CultureInvariant)]
    private static partial Regex ArrowPattern();

    private static string Compact(string value) =>
        value.Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("千", "k", StringComparison.Ordinal);
}
