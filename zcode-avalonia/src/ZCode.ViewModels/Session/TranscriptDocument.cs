using System.Text;
using ZCode.Domain.Models;

namespace ZCode.ViewModels.Session;

/// <summary>
/// Resident transcript window. At most <see cref="MaxResidentRows"/> rows are held (default 300);
/// the window slides with <c>rowsRange</c> when paging up or when live deltas arrive at the tail.
/// Pure model: no Avalonia, no RPC, fully unit-testable.
/// </summary>
public sealed class TranscriptDocument
{
    private sealed class Row
    {
        public required string PartId { get; set; }
        public required TranscriptRole Role { get; init; }
        public required StringBuilder Text { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public string? ToolName { get; set; }
        public string? TurnId { get; set; }
        public string? Kind { get; set; }
        public bool IsStreaming { get; set; }
        public int? RowId { get; set; }
    }

    private readonly List<Row> _rows = [];

    public TranscriptDocument(int maxResidentRows = 300)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxResidentRows, 1);
        MaxResidentRows = maxResidentRows;
    }

    public int MaxResidentRows { get; }

    public int WindowStart { get; private set; }

    public int TotalRows { get; private set; }

    public bool HasMoreBefore { get; private set; }

    public int ResidentCount => _rows.Count;

    public int WindowEnd => WindowStart + _rows.Count;

    /// <summary>Rows dropped from the head because the resident cap was reached.</summary>
    public int TrimmedFromHead { get; private set; }

    /// <summary>Rows dropped from the tail after paging up (window slid backwards).</summary>
    public int TrimmedFromTail { get; private set; }

    /// <summary>First resident row id when known, otherwise <see cref="WindowStart"/>.</summary>
    public int FirstLoadedRowId => _rows.Count > 0 && _rows[0].RowId is { } id ? id : WindowStart;

    public void Reset(IEnumerable<TranscriptMessage> messages, int windowStart, int totalRows, bool hasMoreBefore)
    {
        _rows.Clear();
        var indexByPartId = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (string.IsNullOrEmpty(message.PartId)) continue;
            var row = CreateRow(message);
            // Pages and live rows can overlap; dedupe by partId keeping the latest occurrence in order.
            if (indexByPartId.TryGetValue(message.PartId, out var existingIndex))
            {
                _rows[existingIndex] = row;
            }
            else
            {
                indexByPartId[message.PartId] = _rows.Count;
                _rows.Add(row);
            }
        }

        var safeStart = Math.Max(0, windowStart);
        var dropped = _rows.Count - MaxResidentRows;
        if (dropped > 0)
        {
            _rows.RemoveRange(0, dropped);
            TrimmedFromHead = dropped;
            WindowStart = _rows.Count > 0 && _rows[0].RowId is { } firstId
                ? Math.Max(0, firstId)
                : safeStart + dropped;
            HasMoreBefore = true;
        }
        else
        {
            TrimmedFromHead = 0;
            WindowStart = safeStart;
            HasMoreBefore = hasMoreBefore;
        }

        TotalRows = Math.Max(totalRows, WindowEnd);
        TrimmedFromTail = 0;
    }

    /// <summary>
    /// Insert an older page ahead of the window and slide it forward to the resident cap.
    /// Rows already resident are ignored (dedupe by partId, the client-side identity).
    /// </summary>
    public bool PrependOlder(IReadOnlyList<TranscriptMessage> page, int pageStart, bool hasMoreBefore)
    {
        if (page.Count == 0) return false;

        var existing = new HashSet<string>(_rows.Select(row => row.PartId), StringComparer.Ordinal);
        var older = new List<Row>(page.Count);
        foreach (var message in page)
        {
            if (!existing.Add(message.PartId)) continue;
            older.Add(CreateRow(message));
        }

        if (older.Count == 0) return false;

        older.AddRange(_rows);
        _rows.Clear();
        _rows.AddRange(older);
        WindowStart = Math.Max(0, pageStart);
        HasMoreBefore = hasMoreBefore;
        TrimFromTail();
        return true;
    }

    /// <summary>
    /// Apply a whole-row state from <c>row.appended</c> / <c>row.upserted</c>. The row text is
    /// authoritative (never a delta), so an upsert replaces rather than appends.
    /// </summary>
    public bool UpsertRow(TranscriptMessage message, int? rowId = null)
    {
        if (string.IsNullOrEmpty(message.PartId)) return false;

        var existing = Find(message.PartId);
        if (existing is not null)
        {
            if (message.Text.Length >= existing.Text.Length && existing.Text.ToString() != message.Text)
            {
                existing.Text.Clear();
                existing.Text.Append(message.Text);
            }

            existing.IsStreaming = message.IsStreaming;
            if (rowId.HasValue) existing.RowId = rowId.Value;
            if (!string.IsNullOrEmpty(message.Kind)) existing.Kind = message.Kind;
            if (!string.IsNullOrEmpty(message.TurnId)) existing.TurnId = message.TurnId;
            if (!string.IsNullOrEmpty(message.ToolName)) existing.ToolName = message.ToolName;
            return true;
        }

        var row = CreateRow(message);
        row.RowId = rowId;
        _rows.Add(row);
        EnsureTailWindow();
        TotalRows = Math.Max(TotalRows, WindowEnd);
        return true;
    }

    public bool Contains(string partId) => Find(partId) is not null;

    /// <summary>
    /// Apply <c>row.removed</c> with official <c>apply.ts</c> semantics: revoke every resident row
    /// whose absolute <c>rowId</c> is <c>&gt;= fromRowId</c>.
    /// <para>
    /// A cutoff at or before the first resident row means the whole resident window is gone (an
    /// edit/retry truncated history the client cannot reconstruct locally): the document empties and
    /// reports "nothing loaded" so the caller reloads the tail page.
    /// </para>
    /// </summary>
    /// <returns>Number of resident rows removed.</returns>
    public int RemoveFromRowId(int fromRowId)
    {
        if (fromRowId <= FirstLoadedRowId && _rows.Count > 0)
        {
            var cleared = _rows.Count;
            _rows.Clear();
            WindowStart = 0;
            TotalRows = 0;
            HasMoreBefore = false;
            TrimmedFromHead = 0;
            TrimmedFromTail = 0;
            return cleared;
        }

        // Truncate from the first row at/after fromRowId onward, including any trailing synthetic
        // (RowId == null) optimistic/streaming rows that belonged to the truncated branch.
        var firstCutIndex = _rows.FindIndex(row => row.RowId is { } id && id >= fromRowId);
        int removed;
        if (firstCutIndex >= 0)
        {
            removed = _rows.Count - firstCutIndex;
            _rows.RemoveRange(firstCutIndex, removed);
        }
        else
        {
            removed = 0;
        }
        if (removed > 0)
        {
            TotalRows = Math.Max(WindowEnd, TotalRows - removed);
        }

        return removed;
    }

    /// <summary>
    /// Rename an optimistic row to the authoritative server part id. When the server row is
    /// already resident the optimistic copy is dropped, so a send can never render the user row
    /// twice. Position and streaming state are preserved.
    /// </summary>
    public bool RekeyPart(string oldPartId, string newPartId)
    {
        if (string.IsNullOrEmpty(oldPartId) || string.IsNullOrEmpty(newPartId) ||
            string.Equals(oldPartId, newPartId, StringComparison.Ordinal))
        {
            return false;
        }

        var row = Find(oldPartId);
        if (row is null) return false;

        if (Find(newPartId) is not null)
        {
            _rows.Remove(row);
            return true;
        }

        row.PartId = newPartId;
        return true;
    }

    /// <summary>Remove one resident row by part id (used to roll back an unaccepted optimistic send).</summary>
    public bool RemovePart(string partId)
    {
        if (string.IsNullOrEmpty(partId)) return false;
        var index = _rows.FindIndex(r => string.Equals(r.PartId, partId, StringComparison.Ordinal));
        if (index < 0) return false;
        _rows.RemoveAt(index);
        TotalRows = Math.Max(WindowEnd, TotalRows - 1);
        return true;
    }

    public void StartPart(string partId, TranscriptRole role, string? initialText, DateTimeOffset createdAt,
        string? toolName = null, string? turnId = null, string? kind = null)
    {
        if (string.IsNullOrEmpty(partId)) return;

        var existing = Find(partId);
        if (existing is not null)
        {
            if (!string.IsNullOrEmpty(initialText)) existing.Text.Append(initialText);
            existing.IsStreaming = true;
            return;
        }

        _rows.Add(new Row
        {
            PartId = partId,
            Role = role,
            Text = new StringBuilder(initialText ?? string.Empty),
            CreatedAt = createdAt == default ? DateTimeOffset.UtcNow : createdAt,
            ToolName = toolName,
            TurnId = turnId,
            Kind = kind,
            IsStreaming = true,
        });

        EnsureTailWindow();
        TotalRows = Math.Max(TotalRows, WindowEnd);
    }

    public bool AppendText(string partId, string text)
    {
        var row = Find(partId);
        if (row is null) return false;
        row.Text.Append(text);
        return true;
    }

    public void EndPart(string partId)
    {
        var row = Find(partId);
        if (row is not null) row.IsStreaming = false;
    }

    public bool EndAllStreaming()
    {
        var changed = false;
        foreach (var row in _rows)
        {
            if (row.IsStreaming)
            {
                row.IsStreaming = false;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>Optimistic local user row (the host also returns it via <c>session.rowsRange</c>).</summary>
    public void AppendUser(string partId, string text, DateTimeOffset? createdAt = null)
    {
        StartPart(partId, TranscriptRole.User, text, createdAt ?? DateTimeOffset.UtcNow);
        EndPart(partId);
    }

    public IReadOnlyList<TranscriptMessage> Snapshot() =>
        _rows.Select(r => new TranscriptMessage(
            r.PartId,
            r.Role,
            r.Text.ToString(),
            r.CreatedAt,
            r.ToolName,
            r.IsStreaming,
            r.TurnId,
            r.Kind)).ToArray();

    public string ToMarkdown()
    {
        var builder = new StringBuilder(4096);
        foreach (var row in _rows)
        {
            AppendFormatted(builder, row.Role, row.Text.ToString(), row.ToolName);
        }

        return builder.ToString();
    }

    public static string FormatMessage(TranscriptRole role, string text, string? toolName = null)
    {
        var builder = new StringBuilder(text.Length + 32);
        AppendFormatted(builder, role, text, toolName);
        return builder.ToString();
    }

    private static void AppendFormatted(StringBuilder builder, TranscriptRole role, string text, string? toolName)
    {
        switch (role)
        {
            case TranscriptRole.User:
                builder.Append("### 你\n\n").Append(text).Append("\n\n");
                break;
            case TranscriptRole.Tool:
                builder.Append("> 🛠 **").Append(toolName ?? "tool").Append("**\n>\n> ")
                    .Append(text.Replace("\n", "\n> ", StringComparison.Ordinal))
                    .Append("\n\n");
                break;
            case TranscriptRole.System:
                builder.Append("> ").Append(text.Replace("\n", "\n> ", StringComparison.Ordinal)).Append("\n\n");
                break;
            default:
                if (text.Length > 0)
                {
                    builder.Append(text).Append("\n\n");
                }

                break;
        }
    }

    private Row? Find(string partId)
    {
        for (int i = _rows.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_rows[i].PartId, partId, StringComparison.Ordinal)) return _rows[i];
        }

        return null;
    }

    private static Row CreateRow(TranscriptMessage message) => new()
    {
        PartId = message.PartId,
        Role = message.Role,
        Text = new StringBuilder(message.Text),
        CreatedAt = message.CreatedAt,
        ToolName = message.ToolName,
        TurnId = message.TurnId,
        Kind = message.Kind,
        IsStreaming = message.IsStreaming,
    };

    /// <summary>Keep the tail: live rows evict from the head when the resident cap is reached.</summary>
    private void EnsureTailWindow()
    {
        int dropped = _rows.Count - MaxResidentRows;
        if (dropped <= 0) return;

        _rows.RemoveRange(0, dropped);
        TrimmedFromHead += dropped;
        HasMoreBefore = true;
        if (_rows.Count > 0 && _rows[0].RowId is { } firstId)
        {
            WindowStart = Math.Max(0, firstId);
        }
        else
        {
            WindowStart += dropped;
        }
    }

    /// <summary>Keep the head: paging up slides the window backwards past the newest rows.</summary>
    private void TrimFromTail()
    {
        int overflow = _rows.Count - MaxResidentRows;
        if (overflow <= 0) return;
        _rows.RemoveRange(_rows.Count - overflow, overflow);
        TrimmedFromTail += overflow;
    }
}
