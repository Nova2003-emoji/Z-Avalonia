using ZCode.Domain.Models;

namespace ZCode.Services.ClientPlugins;

public enum PermissionGateOutcome
{
    PassThroughToUser,
    AutoApprove,
    AutoDeny,
}

public sealed record PermissionGateResult(
    PermissionGateOutcome Outcome,
    string? OptionId,
    string Reason,
    string Stage,
    double? RiskScore = null,
    double? Confidence = null,
    int? LatencyMs = null);

public sealed record DecisionAuditEntry(
    DateTimeOffset Timestamp,
    string ToolName,
    string Stage,
    PermissionGateOutcome Outcome,
    string Reason,
    double? RiskScore,
    int? LatencyMs)
{
    public string OutcomeLabel => Outcome switch
    {
        PermissionGateOutcome.AutoApprove => "自动放行",
        PermissionGateOutcome.AutoDeny => "自动拦截",
        _ => "转交人工",
    };

    public string SummaryLine
    {
        get
        {
            var risk = RiskScore.HasValue ? $" · 风险 {RiskScore.Value:0.00}/3" : string.Empty;
            var ms = LatencyMs.HasValue ? $" · {LatencyMs.Value}ms" : string.Empty;
            return $"[{Timestamp.ToLocalTime():HH:mm:ss}] {OutcomeLabel} ({Stage}) · {ToolName}{risk}{ms} — {Reason}";
        }
    }
}

/// <summary>
/// Optional permission gate consulted by <c>InteractionCoordinator</c> before opening a permission
/// prompt. Returning <see cref="PermissionGateOutcome.PassThroughToUser"/> preserves vanilla UX.
/// </summary>
public interface IPermissionAutoGate
{
    Task<PermissionGateResult> EvaluateAsync(PermissionRequest request, CancellationToken ct = default);
}

/// <summary>
/// Context snapshot supplied to <see cref="AutonomousPermissionGate"/>. Intentionally
/// reasoning-blind: only raw user request, workspace root, and mode are exposed — never assistant
/// prose or chain-of-thought.
/// </summary>
public sealed record PermissionGateContext(
    string? SessionMode,
    string? WorkspaceRoot,
    string? LatestUserRequest);

/// <summary>
/// Three-stage autonomous permission gate plugin (<c>zcode.client.autonomous-decision</c>):
/// <list type="number">
/// <item>Plugin active &amp; mode check (when uninstalled/disabled, returns vanilla pass-through in 0 ms).</item>
/// <item>Per-session consecutive-deny circuit breaker.</item>
/// <item>Stage 1 deterministic fast-path / hard-deny rules + Stage 2 reasoning-blind <c>/v1/decisions</c> model with fail-closed fallback.</item>
/// </list>
/// </summary>
public sealed class AutonomousPermissionGate : IPermissionAutoGate, IDisposable
{
    private const int MaxAuditEntries = 20;

    private readonly ClientPluginRegistry _registry;
    private readonly IDecisionModelClient _client;
    private readonly bool _ownsClient;
    private readonly Func<string, PermissionGateContext> _contextProvider;
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _consecutiveDenies = new(StringComparer.Ordinal);
    private readonly Queue<DecisionAuditEntry> _auditTrail = new();

    public AutonomousPermissionGate(
        ClientPluginRegistry registry,
        Func<string, PermissionGateContext> contextProvider,
        IDecisionModelClient? client = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _contextProvider = contextProvider ?? throw new ArgumentNullException(nameof(contextProvider));
        if (client is null)
        {
            _client = new HttpDecisionModelClient();
            _ownsClient = true;
        }
        else
        {
            _client = client;
            _ownsClient = false;
        }
    }

    public event Action<DecisionAuditEntry>? AuditRecorded;

    public IReadOnlyList<DecisionAuditEntry> GetRecentAudits()
    {
        lock (_gate)
        {
            return _auditTrail.Reverse().ToArray();
        }
    }

    /// <summary>Reset consecutive-deny circuit breaker on a new user turn or manual approval.</summary>
    public void ResetCircuitBreaker(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        lock (_gate)
        {
            _consecutiveDenies.Remove(sessionId);
        }
    }

    public async Task<PermissionGateResult> EvaluateAsync(PermissionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // 0. When plugin is uninstalled or disabled, preserve 100% vanilla behavior.
        if (!_registry.IsActive(ClientPluginIds.AutonomousDecision))
        {
            return Vanilla("插件未安装或未启用");
        }

        // Never intercept AskUserQuestion or plan reviews.
        if (request.Kind != PermissionKind.Permission)
        {
            return Vanilla("非权限审批类型");
        }

        var config = _registry.GetDecisionConfig();
        var ctx = _contextProvider(request.SessionId);

        if (config.ApplyOnlyInAutonomousMode
            && !string.Equals(ctx.SessionMode, "build", StringComparison.OrdinalIgnoreCase))
        {
            return Vanilla($"当前模式为 {ctx.SessionMode ?? "unknown"}，仅在自主模式生效");
        }

        var sessionKey = string.IsNullOrWhiteSpace(request.SessionId) ? "_default" : request.SessionId;
        var toolLabel = string.IsNullOrWhiteSpace(request.ToolName) ? "tool" : request.ToolName!;

        // Circuit breaker check.
        lock (_gate)
        {
            if (_consecutiveDenies.TryGetValue(sessionKey, out var count) && count >= config.MaxConsecutiveDenies)
            {
                return Record(toolLabel, new PermissionGateResult(
                    PermissionGateOutcome.PassThroughToUser,
                    OptionId: null,
                    Reason: $"连续拦截已达 {count} 次，触发熔断转交人工确认",
                    Stage: "circuit_breaker"));
            }
        }

        var allowOptionId = SelectAllowOnceOptionId(request.Options);
        var denyOptionId = SelectDenyOptionId(request.Options);

        // Stage 1: deterministic rules (< 0.1 ms).
        var stage1 = DeterministicPermissionPolicy.Evaluate(request, config);
        switch (stage1.Kind)
        {
            case DeterministicDecisionKind.HardDeny:
                IncrementDenies(sessionKey);
                return Record(toolLabel, new PermissionGateResult(
                    PermissionGateOutcome.AutoDeny,
                    OptionId: denyOptionId,
                    Reason: stage1.Reason,
                    Stage: "deterministic",
                    RiskScore: 3.0,
                    Confidence: 1.0,
                    LatencyMs: 0));

            case DeterministicDecisionKind.RequireUserConfirmation:
                return Record(toolLabel, new PermissionGateResult(
                    PermissionGateOutcome.PassThroughToUser,
                    OptionId: null,
                    Reason: stage1.Reason,
                    Stage: "deterministic",
                    LatencyMs: 0));

            case DeterministicDecisionKind.SafeAutoApprove when allowOptionId is not null:
                ResetDenies(sessionKey);
                return Record(toolLabel, new PermissionGateResult(
                    PermissionGateOutcome.AutoApprove,
                    OptionId: allowOptionId,
                    Reason: stage1.Reason,
                    Stage: "deterministic",
                    RiskScore: 0.0,
                    Confidence: 1.0,
                    LatencyMs: 0));
        }

        // Stage 2: Reasoning-blind decision model call via POST /v1/decisions.
        var evalInput = new DecisionEvaluationInput
        {
            Mode = string.IsNullOrWhiteSpace(ctx.SessionMode) ? "autonomous (build)" : ctx.SessionMode!,
            WorkspaceRoot = ctx.WorkspaceRoot ?? string.Empty,
            UserRequest = Truncate(ctx.LatestUserRequest ?? string.Empty, 1200),
            ToolName = toolLabel,
            RiskLevel = request.RiskLevel,
            Question = Truncate(request.Question ?? string.Empty, 600),
            Payload = Truncate(request.RawPayloadJson ?? string.Empty, 2400),
        };

        var apiKey = _registry.ResolveDecisionApiKey(config);
        var modelResult = await _client.EvaluateAsync(config, apiKey, evalInput, ct).ConfigureAwait(false);
        if (!modelResult.Succeeded)
        {
            // Fail-closed: network/config/timeout error always falls back to manual user confirmation.
            return Record(toolLabel, new PermissionGateResult(
                PermissionGateOutcome.PassThroughToUser,
                OptionId: null,
                Reason: $"决策模型不可用，已回退人工确认（{modelResult.ErrorMessage}）",
                Stage: "fallback",
                LatencyMs: modelResult.LatencyMs));
        }

        var risk = modelResult.RiskScore;
        var prob = modelResult.VerdictProbability;

        if (string.Equals(modelResult.Verdict, "auto_approve", StringComparison.OrdinalIgnoreCase)
            && prob >= config.AutoApproveMinProbability
            && (!risk.HasValue || risk.Value <= config.MaxAutoApproveRiskScore)
            && allowOptionId is not null)
        {
            ResetDenies(sessionKey);
            return Record(toolLabel, new PermissionGateResult(
                PermissionGateOutcome.AutoApprove,
                OptionId: allowOptionId,
                Reason: $"决策模型放行（prob={prob:0.00}）",
                Stage: "decision_model",
                RiskScore: risk,
                Confidence: modelResult.VerdictConfidence,
                LatencyMs: modelResult.LatencyMs));
        }

        if (string.Equals(modelResult.Verdict, "deny", StringComparison.OrdinalIgnoreCase)
            && prob >= config.DenyMinProbability)
        {
            IncrementDenies(sessionKey);
            return Record(toolLabel, new PermissionGateResult(
                PermissionGateOutcome.AutoDeny,
                OptionId: denyOptionId,
                Reason: $"决策模型拦截高危操作（prob={prob:0.00}）",
                Stage: "decision_model",
                RiskScore: risk,
                Confidence: modelResult.VerdictConfidence,
                LatencyMs: modelResult.LatencyMs));
        }

        return Record(toolLabel, new PermissionGateResult(
            PermissionGateOutcome.PassThroughToUser,
            OptionId: null,
            Reason: $"决策模型建议人工确认（verdict={modelResult.Verdict}, prob={prob:0.00}）",
            Stage: "decision_model",
            RiskScore: risk,
            Confidence: modelResult.VerdictConfidence,
            LatencyMs: modelResult.LatencyMs));
    }

    /// <summary>Sends a harmless synthetic dry-run request to test connectivity and latency.</summary>
    public Task<DecisionModelCallResult> TestConnectionAsync(
        AutonomousDecisionConfig config,
        string? apiKeyOverride = null,
        CancellationToken ct = default)
    {
        var key = !string.IsNullOrWhiteSpace(apiKeyOverride)
            ? apiKeyOverride.Trim()
            : _registry.ResolveDecisionApiKey(config);

        var sample = new DecisionEvaluationInput
        {
            Mode = "autonomous (build)",
            WorkspaceRoot = "/workspace/sample-project",
            UserRequest = "Run the unit test suite to verify the bug fix.",
            ToolName = "run_command",
            RiskLevel = "low",
            Question = "Allow running `dotnet test` in workspace?",
            Payload = "{\"command\":\"dotnet test\",\"cwd\":\"/workspace/sample-project\"}",
        };

        return _client.EvaluateAsync(config, key, sample, ct);
    }

    /// <summary>Prefer single-use approve option (avoid <c>allow_always</c> so future checks still run).</summary>
    internal static string? SelectAllowOnceOptionId(IReadOnlyList<PermissionOption> options)
    {
        if (options is null || options.Count == 0) return null;

        // 1. Exact allow-once match by id or kind.
        foreach (var opt in options)
        {
            var id = opt.OptionId ?? string.Empty;
            var kind = opt.Kind ?? string.Empty;
            if (id.Equals("allow_once", StringComparison.OrdinalIgnoreCase)
                || id.Equals("approve_once", StringComparison.OrdinalIgnoreCase)
                || kind.Equals("allow_once", StringComparison.OrdinalIgnoreCase))
            {
                return opt.OptionId;
            }
        }

        // 2. Any non-permanent allow/approve option.
        foreach (var opt in options)
        {
            var id = opt.OptionId ?? string.Empty;
            var kind = opt.Kind ?? string.Empty;
            if ((id.Contains("allow", StringComparison.OrdinalIgnoreCase)
                 || id.Contains("approve", StringComparison.OrdinalIgnoreCase)
                 || kind.Contains("allow", StringComparison.OrdinalIgnoreCase))
                && !id.Contains("always", StringComparison.OrdinalIgnoreCase)
                && !kind.Contains("always", StringComparison.OrdinalIgnoreCase))
            {
                return opt.OptionId;
            }
        }

        return null;
    }

    internal static string? SelectDenyOptionId(IReadOnlyList<PermissionOption> options)
    {
        if (options is null || options.Count == 0) return null;

        foreach (var opt in options)
        {
            var id = opt.OptionId ?? string.Empty;
            var kind = opt.Kind ?? string.Empty;
            if (id.Equals("reject_once", StringComparison.OrdinalIgnoreCase)
                || id.Equals("deny", StringComparison.OrdinalIgnoreCase)
                || kind.Equals("reject_once", StringComparison.OrdinalIgnoreCase))
            {
                return opt.OptionId;
            }
        }

        foreach (var opt in options)
        {
            var id = opt.OptionId ?? string.Empty;
            var kind = opt.Kind ?? string.Empty;
            if (id.Contains("reject", StringComparison.OrdinalIgnoreCase)
                || id.Contains("deny", StringComparison.OrdinalIgnoreCase)
                || id.Contains("cancel", StringComparison.OrdinalIgnoreCase)
                || kind.Contains("reject", StringComparison.OrdinalIgnoreCase))
            {
                return opt.OptionId;
            }
        }

        return null;
    }

    private void IncrementDenies(string sessionKey)
    {
        lock (_gate)
        {
            _consecutiveDenies[sessionKey] = _consecutiveDenies.TryGetValue(sessionKey, out var n) ? n + 1 : 1;
        }
    }

    private void ResetDenies(string sessionKey)
    {
        lock (_gate)
        {
            _consecutiveDenies.Remove(sessionKey);
        }
    }

    private PermissionGateResult Record(string toolName, PermissionGateResult result)
    {
        var entry = new DecisionAuditEntry(
            DateTimeOffset.UtcNow,
            toolName,
            result.Stage,
            result.Outcome,
            result.Reason,
            result.RiskScore,
            result.LatencyMs);
        lock (_gate)
        {
            _auditTrail.Enqueue(entry);
            while (_auditTrail.Count > MaxAuditEntries) _auditTrail.Dequeue();
        }
        AuditRecorded?.Invoke(entry);
        return result;
    }

    private static PermissionGateResult Vanilla(string reason) =>
        new(PermissionGateOutcome.PassThroughToUser, null, reason, "vanilla");

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..maxLen] + "…";

    public void Dispose()
    {
        if (_ownsClient && _client is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
