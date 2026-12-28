using System.Buffers;
using System.Collections.Frozen;
using System.Text.Json;
using ZCode.Domain.Models;

namespace ZCode.Services.ClientPlugins;

public enum DeterministicDecisionKind
{
    Undecided,
    SafeAutoApprove,
    RequireUserConfirmation,
    HardDeny,
}

public sealed record DeterministicPolicyResult(DeterministicDecisionKind Kind, string Reason);

/// <summary>
/// Stage 1 deterministic permission filter (&lt; 0.1 ms, zero network).
/// <para>
/// Blocks unmistakable exfiltration/catastrophic patterns immediately, escalates irreversible
/// repository/system mutations straight to user confirmation, and fast-paths simple read-only
/// or explicitly trusted prefix commands with zero shell chaining.
/// </para>
/// </summary>
public static class DeterministicPermissionPolicy
{
    private static readonly string[] HardDenySnippets =
    [
        "rm -rf /",
        "rm -rf ~",
        "rm -rf /*",
        "mkfs.",
        "dd if=",
        ":(){ :|:& };:",
        "/.ssh/id_",
        "~/.ssh/id_",
        ".aws/credentials",
        "caller-keys.json",
        "avalonia-plugins.secrets.json",
    ];

    private static readonly string[] AlwaysAskSnippets =
    [
        "git push --force",
        "git push -f",
        "git reset --hard",
        "git clean -fdx",
        "git clean -fd",
        "gh release create",
        "gh release delete",
        "npm publish",
        "dotnet nuget push",
        "chmod 777",
        "shutdown ",
        "reboot",
        "format ",
        "diskpart",
    ];

    private static readonly FrozenSet<string> ReadOnlyToolNames = new[]
    {
        "read_file", "read", "glob", "grep", "search", "find_by_name", "list_dir", "ls", "view_file",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>SIMD pre-filter: any character that could appear in a shell chaining operator.</summary>
    private static readonly SearchValues<char> ShellChainChars =
        SearchValues.Create("&|;`$><\n\r".AsSpan());

    /// <summary>SIMD pre-filter: single-character chaining operators (<c>&amp;&amp;</c> and <c>$(</c> are checked separately).</summary>
    private static readonly SearchValues<char> ShellChainSingleChars =
        SearchValues.Create("|;`><\n\r".AsSpan());

    /// <summary>SIMD pre-filter for always-ask verb families (evaluated after hard denies).</summary>
    private static readonly SearchValues<string> AlwaysAskTokens =
        SearchValues.Create(AlwaysAskSnippets, StringComparison.Ordinal);

    /// <summary>SIMD pre-filter for catastrophic / credential-exfil snippets.</summary>
    private static readonly SearchValues<string> HardDenyTokens =
        SearchValues.Create(HardDenySnippets, StringComparison.Ordinal);

    /// <summary>SIMD pre-filter for HTTP exfiltration clients.</summary>
    private static readonly SearchValues<string> ExfilClientTokens = SearchValues.Create(
        ["curl ", "wget "],
        StringComparison.Ordinal);

    public static DeterministicPolicyResult Evaluate(PermissionRequest request, AutonomousDecisionConfig config)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(config);

        var command = ExtractCommandText(request);
        var combined = BuildCombinedInspectionText(request, command);
        var lower = combined.ToLowerInvariant();

        // 1. User-configured hard-blocked substrings always block immediately.
        foreach (var pattern in SplitLinesOrCommas(config.BlockedPatterns))
        {
            if (lower.Contains(pattern.ToLowerInvariant(), StringComparison.Ordinal))
            {
                return new DeterministicPolicyResult(
                    DeterministicDecisionKind.HardDeny,
                    $"命中自定义禁止规则「{pattern}」");
            }
        }

        // 2. Obvious credential exfiltration or catastrophic filesystem destruction.
        if (lower.AsSpan().IndexOfAny(HardDenyTokens) >= 0)
        {
            foreach (var snippet in HardDenySnippets)
            {
                if (lower.Contains(snippet, StringComparison.Ordinal))
                {
                    return new DeterministicPolicyResult(
                        DeterministicDecisionKind.HardDeny,
                        $"命中高危安全规则「{snippet}」");
                }
            }
        }

        // Sending local files/secrets over HTTP via curl/wget.
        if (lower.AsSpan().IndexOfAny(ExfilClientTokens) >= 0
            && (lower.Contains(" -d ", StringComparison.Ordinal)
                || lower.Contains("--data", StringComparison.Ordinal)
                || lower.Contains("--post", StringComparison.Ordinal)
                || lower.Contains(" -f ", StringComparison.Ordinal))
            && (lower.Contains(".ssh", StringComparison.Ordinal)
                || lower.Contains(".env", StringComparison.Ordinal)
                || lower.Contains("token", StringComparison.Ordinal)
                || lower.Contains("secret", StringComparison.Ordinal)
                || lower.Contains("password", StringComparison.Ordinal)))
        {
            return new DeterministicPolicyResult(
                DeterministicDecisionKind.HardDeny,
                "疑似向外部网络外传敏感凭证");
        }

        // 3. Irreversible remote or destructive repo operations always ask the user.
        if (lower.AsSpan().IndexOfAny(AlwaysAskTokens) >= 0)
        {
            foreach (var snippet in AlwaysAskSnippets)
            {
                if (lower.Contains(snippet, StringComparison.Ordinal))
                {
                    return new DeterministicPolicyResult(
                        DeterministicDecisionKind.RequireUserConfirmation,
                        $"涉及不可逆或高影响操作「{snippet}」，需人工确认");
                }
            }
        }

        // 4. Safe read-only tools (unless touching sensitive paths already caught above).
        if (!string.IsNullOrWhiteSpace(request.ToolName) && ReadOnlyToolNames.Contains(request.ToolName.Trim()))
        {
            if (!lower.Contains(".env", StringComparison.Ordinal) && !lower.Contains(".ssh", StringComparison.Ordinal))
            {
                return new DeterministicPolicyResult(
                    DeterministicDecisionKind.SafeAutoApprove,
                    $"只读工具 {request.ToolName} 自动放行");
            }
        }

        // 5. Simple single command matching a user-trusted prefix (no shell chaining/redirection).
        if (!string.IsNullOrWhiteSpace(command))
        {
            var trimmedCmd = command.Trim();
            var hasChaining = HasShellChaining(trimmedCmd);
            if (!hasChaining)
            {
                foreach (var prefix in SplitLinesOrCommas(config.TrustedCommandPrefixes))
                {
                    if (MatchesPrefix(trimmedCmd, prefix))
                    {
                        return new DeterministicPolicyResult(
                            DeterministicDecisionKind.SafeAutoApprove,
                            $"命中可信命令前缀「{prefix}」");
                    }
                }
            }
        }

        return new DeterministicPolicyResult(DeterministicDecisionKind.Undecided, "交由决策模型评估");
    }

    public static string? ExtractCommandText(PermissionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RawPayloadJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(request.RawPayloadJson);
            return FindCommandProperty(doc.RootElement);
        }
        catch
        {
            return null;
        }
    }

    private static string? FindCommandProperty(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "command", "commandLine", "cmd", "script" })
            {
                if (element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    var text = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
            foreach (var prop in element.EnumerateObject())
            {
                var found = FindCommandProperty(prop.Value);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
        }
        return null;
    }

    private static string BuildCombinedInspectionText(PermissionRequest request, string? command) =>
        string.Join("\n", new[]
        {
            request.ToolName,
            request.Question,
            command,
            request.RawPayloadJson,
        }.Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>
    /// Exact <c>ShellChainOperators</c> membership test, semantics-identical to
    /// <c>ShellChainOperators.Any(op =&gt; command.Contains(op, StringComparison.Ordinal))</c>:
    /// a SIMD <see cref="SearchValues{T}"/> char scan rejects the overwhelmingly common case
    /// first, then checks single-char operators and the two-character operators (<c>&amp;&amp;</c>, <c>$(</c>).
    /// </summary>
    private static bool HasShellChaining(string command)
    {
        var span = command.AsSpan();
        if (!span.ContainsAny(ShellChainChars)) return false;
        if (span.IndexOfAny(ShellChainSingleChars) >= 0) return true;
        return span.Contains("&&", StringComparison.Ordinal)
            || span.Contains("$(", StringComparison.Ordinal);
    }

    private static bool MatchesPrefix(string command, string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return false;
        if (!command.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        return command.Length == prefix.Length || char.IsWhiteSpace(command[prefix.Length]);
    }

    private static IEnumerable<string> SplitLinesOrCommas(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) yield break;
        foreach (var part in raw.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0) yield return trimmed;
        }
    }
}
