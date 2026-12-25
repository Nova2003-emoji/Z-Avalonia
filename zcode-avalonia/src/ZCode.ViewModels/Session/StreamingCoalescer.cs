using System.Text;

namespace ZCode.ViewModels.Session;

/// <summary>
/// Merges bursty <c>part.delta</c> frames into one string per part before touching the renderer.
/// 200 per-token deltas → one UI update (Phase 1 measured +37 MB for unthrottled streaming;
/// coalescing 16–33 ms is the mitigation in architecture §3.4).
/// </summary>
public sealed class StreamingCoalescer
{
    private readonly Dictionary<string, StringBuilder> _pending = new(StringComparer.Ordinal);
    private readonly List<KeyValuePair<string, string>> _drained = [];

    public bool HasPending => _pending.Count > 0;

    public int PendingChars
    {
        get
        {
            int total = 0;
            foreach (var builder in _pending.Values) total += builder.Length;
            return total;
        }
    }

    public void Append(string partId, string? delta)
    {
        if (string.IsNullOrEmpty(partId) || string.IsNullOrEmpty(delta)) return;
        if (!_pending.TryGetValue(partId, out var builder))
        {
            builder = new StringBuilder(delta.Length * 4);
            _pending[partId] = builder;
        }

        builder.Append(delta);
    }

    /// <summary>Take everything buffered, preserving first-seen part order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Drain()
    {
        _drained.Clear();
        foreach (var (partId, builder) in _pending)
        {
            _drained.Add(new KeyValuePair<string, string>(partId, builder.ToString()));
        }

        _pending.Clear();
        return _drained.Count == 0 ? [] : _drained.ToArray();
    }

    public bool Remove(string partId) => !string.IsNullOrEmpty(partId) && _pending.Remove(partId);

    public void Clear() => _pending.Clear();
}
