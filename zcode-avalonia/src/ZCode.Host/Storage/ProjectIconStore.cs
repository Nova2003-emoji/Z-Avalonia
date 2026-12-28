using System.Collections.Frozen;
using System.Buffers;
using System.Text;
using System.Text.Json;
using ZCode.Host.Host;

namespace ZCode.Host.Storage;

/// <summary>
/// Sidecar <c>$ZCODE_HOME/project-icons.json</c> store matching <c>zcode-core/src/project_icons.rs</c> 1:1.
/// </summary>
public sealed class ProjectIconStore
{
    public const int MaxIconChars = 8;

    public static readonly FrozenSet<string> BuiltInIcons = new[]
    {
        "folder", "code", "star", "bolt", "terminal", "robot", "book", "bug",
        "chart", "rocket", "heart", "flag", "flask", "cloud", "database",
        "gamepad", "music", "palette", "shield", "wrench", "globe", "layers",
        "branch", "tag", "pin",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly ZCodePaths _paths;
    private readonly Lock _gate = new();

    public ProjectIconStore(ZCodePaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    public SortedDictionary<string, string> ReadAll()
    {
        lock (_gate)
        {
            return ReadAllUnlocked();
        }
    }

    public string? SetIcon(string projectId, string? icon)
    {
        var validatedId = ValidateProjectId(projectId);
        var validatedIcon = ValidateIcon(icon);

        lock (_gate)
        {
            var map = ReadAllUnlocked();
            if (validatedIcon is null)
                map.Remove(validatedId);
            else
                map[validatedId] = validatedIcon;

            WriteAtomicUnlocked(map);
        }

        return validatedIcon;
    }

    public static string ValidateProjectId(string? projectId)
    {
        var trimmed = projectId?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 200)
            throw HostRpcException.InvalidParams("project.icon-project-id: projectId must be 1..=200 chars");
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains('\0'))
            throw HostRpcException.InvalidParams("project.icon-project-id: invalid characters");
        return trimmed;
    }

    public static string? ValidateIcon(string? rawIcon)
    {
        if (string.IsNullOrWhiteSpace(rawIcon))
            return null;

        var trimmed = rawIcon.Trim();
        int scalarCount = 0;
        bool allAscii = true;

        foreach (var rune in trimmed.EnumerateRunes())
        {
            scalarCount++;
            if (scalarCount > MaxIconChars)
                throw HostRpcException.InvalidParams($"project.icon-too-long: max {MaxIconChars} chars");

            if (Rune.IsControl(rune) || Rune.IsWhiteSpace(rune))
                throw HostRpcException.InvalidParams("project.icon-invalid-char");

            if (rune.IsAscii)
            {
                char ch = (char)rune.Value;
                if (ch is '<' or '>' or '&' or '"' or '\'' or '\\' or '/' or ':')
                    throw HostRpcException.InvalidParams("project.icon-invalid-char");
            }
            else
            {
                allAscii = false;
            }
        }

        if (allAscii)
        {
            if (!char.IsAsciiLetterLower(trimmed[0]))
                throw HostRpcException.InvalidParams($"project.icon-unknown: {trimmed}");
            foreach (char c in trimmed)
            {
                if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
                    throw HostRpcException.InvalidParams($"project.icon-unknown: {trimmed}");
            }
            if (!BuiltInIcons.Contains(trimmed))
                throw HostRpcException.InvalidParams($"project.icon-unknown: {trimmed}");
        }

        return trimmed;
    }

    private SortedDictionary<string, string> ReadAllUnlocked()
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var path = _paths.ProjectIconsPath;
        if (!File.Exists(path)) return map;

        try
        {
            var bytes = File.ReadAllBytes(path);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("icons", out var icons)
                || icons.ValueKind != JsonValueKind.Object)
            {
                return map;
            }

            foreach (var prop in icons.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                try
                {
                    var id = ValidateProjectId(prop.Name);
                    var icon = ValidateIcon(prop.Value.GetString());
                    if (icon is not null)
                        map[id] = icon;
                }
                catch (HostRpcException)
                {
                    // Filter out invalid entries on read, matching Rust.
                }
            }
        }
        catch
        {
            // Invalid JSON -> empty map, matching Rust.
        }

        return map;
    }

    private void WriteAtomicUnlocked(SortedDictionary<string, string> map)
    {
        var path = _paths.ProjectIconsPath;
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 1);
            w.WritePropertyName("icons");
            w.WriteStartObject();
            foreach (var (k, v) in map)
                w.WriteString(k, v);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        var tempPath = Path.ChangeExtension(path, ".json.tmp");
        try
        {
            File.WriteAllBytes(tempPath, buffer.WrittenSpan.ToArray());
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            try { File.Delete(tempPath); } catch { }
            throw HostRpcException.StorageError($"project.icon-write: {ex.Message}");
        }
    }
}
