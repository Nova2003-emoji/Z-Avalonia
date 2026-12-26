using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ZCode.Host.Agent;
using ZCode.Host.Host;

namespace ZCode.Host.Storage;

public sealed record UsageQuery(
    string Scope,
    string Window,
    string Currency,
    int TzOffsetMinutes,
    string? SessionId,
    string? TurnId,
    string? ProjectId);

/// <summary>
/// Pure .NET 10 NativeAOT port of <c>zcode-core/src/usage_detail.rs</c>.
/// Reads the local agent SQLite database (<c>.zcode/cli/db/db.sqlite</c>,
/// <c>.zcode/cli/database/db.sqlite</c>, or <c>.zcode/v2/db.sqlite</c>) in read-only mode,
/// computes token/cost/rate/TTFT/percentile/tool aggregations, and exports CSV/JSON reports.
/// </summary>
public sealed class UsageDetailStore
{
    public const double UsdCnyRate = 7.25;
    public const int MaxExportRows = 5_000;
    private const long DayMs = 86_400_000L;

    private readonly ZCodePaths _paths;

    public UsageDetailStore(ZCodePaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    private readonly record struct ModelPrice(double Input, double Output, double CacheRead, double CacheWrite);

    private static readonly (string Pattern, ModelPrice Price)[] PriceTable =
    [
        ("claude-opus-4", new(15.0, 75.0, 1.5, 18.75)),
        ("claude-opus-3", new(15.0, 75.0, 1.5, 18.75)),
        ("claude-3-7-sonnet", new(3.0, 15.0, 0.3, 3.75)),
        ("claude-3.7-sonnet", new(3.0, 15.0, 0.3, 3.75)),
        ("claude-sonnet-4", new(3.0, 15.0, 0.3, 3.75)),
        ("claude-3-5-sonnet", new(3.0, 15.0, 0.3, 3.75)),
        ("claude-3.5-sonnet", new(3.0, 15.0, 0.3, 3.75)),
        ("claude-3-5-haiku", new(0.8, 4.0, 0.08, 1.0)),
        ("claude-3.5-haiku", new(0.8, 4.0, 0.08, 1.0)),
        ("claude-haiku", new(0.8, 4.0, 0.08, 1.0)),
        ("gpt-4o-mini", new(0.15, 0.6, 0.075, 0.15)),
        ("gpt-5", new(1.25, 10.0, 0.125, 1.25)),
        ("o3-mini", new(1.1, 4.4, 0.55, 1.1)),
        ("o3", new(2.0, 8.0, 0.5, 2.0)),
        ("gpt-4.1", new(2.0, 8.0, 0.5, 2.0)),
        ("gpt-4-1", new(2.0, 8.0, 0.5, 2.0)),
        ("gpt-4o", new(2.5, 10.0, 1.25, 2.5)),
        ("gemini-3-pro", new(2.0, 12.0, 0.5, 2.0)),
        ("gemini-3", new(2.0, 12.0, 0.5, 2.0)),
        ("gemini-2.5-pro", new(1.25, 10.0, 0.31, 1.25)),
        ("gemini-2.5-flash", new(0.3, 2.5, 0.075, 0.3)),
        ("qwen3", new(0.3, 1.2, 0.06, 0.3)),
        ("qwen-3", new(0.3, 1.2, 0.06, 0.3)),
        ("glm-5", new(0.6, 2.2, 0.11, 0.6)),
        ("glm-4.5", new(0.6, 2.2, 0.11, 0.6)),
        ("glm-4-5", new(0.6, 2.2, 0.11, 0.6)),
        ("glm-4", new(0.6, 0.6, 0.11, 0.6)),
        ("deepseek-r1", new(0.55, 2.19, 0.14, 0.55)),
        ("deepseek-reasoner", new(0.55, 2.19, 0.14, 0.55)),
        ("deepseek-v4", new(0.27, 1.1, 0.07, 0.27)),
        ("deepseek-v3", new(0.27, 1.1, 0.07, 0.27)),
        ("deepseek", new(0.27, 1.1, 0.07, 0.27)),
        ("minimax", new(0.3, 1.2, 0.06, 0.3)),
        ("mimo", new(0.3, 1.2, 0.06, 0.3)),
        ("kimi", new(0.6, 2.5, 0.15, 0.6)),
        ("moonshot", new(0.6, 2.5, 0.15, 0.6)),
    ];

    private static readonly ModelPrice FallbackPrice = new(0.5, 1.5, 0.1, 0.5);

    public static (double Usd, double Cny) EstimateCost(
        string? modelId,
        long inputTokens,
        long outputTokens,
        long cacheReadTokens,
        long cacheWriteTokens)
    {
        var price = PriceFor(modelId);
        long cached = Math.Max(0, cacheReadTokens) + Math.Max(0, cacheWriteTokens);
        long uncached = Math.Max(0, inputTokens - cached);
        double usd = (uncached * price.Input
            + Math.Max(0, cacheReadTokens) * price.CacheRead
            + Math.Max(0, cacheWriteTokens) * price.CacheWrite
            + Math.Max(0, outputTokens) * price.Output) / 1_000_000.0;
        return (Round6(usd), Round6(usd * UsdCnyRate));
    }

    private static ModelPrice PriceFor(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return FallbackPrice;
        var lower = modelId.ToLowerInvariant();
        foreach (var (pattern, price) in PriceTable)
        {
            if (lower.Contains(pattern, StringComparison.Ordinal))
                return price;
        }
        return FallbackPrice;
    }

    public static UsageQuery ParseQuery(
        string? rawScope,
        string? rawWindow,
        string? rawCurrency,
        long? rawTzOffsetMinutes,
        string? sessionId,
        string? turnId,
        string? projectId)
    {
        var scope = string.IsNullOrWhiteSpace(rawScope) ? "all" : rawScope.Trim().ToLowerInvariant();
        if (scope is not ("all" or "turn" or "session" or "project"))
            throw HostRpcException.InvalidParams($"scope must be all, turn, session, or project (got '{rawScope}')");

        if (scope == "turn" && (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(turnId)))
            throw HostRpcException.InvalidParams("sessionId and turnId are required for scope 'turn'");
        if (scope == "session" && string.IsNullOrWhiteSpace(sessionId))
            throw HostRpcException.InvalidParams("sessionId is required for scope 'session'");
        if (scope == "project" && string.IsNullOrWhiteSpace(projectId))
            throw HostRpcException.InvalidParams("projectId is required for scope 'project'");

        var window = string.IsNullOrWhiteSpace(rawWindow) ? "7d" : rawWindow.Trim().ToLowerInvariant();
        if (window is not ("today" or "7d" or "30d" or "90d" or "365d" or "all"))
            throw HostRpcException.InvalidParams($"window must be today, 7d, 30d, 90d, 365d, or all (got '{rawWindow}')");

        var curRaw = string.IsNullOrWhiteSpace(rawCurrency) ? "USD" : rawCurrency.Trim().ToUpperInvariant();
        var currency = curRaw switch
        {
            "USD" or "$" => "USD",
            "CNY" or "RMB" or "¥" => "CNY",
            _ => throw HostRpcException.InvalidParams($"currency must be USD or CNY (got '{rawCurrency}')"),
        };

        int defaultOffset = (int)Math.Round(TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.UtcNow).TotalMinutes);
        int tzOffset = (int)Math.Clamp(rawTzOffsetMinutes ?? defaultOffset, -840, 840);

        return new UsageQuery(scope, window, currency, tzOffset, sessionId, turnId, projectId);
    }

    public string? FindUsageDbPath()
    {
        string[] candidates =
        [
            Path.Combine(_paths.HomeDir, ".zcode", "cli", "db", "db.sqlite"),
            Path.Combine(_paths.HomeDir, ".zcode", "cli", "database", "db.sqlite"),
            Path.Combine(_paths.HomeDir, ".zcode", "v2", "db.sqlite"),
        ];

        foreach (var path in candidates)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 0)
                    return path;
            }
            catch
            {
                // Ignore inaccessible path.
            }
        }
        return null;
    }

    public JsonObject QueryDetail(UsageQuery query)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long? cutoffMs = ComputeCutoffMs(query.Window, query.TzOffsetMinutes, nowMs);
        var dbPath = FindUsageDbPath();
        if (dbPath is null)
            return BuildEmptyDetail(query, cutoffMs, nowMs);

        using var conn = OpenReadOnly(dbPath);
        var sessions = LoadSessions(conn);
        var allowedSessions = FilterAllowedSessions(query, sessions);

        var turns = LoadTurns(conn, query, cutoffMs, allowedSessions);
        var models = LoadModels(conn, query, cutoffMs, allowedSessions);
        var tools = LoadTools(conn, query, cutoffMs, allowedSessions);

        long totalInput = 0, totalOutput = 0, totalCacheRead = 0, totalCacheWrite = 0, totalTokens = 0;
        double totalCostUsd = 0, totalCostCny = 0;
        var modelAggs = new Dictionary<(string Provider, string Model), ModelAgg>();
        var sessionAggs = new Dictionary<string, SessionAgg>(StringComparer.Ordinal);
        var projectAggs = new Dictionary<string, ProjectAgg>(StringComparer.Ordinal);
        var dailyAggs = new SortedDictionary<string, DailyAgg>(StringComparer.Ordinal);
        var modelTtfts = new List<double>();

        foreach (var m in models)
        {
            long tok = m.ComputedTotalTokens > 0 ? m.ComputedTotalTokens : m.InputTokens + m.OutputTokens;
            var (usd, cny) = EstimateCost(m.ModelId, m.InputTokens, m.OutputTokens, m.CacheReadTokens, m.CacheWriteTokens);

            totalInput += m.InputTokens;
            totalOutput += m.OutputTokens;
            totalCacheRead += m.CacheReadTokens;
            totalCacheWrite += m.CacheWriteTokens;
            totalTokens += tok;
            totalCostUsd += usd;
            totalCostCny += cny;
            if (m.TtftMs > 0) modelTtfts.Add(m.TtftMs);

            var mKey = (m.ProviderId, m.ModelId);
            if (!modelAggs.TryGetValue(mKey, out var ma))
            {
                ma = new ModelAgg();
                modelAggs[mKey] = ma;
            }
            ma.Requests++;
            ma.Tokens += tok;
            ma.InputTokens += m.InputTokens;
            ma.OutputTokens += m.OutputTokens;
            ma.CacheReadTokens += m.CacheReadTokens;
            ma.DurationMs += Math.Max(0, m.DurationMs);
            ma.CostUsd += usd;
            ma.CostCny += cny;

            if (!sessionAggs.TryGetValue(m.SessionId, out var sa))
            {
                sa = new SessionAgg();
                sessionAggs[m.SessionId] = sa;
            }
            sa.Requests++;
            sa.Tokens += tok;
            sa.OutputTokens += m.OutputTokens;
            sa.DurationMs += Math.Max(0, m.DurationMs);
            sa.CostUsd += usd;
            sa.CostCny += cny;

            var projId = sessions.TryGetValue(m.SessionId, out var sInfo)
                ? (!string.IsNullOrWhiteSpace(sInfo.ProjectId) ? sInfo.ProjectId : sInfo.Directory)
                : string.Empty;
            if (!projectAggs.TryGetValue(projId, out var pa))
            {
                pa = new ProjectAgg();
                projectAggs[projId] = pa;
            }
            pa.SessionIds.Add(m.SessionId);
            pa.Requests++;
            pa.Tokens += tok;
            pa.CostUsd += usd;
            pa.CostCny += cny;

            var dateKey = FormatLocalDate(m.StartedAt, query.TzOffsetMinutes);
            if (!dailyAggs.TryGetValue(dateKey, out var da))
            {
                da = new DailyAgg();
                dailyAggs[dateKey] = da;
            }
            da.Requests++;
            da.Tokens += tok;
            da.CostUsd += usd;
        }

        // Fall back to turn_usage if model_usage is empty
        if (models.Count == 0 && turns.Count > 0)
        {
            foreach (var t in turns)
            {
                totalInput += t.InputTokens;
                totalOutput += t.OutputTokens;
                totalCacheRead += t.CacheReadTokens;
                totalCacheWrite += t.CacheWriteTokens;
                totalTokens += t.InputTokens + t.OutputTokens;
            }
        }

        var distinctTurns = new HashSet<(string, string)>();
        var turnRates = new List<double>();
        var turnDurations = new List<double>();
        var ttfts = new List<double>();
        long totalTurnDurationMs = 0;
        long turnToolCalls = 0, turnToolErrors = 0;

        foreach (var t in turns)
        {
            distinctTurns.Add((t.SessionId, t.TurnId));
            if (t.DurationMs > 0)
            {
                turnDurations.Add(t.DurationMs);
                totalTurnDurationMs += t.DurationMs;
                if (t.OutputTokens > 0)
                    turnRates.Add(ComputeRate(t.OutputTokens, t.DurationMs));
            }
            if (t.TtftMs > 0)
                ttfts.Add(t.TtftMs);
            turnToolCalls += t.ToolCallCount;
            turnToolErrors += t.ToolErrorCount;
        }

        if (ttfts.Count == 0)
            ttfts = modelTtfts;

        var toolAggs = new Dictionary<string, ToolAgg>(StringComparer.Ordinal);
        long toolCalls = 0, toolErrors = 0;
        foreach (var g in tools)
        {
            toolCalls++;
            bool isErr = string.Equals(g.Status, "error", StringComparison.OrdinalIgnoreCase);
            if (isErr) toolErrors++;
            if (!toolAggs.TryGetValue(g.ToolName, out var ta))
            {
                ta = new ToolAgg();
                toolAggs[g.ToolName] = ta;
            }
            ta.Calls++;
            if (isErr) ta.Errors++;
            ta.DurationMs += Math.Max(0, g.DurationMs);
        }
        if (tools.Count == 0)
        {
            toolCalls = turnToolCalls;
            toolErrors = turnToolErrors;
        }

        double cacheHitRate = totalInput > 0 ? Round4(Math.Clamp((double)totalCacheRead / totalInput, 0.0, 1.0)) : 0.0;
        double avgTtftMs = ttfts.Count > 0 ? Round2(ttfts.Average()) : 0.0;
        double avgTokPerSec = ComputeRate(totalOutput, totalTurnDurationMs);
        double avgDurationMs = turnDurations.Count > 0 ? Round2(turnDurations.Average()) : 0.0;

        var modelsArr = new JsonArray();
        foreach (var kv in modelAggs.OrderByDescending(x => x.Value.Tokens))
        {
            var ma = kv.Value;
            double mCacheHit = ma.InputTokens > 0 ? Round4(Math.Clamp((double)ma.CacheReadTokens / ma.InputTokens, 0.0, 1.0)) : 0.0;
            modelsArr.Add((JsonNode)new JsonObject
            {
                ["providerId"] = kv.Key.Provider,
                ["model"] = kv.Key.Model,
                ["requests"] = ma.Requests,
                ["tokens"] = ma.Tokens,
                ["inputTokens"] = ma.InputTokens,
                ["outputTokens"] = ma.OutputTokens,
                ["cacheHitRate"] = mCacheHit,
                ["avgTokPerSec"] = ComputeRate(ma.OutputTokens, ma.DurationMs),
                ["costUsd"] = Round6(ma.CostUsd),
                ["costCny"] = Round6(ma.CostCny),
            });
        }

        var sessionsArr = new JsonArray();
        foreach (var kv in sessionAggs.OrderByDescending(x => x.Value.Tokens))
        {
            var sa = kv.Value;
            sessions.TryGetValue(kv.Key, out var info);
            sessionsArr.Add((JsonNode)new JsonObject
            {
                ["sessionId"] = kv.Key,
                ["title"] = info?.Title ?? string.Empty,
                ["projectId"] = info?.ProjectId ?? string.Empty,
                ["directory"] = info?.Directory ?? string.Empty,
                ["requests"] = sa.Requests,
                ["tokens"] = sa.Tokens,
                ["avgTokPerSec"] = ComputeRate(sa.OutputTokens, sa.DurationMs),
                ["costUsd"] = Round6(sa.CostUsd),
                ["costCny"] = Round6(sa.CostCny),
            });
        }

        var projectsArr = new JsonArray();
        foreach (var kv in projectAggs.OrderByDescending(x => x.Value.Tokens))
        {
            var pa = kv.Value;
            projectsArr.Add((JsonNode)new JsonObject
            {
                ["projectId"] = kv.Key,
                ["sessions"] = pa.SessionIds.Count,
                ["requests"] = pa.Requests,
                ["tokens"] = pa.Tokens,
                ["costUsd"] = Round6(pa.CostUsd),
                ["costCny"] = Round6(pa.CostCny),
            });
        }

        var dailyArr = new JsonArray();
        foreach (var kv in dailyAggs)
        {
            dailyArr.Add((JsonNode)new JsonObject
            {
                ["date"] = kv.Key,
                ["tokens"] = kv.Value.Tokens,
                ["requests"] = kv.Value.Requests,
                ["costUsd"] = Round6(kv.Value.CostUsd),
            });
        }

        var toolsArr = new JsonArray();
        foreach (var kv in toolAggs.OrderByDescending(x => x.Value.Calls))
        {
            var ta = kv.Value;
            toolsArr.Add((JsonNode)new JsonObject
            {
                ["toolName"] = kv.Key,
                ["category"] = TurnMetricsTracker.CategorizeTool(kv.Key),
                ["calls"] = ta.Calls,
                ["errors"] = ta.Errors,
                ["errorRate"] = ta.Calls > 0 ? Round4((double)ta.Errors / ta.Calls) : 0.0,
                ["avgDurationMs"] = ta.Calls > 0 ? Round2((double)ta.DurationMs / ta.Calls) : 0.0,
            });
        }

        return new JsonObject
        {
            ["scope"] = query.Scope,
            ["window"] = query.Window,
            ["currency"] = query.Currency,
            ["exchangeRate"] = UsdCnyRate,
            ["generatedAt"] = nowMs,
            ["source"] = "local-db",
            ["fromMs"] = cutoffMs.HasValue ? JsonValue.Create(cutoffMs.Value) : null,
            ["toMs"] = nowMs,
            ["overview"] = new JsonObject
            {
                ["totalTokens"] = totalTokens,
                ["inputTokens"] = totalInput,
                ["outputTokens"] = totalOutput,
                ["cacheReadTokens"] = totalCacheRead,
                ["cacheWriteTokens"] = totalCacheWrite,
                ["cacheHitRate"] = cacheHitRate,
                ["requests"] = models.Count,
                ["turns"] = distinctTurns.Count,
                ["avgTtftMs"] = avgTtftMs,
                ["avgTokPerSec"] = avgTokPerSec,
                ["avgDurationMs"] = avgDurationMs,
                ["p50TokPerSec"] = Round2(Percentile(turnRates, 50.0)),
                ["p95TokPerSec"] = Round2(Percentile(turnRates, 95.0)),
                ["p50DurationMs"] = Round2(Percentile(turnDurations, 50.0)),
                ["p95DurationMs"] = Round2(Percentile(turnDurations, 95.0)),
                ["toolCalls"] = toolCalls,
                ["toolErrors"] = toolErrors,
                ["costUsd"] = Round6(totalCostUsd),
                ["costCny"] = Round6(totalCostCny),
            },
            ["models"] = modelsArr,
            ["sessions"] = sessionsArr,
            ["projects"] = projectsArr,
            ["daily"] = dailyArr,
            ["tools"] = toolsArr,
        };
    }

    public JsonObject Export(UsageQuery query, string? rawFormat, string? rawPath)
    {
        var format = string.IsNullOrWhiteSpace(rawFormat) ? "csv" : rawFormat.Trim().ToLowerInvariant();
        if (format is not ("csv" or "json"))
            throw HostRpcException.InvalidParams($"format must be csv or json (got '{rawFormat}')");

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var resolvedPath = ResolveExportPath(rawPath, format, nowMs);
        long? cutoffMs = ComputeCutoffMs(query.Window, query.TzOffsetMinutes, nowMs);

        var rows = new List<ExportRow>();
        var dbPath = FindUsageDbPath();
        if (dbPath is not null)
        {
            using var conn = OpenReadOnly(dbPath);
            var sessions = LoadSessions(conn);
            var allowed = FilterAllowedSessions(query, sessions);
            rows = LoadExportRows(conn, query, cutoffMs, allowed);
        }

        var parentDir = Path.GetDirectoryName(resolvedPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
            Directory.CreateDirectory(parentDir);

        byte[] contentBytes;
        if (format == "csv")
        {
            var sb = new StringBuilder();
            sb.AppendLine("startedAt,sessionId,turnId,providerId,modelId,inputTokens,outputTokens,cacheReadTokens,cacheWriteTokens,totalTokens,durationMs,ttftMs,status,costUsd,costCny");
            foreach (var r in rows)
            {
                long tok = r.ComputedTotalTokens > 0 ? r.ComputedTotalTokens : r.InputTokens + r.OutputTokens;
                var (usd, cny) = EstimateCost(r.ModelId, r.InputTokens, r.OutputTokens, r.CacheReadTokens, r.CacheWriteTokens);
                sb.Append(r.StartedAt.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(CsvEscape(r.SessionId)).Append(',')
                  .Append(CsvEscape(r.TurnId)).Append(',')
                  .Append(CsvEscape(r.ProviderId)).Append(',')
                  .Append(CsvEscape(r.ModelId)).Append(',')
                  .Append(r.InputTokens.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.OutputTokens.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.CacheReadTokens.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.CacheWriteTokens.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(tok.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.DurationMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.TtftMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(CsvEscape(r.Status)).Append(',')
                  .Append(usd.ToString("F6", CultureInfo.InvariantCulture)).Append(',')
                  .Append(cny.ToString("F6", CultureInfo.InvariantCulture)).AppendLine();
            }
            contentBytes = Encoding.UTF8.GetBytes(sb.ToString());
        }
        else
        {
            var rowsArr = new JsonArray();
            foreach (var r in rows)
            {
                long tok = r.ComputedTotalTokens > 0 ? r.ComputedTotalTokens : r.InputTokens + r.OutputTokens;
                var (usd, cny) = EstimateCost(r.ModelId, r.InputTokens, r.OutputTokens, r.CacheReadTokens, r.CacheWriteTokens);
                rowsArr.Add((JsonNode)new JsonObject
                {
                    ["startedAt"] = r.StartedAt,
                    ["sessionId"] = r.SessionId,
                    ["turnId"] = r.TurnId,
                    ["providerId"] = r.ProviderId,
                    ["model"] = r.ModelId,
                    ["inputTokens"] = r.InputTokens,
                    ["outputTokens"] = r.OutputTokens,
                    ["cacheReadTokens"] = r.CacheReadTokens,
                    ["cacheWriteTokens"] = r.CacheWriteTokens,
                    ["totalTokens"] = tok,
                    ["durationMs"] = r.DurationMs,
                    ["ttftMs"] = r.TtftMs,
                    ["status"] = r.Status,
                    ["costUsd"] = usd,
                    ["costCny"] = cny,
                });
            }
            var doc = new JsonObject
            {
                ["scope"] = query.Scope,
                ["window"] = query.Window,
                ["currency"] = query.Currency,
                ["exchangeRate"] = UsdCnyRate,
                ["generatedAt"] = nowMs,
                ["rows"] = rowsArr,
            };
            contentBytes = Encoding.UTF8.GetBytes(doc.ToJsonString());
        }

        File.WriteAllBytes(resolvedPath, contentBytes);

        return new JsonObject
        {
            ["format"] = format,
            ["path"] = resolvedPath,
            ["rows"] = rows.Count,
            ["bytes"] = contentBytes.Length,
        };
    }

    private string ResolveExportPath(string? rawPath, string format, long nowMs)
    {
        var exportsDir = Path.Combine(_paths.ZCodeHome, "exports");
        var ext = "." + format;

        if (string.IsNullOrWhiteSpace(rawPath))
            return Path.Combine(exportsDir, $"usage-{nowMs}{ext}");

        if (rawPath.Contains('\0'))
            throw HostRpcException.InvalidParams("export path contains NUL byte");

        var segments = rawPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".."))
            throw HostRpcException.InvalidParams("export path must not contain '..'");

        var candidate = Path.IsPathRooted(rawPath) ? rawPath : Path.Combine(exportsDir, rawPath);
        var existingExt = Path.GetExtension(candidate);
        if (string.IsNullOrEmpty(existingExt))
        {
            candidate += ext;
        }
        else if (!string.Equals(existingExt, ext, StringComparison.OrdinalIgnoreCase))
        {
            throw HostRpcException.InvalidParams($"export path extension '{existingExt}' does not match format '{format}'");
        }

        return Path.GetFullPath(candidate);
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };
        var conn = new SqliteConnection(csb.ConnectionString);
        conn.Open();
        return conn;
    }

    private sealed record SessionRow(string Id, string Title, string ProjectId, string Directory, string? OwnerProjectPath);
    private sealed record TurnRow(string SessionId, string TurnId, long DurationMs, long TtftMs, long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens, long ToolCallCount, long ToolErrorCount);
    private sealed record ModelRow(string SessionId, string ProviderId, string ModelId, long StartedAt, long DurationMs, long TtftMs, long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens, long ComputedTotalTokens);
    private sealed record ToolRow(string ToolName, string Status, long DurationMs);
    private sealed record ExportRow(long StartedAt, string SessionId, string TurnId, string ProviderId, string ModelId, long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens, long ComputedTotalTokens, long DurationMs, long TtftMs, string Status);

    private sealed class ModelAgg { public int Requests; public long Tokens; public long InputTokens; public long OutputTokens; public long CacheReadTokens; public long DurationMs; public double CostUsd; public double CostCny; }
    private sealed class SessionAgg { public int Requests; public long Tokens; public long OutputTokens; public long DurationMs; public double CostUsd; public double CostCny; }
    private sealed class ProjectAgg { public HashSet<string> SessionIds = new(StringComparer.Ordinal); public int Requests; public long Tokens; public double CostUsd; public double CostCny; }
    private sealed class DailyAgg { public int Requests; public long Tokens; public double CostUsd; }
    private sealed class ToolAgg { public int Calls; public int Errors; public long DurationMs; }

    private static Dictionary<string, SessionRow> LoadSessions(SqliteConnection conn)
    {
        var map = new Dictionary<string, SessionRow>(StringComparer.Ordinal);
        if (!HostDatabase.TableExists(conn, "session"))
            return map;

        bool hasOwnerPath = false;
        try
        {
            using var probe = conn.CreateCommand();
            probe.CommandText = "SELECT owner_project_path FROM session LIMIT 0;";
            using var _ = probe.ExecuteReader();
            hasOwnerPath = true;
        }
        catch
        {
            hasOwnerPath = false;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = hasOwnerPath
            ? "SELECT id, coalesce(title,''), coalesce(project_id,''), coalesce(directory,''), owner_project_path FROM session;"
            : "SELECT id, coalesce(title,''), coalesce(project_id,''), coalesce(directory,''), NULL FROM session;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0);
            map[id] = new SessionRow(id, r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4));
        }
        return map;
    }

    private static HashSet<string>? FilterAllowedSessions(UsageQuery query, Dictionary<string, SessionRow> sessions)
    {
        if (query.Scope == "all")
            return null;
        if (query.Scope is "session" or "turn")
            return [query.SessionId!];

        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in sessions.Values)
        {
            if (string.Equals(s.ProjectId, query.ProjectId, StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(s.OwnerProjectPath) && ZCodePaths.SamePath(s.OwnerProjectPath, query.ProjectId!))
                || (!string.IsNullOrEmpty(s.Directory) && ZCodePaths.SamePath(s.Directory, query.ProjectId!)))
            {
                allowed.Add(s.Id);
            }
        }
        return allowed;
    }

    private static List<TurnRow> LoadTurns(SqliteConnection conn, UsageQuery query, long? cutoffMs, HashSet<string>? allowed)
    {
        var list = new List<TurnRow>();
        if (!HostDatabase.TableExists(conn, "turn_usage"))
            return list;

        using var cmd = conn.CreateCommand();
        var sql = new StringBuilder("""
            SELECT coalesce(session_id,''), coalesce(turn_id,''),
                   coalesce(duration_ms,0), coalesce(time_to_first_token_ms,0),
                   coalesce(input_tokens,0), coalesce(output_tokens,0),
                   coalesce(cache_read_input_tokens,0), coalesce(cache_creation_input_tokens,0),
                   coalesce(tool_call_count,0), coalesce(tool_error_count,0)
            FROM turn_usage WHERE 1=1
            """);
        if (cutoffMs.HasValue)
        {
            sql.Append(" AND started_at >= $cutoff");
            cmd.Parameters.AddWithValue("$cutoff", cutoffMs.Value);
        }
        if (query.Scope == "turn")
        {
            sql.Append(" AND session_id = $sid AND turn_id = $tid");
            cmd.Parameters.AddWithValue("$sid", query.SessionId!);
            cmd.Parameters.AddWithValue("$tid", query.TurnId!);
        }
        else if (query.Scope == "session")
        {
            sql.Append(" AND session_id = $sid");
            cmd.Parameters.AddWithValue("$sid", query.SessionId!);
        }
        cmd.CommandText = sql.ToString();

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var sid = r.GetString(0);
            if (allowed is not null && !allowed.Contains(sid)) continue;
            list.Add(new TurnRow(sid, r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), r.GetInt64(9)));
        }
        return list;
    }

    private static List<ModelRow> LoadModels(SqliteConnection conn, UsageQuery query, long? cutoffMs, HashSet<string>? allowed)
    {
        var list = new List<ModelRow>();
        if (!HostDatabase.TableExists(conn, "model_usage"))
            return list;

        using var cmd = conn.CreateCommand();
        var sql = new StringBuilder("""
            SELECT coalesce(session_id,''), coalesce(provider_id,''), coalesce(model_id,''),
                   coalesce(started_at,0), coalesce(duration_ms,0), coalesce(time_to_first_token_ms,0),
                   coalesce(input_tokens,0), coalesce(output_tokens,0),
                   coalesce(cache_read_input_tokens,0), coalesce(cache_creation_input_tokens,0),
                   coalesce(computed_total_tokens,0)
            FROM model_usage WHERE 1=1
            """);
        if (cutoffMs.HasValue)
        {
            sql.Append(" AND started_at >= $cutoff");
            cmd.Parameters.AddWithValue("$cutoff", cutoffMs.Value);
        }
        if (query.Scope == "turn")
        {
            sql.Append(" AND session_id = $sid AND turn_id = $tid");
            cmd.Parameters.AddWithValue("$sid", query.SessionId!);
            cmd.Parameters.AddWithValue("$tid", query.TurnId!);
        }
        else if (query.Scope == "session")
        {
            sql.Append(" AND session_id = $sid");
            cmd.Parameters.AddWithValue("$sid", query.SessionId!);
        }
        cmd.CommandText = sql.ToString();

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var sid = r.GetString(0);
            if (allowed is not null && !allowed.Contains(sid)) continue;
            list.Add(new ModelRow(sid, r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), r.GetInt64(9), r.GetInt64(10)));
        }
        return list;
    }

    private static List<ToolRow> LoadTools(SqliteConnection conn, UsageQuery query, long? cutoffMs, HashSet<string>? allowed)
    {
        var list = new List<ToolRow>();
        if (!HostDatabase.TableExists(conn, "tool_usage"))
            return list;

        var cols = HostDatabase.GetTableColumns(conn, "tool_usage");
        bool hasSession = cols.Contains("session_id");
        bool hasTurn = cols.Contains("turn_id");

        using var cmd = conn.CreateCommand();
        var sql = new StringBuilder(hasSession
            ? "SELECT coalesce(session_id,''), coalesce(tool_name,''), coalesce(status,''), coalesce(duration_ms,0) FROM tool_usage WHERE 1=1"
            : "SELECT '', coalesce(tool_name,''), coalesce(status,''), coalesce(duration_ms,0) FROM tool_usage WHERE 1=1");
        if (cutoffMs.HasValue && cols.Contains("started_at"))
        {
            sql.Append(" AND started_at >= $cutoff");
            cmd.Parameters.AddWithValue("$cutoff", cutoffMs.Value);
        }
        if (query.Scope == "turn" && hasSession && hasTurn)
        {
            sql.Append(" AND session_id = $sid AND turn_id = $tid");
            cmd.Parameters.AddWithValue("$sid", query.SessionId!);
            cmd.Parameters.AddWithValue("$tid", query.TurnId!);
        }
        else if (query.Scope == "session" && hasSession)
        {
            sql.Append(" AND session_id = $sid");
            cmd.Parameters.AddWithValue("$sid", query.SessionId!);
        }
        cmd.CommandText = sql.ToString();

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var sid = r.GetString(0);
            if (allowed is not null && hasSession && !allowed.Contains(sid)) continue;
            list.Add(new ToolRow(r.GetString(1), r.GetString(2), r.GetInt64(3)));
        }
        return list;
    }

    private static List<ExportRow> LoadExportRows(SqliteConnection conn, UsageQuery query, long? cutoffMs, HashSet<string>? allowed)
    {
        var list = new List<ExportRow>();
        if (!HostDatabase.TableExists(conn, "model_usage"))
            return list;

        var cols = HostDatabase.GetTableColumns(conn, "model_usage");
        string turnExpr = cols.Contains("turn_id") ? "coalesce(turn_id,'')" : "''";
        string statusExpr = cols.Contains("status") ? "coalesce(status,'')" : "''";

        using var cmd = conn.CreateCommand();
        var sql = new StringBuilder($"""
            SELECT coalesce(started_at,0), coalesce(session_id,''), {turnExpr},
                   coalesce(provider_id,''), coalesce(model_id,''),
                   coalesce(input_tokens,0), coalesce(output_tokens,0),
                   coalesce(cache_read_input_tokens,0), coalesce(cache_creation_input_tokens,0),
                   coalesce(computed_total_tokens,0), coalesce(duration_ms,0),
                   coalesce(time_to_first_token_ms,0), {statusExpr}
            FROM model_usage WHERE 1=1
            """);
        if (cutoffMs.HasValue)
        {
            sql.Append(" AND started_at >= $cutoff");
            cmd.Parameters.AddWithValue("$cutoff", cutoffMs.Value);
        }
        if (query.Scope == "turn" && cols.Contains("turn_id"))
        {
            sql.Append(" AND session_id = $sid AND turn_id = $tid");
            cmd.Parameters.AddWithValue("$sid", query.SessionId!);
            cmd.Parameters.AddWithValue("$tid", query.TurnId!);
        }
        else if (query.Scope == "session")
        {
            sql.Append(" AND session_id = $sid");
            cmd.Parameters.AddWithValue("$sid", query.SessionId!);
        }
        sql.Append(" ORDER BY started_at DESC LIMIT ").Append(MaxExportRows);
        cmd.CommandText = sql.ToString();

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var sid = r.GetString(1);
            if (allowed is not null && !allowed.Contains(sid)) continue;
            list.Add(new ExportRow(r.GetInt64(0), sid, r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), r.GetInt64(9), r.GetInt64(10), r.GetInt64(11), r.GetString(12)));
        }
        return list;
    }

    private static JsonObject BuildEmptyDetail(UsageQuery query, long? cutoffMs, long nowMs) => new()
    {
        ["scope"] = query.Scope,
        ["window"] = query.Window,
        ["currency"] = query.Currency,
        ["exchangeRate"] = UsdCnyRate,
        ["generatedAt"] = nowMs,
        ["source"] = "local-db",
        ["fromMs"] = cutoffMs.HasValue ? JsonValue.Create(cutoffMs.Value) : null,
        ["toMs"] = nowMs,
        ["overview"] = new JsonObject
        {
            ["totalTokens"] = 0,
            ["inputTokens"] = 0,
            ["outputTokens"] = 0,
            ["cacheReadTokens"] = 0,
            ["cacheWriteTokens"] = 0,
            ["cacheHitRate"] = 0.0,
            ["requests"] = 0,
            ["turns"] = 0,
            ["avgTtftMs"] = 0.0,
            ["avgTokPerSec"] = 0.0,
            ["avgDurationMs"] = 0.0,
            ["p50TokPerSec"] = 0.0,
            ["p95TokPerSec"] = 0.0,
            ["p50DurationMs"] = 0.0,
            ["p95DurationMs"] = 0.0,
            ["toolCalls"] = 0,
            ["toolErrors"] = 0,
            ["costUsd"] = 0.0,
            ["costCny"] = 0.0,
        },
        ["models"] = new JsonArray(),
        ["sessions"] = new JsonArray(),
        ["projects"] = new JsonArray(),
        ["daily"] = new JsonArray(),
        ["tools"] = new JsonArray(),
    };

    private static long? ComputeCutoffMs(string window, int tzOffsetMinutes, long nowMs)
    {
        int backDays = window switch
        {
            "today" => 0,
            "7d" => 6,
            "30d" => 29,
            "90d" => 89,
            "365d" => 364,
            "all" => -1,
            _ => 6,
        };
        if (backDays < 0) return null;

        long offsetMs = tzOffsetMinutes * 60_000L;
        long localMs = nowMs + offsetMs;
        long localDayStart = localMs - ((localMs % DayMs + DayMs) % DayMs);
        return localDayStart - offsetMs - backDays * DayMs;
    }

    private static string FormatLocalDate(long epochMs, int tzOffsetMinutes)
    {
        var dto = DateTimeOffset.FromUnixTimeMilliseconds(epochMs).ToOffset(TimeSpan.FromMinutes(tzOffsetMinutes));
        return dto.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static double ComputeRate(long outputTokens, long durationMs) =>
        outputTokens > 0 && durationMs > 0 ? Round2(outputTokens * 1000.0 / durationMs) : 0.0;

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 1) return sorted[0];
        double idx = (p / 100.0) * (sorted.Length - 1);
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        if (lo == hi) return sorted[lo];
        double frac = idx - lo;
        return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
    }

    private static string CsvEscape(string s)
    {
        if (s.IndexOfAny([',', '"', '\r', '\n']) < 0) return s;
        return "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static double Round2(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
    private static double Round4(double v) => Math.Round(v, 4, MidpointRounding.AwayFromZero);
    private static double Round6(double v) => Math.Round(v, 6, MidpointRounding.AwayFromZero);
}
