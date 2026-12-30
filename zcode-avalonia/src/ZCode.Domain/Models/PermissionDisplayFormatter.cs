using System.Text;
using System.Text.Json;
using ZCode.Domain.Localization;

namespace ZCode.Domain.Models;

/// <summary>
/// Extracts human-readable command/path details from raw agent permission payloads and localizes
/// risk levels and option labels consistently across desktop inline cards, dialogs, and Web Remote.
/// </summary>
public static class PermissionDisplayFormatter
{
    public sealed record ExtractedDetail(string? Summary, string? CommandOrArgs);

    private static readonly string[] CommandKeys = ["command", "commandLine", "cmd", "script"];
    private static readonly string[] PathKeys = ["file_path", "filePath", "path", "target_file", "targetPath", "notebook_path", "url"];
    private static readonly string[] SummaryKeys = ["description", "reason", "summary", "title", "message"];
    private static readonly string[] PayloadContainerKeys = ["input", "toolInput", "args", "arguments", "params", "toolArgs", "data"];
    private static readonly HashSet<string> MetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "interactionId", "requestId", "sessionId", "turnId", "toolCallId", "toolName", "riskLevel",
        "kind", "question", "questions", "options", "expiresAt", "cwd", "workspacePath", "projectId",
        "permissionKind", "decision", "state", "status",
    };

    public static string LocalizeRiskLevel(string? riskLevel) => riskLevel?.Trim().ToLowerInvariant() switch
    {
        "high" or "critical" => AppStrings.Pick("高风险", "High risk"),
        "medium" or "moderate" => AppStrings.Pick("中等风险", "Medium risk"),
        "low" => AppStrings.Pick("低风险", "Low risk"),
        null or "" => string.Empty,
        _ => riskLevel.Trim(),
    };

    public static string LocalizeOptionLabel(PermissionOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        return LocalizeOptionLabel(option.Kind, option.Label, option.OptionId);
    }

    public static string LocalizeOptionLabel(string? kind, string? label, string? optionId)
    {
        var normalizedLabel = label?.Trim();
        if (!string.IsNullOrEmpty(normalizedLabel))
        {
            switch (normalizedLabel.ToLowerInvariant())
            {
                case "allow once":
                    return AppStrings.Pick("允许一次", "Allow once");
                case "always allow in this project":
                    return AppStrings.Pick("此项目始终允许", "Always allow in this project");
                case "always allow":
                    return AppStrings.Pick("始终允许", "Always allow");
                case "allow for session":
                case "allow in this session":
                case "allow for this session":
                    return AppStrings.Pick("本会话允许", "Allow for session");
                case "deny":
                case "reject":
                case "reject once":
                    return AppStrings.Pick("拒绝", "Deny");
            }
        }

        return kind?.Trim().ToLowerInvariant() switch
        {
            "allow_once" => AppStrings.Pick("允许一次", "Allow once"),
            "allow_always" => AppStrings.Pick("始终允许", "Always allow"),
            "allow_session" => AppStrings.Pick("本会话允许", "Allow for session"),
            "deny" or "reject" or "reject_once" => AppStrings.Pick("拒绝", "Deny"),
            _ => !string.IsNullOrWhiteSpace(normalizedLabel) ? normalizedLabel : (optionId ?? string.Empty),
        };
    }

    public static string? LocalizeOptionDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        var trimmed = description.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "do not ask again for matching requests in this project" =>
                AppStrings.Pick("此项目中同类请求不再询问", "Do not ask again for matching requests in this project"),
            "do not ask again for matching requests in this session" =>
                AppStrings.Pick("本次会话中同类请求不再询问", "Do not ask again for matching requests in this session"),
            "allow this tool call once" or "allow this single tool call" or "allow once" =>
                AppStrings.Pick("仅允许执行本次请求", "Allow this single request"),
            "deny this tool call" or "reject this request" or "deny" =>
                AppStrings.Pick("拒绝本次执行", "Deny this request"),
            _ => trimmed,
        };
    }

    public static ExtractedDetail ExtractDetail(PermissionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.RawPayloadJson))
        {
            return new ExtractedDetail(null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(request.RawPayloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ExtractedDetail(null, null);
            }

            var root = doc.RootElement;
            var summary = FindFirstStringRecursive(root, SummaryKeys, maxDepth: 4);
            var command = FindFirstStringRecursive(root, CommandKeys, maxDepth: 4);
            var cwd = FindFirstStringRecursive(root, ["cwd", "workdir", "workingDirectory"], maxDepth: 3);

            if (!string.IsNullOrWhiteSpace(command))
            {
                var body = !string.IsNullOrWhiteSpace(cwd) && !command.Contains(cwd, StringComparison.OrdinalIgnoreCase)
                    ? $"{command.Trim()}\n# 工作目录: {cwd.Trim()}"
                    : command.Trim();
                return new ExtractedDetail(summary, Truncate(body, 1200));
            }

            var path = FindFirstStringRecursive(root, PathKeys, maxDepth: 4);
            if (!string.IsNullOrWhiteSpace(path))
            {
                return new ExtractedDetail(summary, Truncate(path.Trim(), 600));
            }

            // Look for nested tool input/args object or stringified JSON.
            foreach (var key in PayloadContainerKeys)
            {
                if (!TryFindPropertyRecursive(root, key, maxDepth: 3, out var container)) continue;
                var formatted = FormatInputElement(container);
                if (!string.IsNullOrWhiteSpace(formatted))
                {
                    return new ExtractedDetail(summary, Truncate(formatted, 1000));
                }
            }

            // Last resort: render any remaining non-metadata payload fields.
            var fallback = FormatObjectExcludingMetadata(root);
            return new ExtractedDetail(summary, string.IsNullOrWhiteSpace(fallback) ? null : Truncate(fallback, 1000));
        }
        catch (JsonException)
        {
            return new ExtractedDetail(null, null);
        }
    }

    private static string? FormatInputElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var raw = element.GetString()?.Trim();
            if (string.IsNullOrEmpty(raw)) return null;
            if (raw.StartsWith('{'))
            {
                try
                {
                    using var nested = JsonDocument.Parse(raw);
                    var cmd = FindFirstStringRecursive(nested.RootElement, CommandKeys, maxDepth: 3)
                              ?? FindFirstStringRecursive(nested.RootElement, PathKeys, maxDepth: 3);
                    if (!string.IsNullOrWhiteSpace(cmd)) return cmd.Trim();
                }
                catch (JsonException)
                {
                }
            }
            return raw;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            var cmd = FindFirstStringRecursive(element, CommandKeys, maxDepth: 3)
                      ?? FindFirstStringRecursive(element, PathKeys, maxDepth: 3);
            if (!string.IsNullOrWhiteSpace(cmd)) return cmd.Trim();
            return FormatObjectExcludingMetadata(element);
        }

        return null;
    }

    private static string? FormatObjectExcludingMetadata(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        var sb = new StringBuilder();
        foreach (var prop in obj.EnumerateObject())
        {
            if (MetadataKeys.Contains(prop.Name)) continue;
            if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            var val = prop.Value.ValueKind == JsonValueKind.String
                ? prop.Value.GetString()?.Trim()
                : prop.Value.GetRawText();
            if (string.IsNullOrWhiteSpace(val)) continue;
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(prop.Name).Append(": ").Append(val);
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static string? FindFirstStringRecursive(JsonElement element, string[] keys, int maxDepth)
    {
        if (maxDepth < 0) return null;

        if (element.ValueKind == JsonValueKind.String)
        {
            var raw = element.GetString()?.Trim();
            if (!string.IsNullOrEmpty(raw) && raw.StartsWith('{') && maxDepth > 0)
            {
                try
                {
                    using var nested = JsonDocument.Parse(raw);
                    return FindFirstStringRecursive(nested.RootElement, keys, maxDepth - 1);
                }
                catch (JsonException)
                {
                }
            }
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object) return null;

        foreach (var key in keys)
        {
            if (element.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString()?.Trim();
                if (!string.IsNullOrEmpty(value)) return value;
            }
        }

        if (maxDepth == 0) return null;

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name.Equals("options", StringComparison.OrdinalIgnoreCase)) continue;
            var found = FindFirstStringRecursive(prop.Value, keys, maxDepth - 1);
            if (!string.IsNullOrEmpty(found)) return found;
        }

        return null;
    }

    private static bool TryFindPropertyRecursive(JsonElement element, string key, int maxDepth, out JsonElement value)
    {
        value = default;
        if (maxDepth < 0 || element.ValueKind != JsonValueKind.Object) return false;
        if (element.TryGetProperty(key, out value)) return true;
        if (maxDepth == 0) return false;
        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name.Equals("options", StringComparison.OrdinalIgnoreCase)) continue;
            if (TryFindPropertyRecursive(prop.Value, key, maxDepth - 1, out value)) return true;
        }
        return false;
    }

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..maxLen] + "\n…";
}
