using System.Text.Json;
using System.Text.Json.Nodes;

namespace ZCode.Host.Agent;

public sealed class TurnToolCategoryStats
{
    public int Calls { get; set; }
    public int Errors { get; set; }
    public long DurationMs { get; set; }
}

public sealed class TurnMetricsSnapshot
{
    public required string SessionId { get; init; }
    public required string TurnId { get; init; }
    public required string Status { get; init; }
    public string? ModelId { get; init; }
    public long StartedAt { get; init; }
    public long UpdatedAt { get; init; }
    public long DurationMs { get; init; }
    public long? TtftMs { get; init; }
    public long ThinkingMs { get; init; }
    public long ToolMs { get; init; }
    public int OutputChars { get; init; }
    public int OutputTokens { get; init; }
    public double TokPerSec { get; init; }
    public double PeakTokPerSec { get; init; }
    public double AvgTokPerSec { get; init; }
    public int ToolCalls { get; init; }
    public int ToolErrors { get; init; }
    public required Dictionary<string, TurnToolCategoryStats> ToolStats { get; init; }
    public long InputTokens { get; init; }
    public long CacheReadTokens { get; init; }
    public long CacheWriteTokens { get; init; }

    public void WriteJson(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        WriteJsonProperties(w);
        w.WriteEndObject();
    }

    public void WriteJsonProperties(Utf8JsonWriter w)
    {
        w.WriteString("sessionId", SessionId);
        w.WriteString("turnId", TurnId);
        w.WriteString("status", Status);
        if (!string.IsNullOrWhiteSpace(ModelId)) w.WriteString("modelId", ModelId);
        w.WriteNumber("startedAt", StartedAt);
        w.WriteNumber("updatedAt", UpdatedAt);
        w.WriteNumber("durationMs", DurationMs);
        if (TtftMs.HasValue) w.WriteNumber("ttftMs", TtftMs.Value);
        w.WriteNumber("thinkingMs", ThinkingMs);
        w.WriteNumber("toolMs", ToolMs);
        w.WriteNumber("outputChars", OutputChars);
        w.WriteNumber("outputTokens", OutputTokens);
        w.WriteNumber("tokPerSec", Math.Round(TokPerSec, 2));
        w.WriteNumber("peakTokPerSec", Math.Round(PeakTokPerSec, 2));
        w.WriteNumber("avgTokPerSec", Math.Round(AvgTokPerSec, 2));
        w.WriteNumber("toolCalls", ToolCalls);
        w.WriteNumber("toolErrors", ToolErrors);
        w.WritePropertyName("toolStats");
        w.WriteStartObject();
        foreach (var kv in ToolStats)
        {
            w.WritePropertyName(kv.Key);
            w.WriteStartObject();
            w.WriteNumber("calls", kv.Value.Calls);
            w.WriteNumber("errors", kv.Value.Errors);
            w.WriteNumber("durationMs", kv.Value.DurationMs);
            w.WriteEndObject();
        }
        w.WriteEndObject();
        w.WriteNumber("inputTokens", InputTokens);
        w.WriteNumber("cacheReadTokens", CacheReadTokens);
        w.WriteNumber("cacheWriteTokens", CacheWriteTokens);
    }
}

/// <summary>
/// Tracks live turn telemetry per session, throttled to 500ms while running plus a final
/// snapshot on completion, retaining up to 50 completed turns. Mirrors <c>zcode-hostd/src/telemetry.rs</c>.
/// </summary>
public sealed class TurnMetricsTracker
{
    public const long EmitIntervalMs = 500;
    public const int MaxHistoryPerSession = 50;

    private readonly string _sessionId;
    private readonly string _turnId;
    private readonly string? _modelId;
    private readonly TimeProvider _timeProvider;
    private readonly long _startedAt;
    private readonly Dictionary<string, int> _rowChars = new(StringComparer.Ordinal);
    private readonly Dictionary<long, string> _rowKinds = new();
    private readonly Dictionary<long, string> _rowKeyById = new();
    private readonly HashSet<string> _seenToolCalls = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenToolErrors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TurnToolCategoryStats> _toolStats = new(StringComparer.Ordinal);

    private long _updatedAt;
    private long _lastEmitAt;
    private long? _firstTokenAt;
    private long? _thinkingStartedAt;
    private long _thinkingMs;
    private long _toolMs;
    private int _outputChars;
    private long _reportedOutputTokens;
    private double _peakTokPerSec;
    private long _inputTokens;
    private long _cacheReadTokens;
    private long _cacheWriteTokens;
    private bool _completed;

    /// <param name="timeProvider">Clock used for every timestamp (tests inject a fake clock).</param>
    public TurnMetricsTracker(string sessionId, string turnId, string? modelId, TimeProvider? timeProvider = null)
    {
        _sessionId = sessionId;
        _turnId = turnId;
        _modelId = modelId;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _startedAt = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        _updatedAt = _startedAt;
    }

    public string SessionId => _sessionId;
    public string TurnId => _turnId;
    public bool IsCompleted => _completed;

    /// <summary>
    /// Folds a v4 frame payload into the tracker. Returns a snapshot when an emit is due
    /// (every 500ms while running, or immediately on completion).
    /// </summary>
    public TurnMetricsSnapshot? ObservePayload(JsonNode? payload, bool forceComplete = false)
    {
        if (_completed)
            return null;

        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        _updatedAt = now;

        if (payload?["deltas"] is JsonArray deltas)
        {
            foreach (var delta in deltas)
            {
                if (delta is not JsonObject dObj) continue;
                var op = dObj["op"]?.GetValue<string>();
                if (op is "row.appended" or "row.upserted" or "row.inserted" or "row.updated" && dObj["row"] is JsonObject row)
                {
                    ObserveRow(row, now);
                }
                else if (op == "row.delta")
                {
                    ObserveDelta(dObj, now);
                }
                else if (op == "state.updated")
                {
                    if (dObj["patch"]?["control"] is JsonObject control)
                    {
                        var phase = control["phase"]?.GetValue<string>();
                        var stopState = control["stopState"]?.GetValue<string>();
                        var canStopFalse = control["canStop"] is JsonValue csVal && csVal.TryGetValue<bool>(out var cs) && !cs;
                        var sessionEnded = control["sessionEnded"] is JsonValue seVal && seVal.TryGetValue<bool>(out var se) && se;
                        if (phase is "completedSuccess" or "completedError" or "stopped" or "cancelled" or "failed" or "idle"
                            || canStopFalse
                            || string.Equals(stopState, "idle", StringComparison.Ordinal)
                            || sessionEnded)
                        {
                            forceComplete = true;
                        }
                    }

                    if (dObj["patch"]?["usage"] is JsonObject usage)
                    {
                        ObserveUsage(usage);
                    }
                }
            }
        }

        if (forceComplete)
        {
            _completed = true;
            _lastEmitAt = now;
            return BuildSnapshot();
        }

        if (now - _lastEmitAt >= EmitIntervalMs)
        {
            _lastEmitAt = now;
            return BuildSnapshot();
        }

        return null;
    }

    public TurnMetricsSnapshot BuildSnapshot()
    {
        long durationMs = Math.Max(1, _updatedAt - _startedAt);
        long? ttftMs = _firstTokenAt.HasValue ? Math.Max(0, _firstTokenAt.Value - _startedAt) : null;
        int estTokens = (int)Math.Max(_reportedOutputTokens, Math.Max(0, (_outputChars + 3) / 4));
        double totalSecs = durationMs / 1000.0;
        double genSecs = _firstTokenAt.HasValue
            ? Math.Max(0.05, (_updatedAt - _firstTokenAt.Value) / 1000.0)
            : totalSecs;
        double tokPerSec = estTokens > 0 && genSecs > 0 ? estTokens / genSecs : 0;
        double avgTokPerSec = estTokens > 0 && totalSecs > 0 ? estTokens / totalSecs : 0;
        if (tokPerSec > _peakTokPerSec)
            _peakTokPerSec = tokPerSec;

        var statsCopy = new Dictionary<string, TurnToolCategoryStats>(StringComparer.Ordinal);
        int totalCalls = 0;
        int totalErrors = 0;
        foreach (var kv in _toolStats)
        {
            statsCopy[kv.Key] = new TurnToolCategoryStats
            {
                Calls = kv.Value.Calls,
                Errors = kv.Value.Errors,
                DurationMs = kv.Value.DurationMs,
            };
            totalCalls += kv.Value.Calls;
            totalErrors += kv.Value.Errors;
        }

        return new TurnMetricsSnapshot
        {
            SessionId = _sessionId,
            TurnId = _turnId,
            Status = _completed ? "completed" : "running",
            ModelId = _modelId,
            StartedAt = _startedAt,
            UpdatedAt = _updatedAt,
            DurationMs = durationMs,
            TtftMs = ttftMs,
            ThinkingMs = _thinkingMs,
            ToolMs = _toolMs,
            OutputChars = _outputChars,
            OutputTokens = estTokens,
            TokPerSec = tokPerSec,
            PeakTokPerSec = _peakTokPerSec,
            AvgTokPerSec = avgTokPerSec,
            ToolCalls = totalCalls,
            ToolErrors = totalErrors,
            ToolStats = statsCopy,
            InputTokens = _inputTokens,
            CacheReadTokens = _cacheReadTokens,
            CacheWriteTokens = _cacheWriteTokens,
        };
    }

    private void ObserveRow(JsonObject row, long now)
    {
        var kind = row["kind"]?.GetValue<string>() ?? string.Empty;
        var hasRowId = CasCommandRunner.TryGetInt64(row["rowId"], out var rid);
        var rowKey = row["entityId"]?.GetValue<string>()
            ?? (hasRowId ? $"row-{rid}" : string.Empty);

        if (hasRowId)
        {
            if (!string.IsNullOrEmpty(kind)) _rowKinds[rid] = kind;
            if (!string.IsNullOrEmpty(rowKey)) _rowKeyById[rid] = rowKey;
        }

        if (kind is "assistantText" or "reasoning")
        {
            var text = row["text"]?.GetValue<string>() ?? string.Empty;
            if (text.Length > 0 && !_firstTokenAt.HasValue)
                _firstTokenAt = now;

            if (kind == "reasoning")
            {
                _thinkingStartedAt ??= now;
                _thinkingMs = Math.Max(_thinkingMs, now - _thinkingStartedAt.Value);
            }

            if (!string.IsNullOrEmpty(rowKey))
            {
                _rowChars.TryGetValue(rowKey, out var prev);
                if (text.Length > prev)
                {
                    _outputChars += text.Length - prev;
                    _rowChars[rowKey] = text.Length;
                }
            }
            else if (text.Length > 0)
            {
                _outputChars += text.Length;
            }
        }
        else if (kind is "toolCall" or "subagent")
        {
            var toolId = row["toolCallId"]?.GetValue<string>() ?? rowKey;
            var toolName = row["toolName"]?.GetValue<string>()
                ?? row["name"]?.GetValue<string>()
                ?? (kind == "subagent" ? "subagent" : "other");
            var category = CategorizeTool(toolName);
            if (!_toolStats.TryGetValue(category, out var stat))
            {
                stat = new TurnToolCategoryStats();
                _toolStats[category] = stat;
            }

            if (!string.IsNullOrEmpty(toolId) && _seenToolCalls.Add(toolId))
            {
                stat.Calls++;
            }

            if (CasCommandRunner.TryGetInt64(row["durationMs"], out var durMs) && durMs > 0)
            {
                stat.DurationMs = Math.Max(stat.DurationMs, durMs);
                _toolMs = _toolStats.Values.Sum(s => s.DurationMs);
            }

            var status = row["status"]?.GetValue<string>() ?? row["state"]?.GetValue<string>() ?? string.Empty;
            if ((status.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                 status.Equals("failed", StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrEmpty(toolId) &&
                _seenToolErrors.Add(toolId))
            {
                stat.Errors++;
            }
        }
    }

    private void ObserveDelta(JsonObject delta, long now)
    {
        var append = delta["append"]?.GetValue<string>();
        if (string.IsNullOrEmpty(append)) return;

        var deltaPath = delta["path"]?.GetValue<string>() ?? "text";
        if (deltaPath is not ("text" or "reasoning" or "summaryText")) return;

        var hasRowId = CasCommandRunner.TryGetInt64(delta["rowId"], out var rid);
        string? rowKind = null;
        if (hasRowId) _rowKinds.TryGetValue(rid, out rowKind);
        if (rowKind is "userInput" or "systemNote") return;

        if (!_firstTokenAt.HasValue)
            _firstTokenAt = now;

        if (deltaPath == "reasoning" || rowKind == "reasoning")
        {
            _thinkingStartedAt ??= now;
            _thinkingMs = Math.Max(_thinkingMs, now - _thinkingStartedAt.Value);
        }

        _outputChars += append.Length;
        if (hasRowId)
        {
            var key = _rowKeyById.TryGetValue(rid, out var existingKey) ? existingKey : $"row-{rid}";
            _rowChars.TryGetValue(key, out var prev);
            _rowChars[key] = prev + append.Length;
        }
    }

    private void ObserveUsage(JsonObject usage)
    {
        if (CasCommandRunner.TryGetInt64(usage["inputTokens"], out var inp)) _inputTokens = inp;
        if (CasCommandRunner.TryGetInt64(usage["outputTokens"], out var outp) && outp > _reportedOutputTokens)
            _reportedOutputTokens = outp;
        if (CasCommandRunner.TryGetInt64(usage["cacheReadTokens"], out var cr)) _cacheReadTokens = cr;
        if (CasCommandRunner.TryGetInt64(usage["cacheWriteTokens"], out var cw)) _cacheWriteTokens = cw;
    }

    public static string CategorizeTool(string toolName)
    {
        var lower = toolName.ToLowerInvariant();
        if (lower.Contains("bash") || lower.Contains("shell") || lower.Contains("exec") || lower.Contains("command"))
            return "Bash";
        if (lower.Contains("edit") || lower.Contains("write") || lower.Contains("patch") || lower.Contains("replace"))
            return "Edit";
        if (lower.Contains("read") || lower.Contains("view") || lower.Contains("cat") || lower.Contains("list"))
            return "Read";
        if (lower.Contains("search") || lower.Contains("grep") || lower.Contains("glob") || lower.Contains("find"))
            return "Search";
        if (lower.Contains("agent") || lower.Contains("subagent") || lower.Contains("task"))
            return "Agent";
        return "Other";
    }
}
