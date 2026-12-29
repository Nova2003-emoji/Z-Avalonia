using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers <c>diagnostics.crashes</c> and <c>diagnostics.exportLogs</c>.
/// Mirrors <c>zcode-core/src/{diagnostics,crash}.rs</c> and <c>zcode-hostd/src/methods/diagnostics.rs</c>.
/// </summary>
public sealed class DiagnosticsHandlers
{
    public const long MaxCrashBytes = 2L * 1024 * 1024;

    /// <summary>Case-insensitive substring matcher (SIMD multi-pattern, no per-key loop).</summary>
    private static readonly SearchValues<string> SecretKeySubstrings = SearchValues.Create(
        ["token", "secret", "password", "passwd", "apikey", "api_key", "authorization", "credential"],
        StringComparison.OrdinalIgnoreCase);

    private readonly ZCodePaths _paths;
    private readonly SettingsStore _settings;
    private readonly IHostEventSink _events;

    public DiagnosticsHandlers(ZCodePaths paths, SettingsStore settings, IHostEventSink events)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _events = events ?? throw new ArgumentNullException(nameof(events));
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.DiagnosticsCrashes, HandleCrashes);
        dispatcher.Register(DomainProtocol.Methods.DiagnosticsExportLogs, HandleExportLogs);
    }

    private ValueTask<byte[]> HandleCrashes(JsonElement? p, CancellationToken ct)
    {
        var action = HostDatabase.GetTrimmedString(p, "action");
        if (string.Equals(action, "read", StringComparison.OrdinalIgnoreCase)
            || string.Equals(action, "get", StringComparison.OrdinalIgnoreCase))
        {
            var file = HostDatabase.GetTrimmedString(p, "file")
                ?? throw HostRpcException.InvalidParams("file is required to read");
            return ValueTask.FromResult(ReadCrashReport(file));
        }

        return ValueTask.FromResult(ListCrashReports());
    }

    private ValueTask<byte[]> HandleExportLogs(JsonElement? p, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var diagDir = _paths.DiagnosticsDir;
        try
        {
            Directory.CreateDirectory(diagDir);
        }
        catch (Exception ex)
        {
            throw HostRpcException.DiagnosticsError("diagnostics.error", $"mkdir diagnostics: {ex.Message}");
        }

        using var proc = Process.GetCurrentProcess();
        var snapshot = new JsonObject
        {
            ["version"] = 1,
            ["kind"] = "zcode-diagnostics",
            ["createdAt"] = now,
            ["appVersion"] = InProcessHostDispatcher.HostVersion,
            ["os"] = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
            ["arch"] = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            ["host"] = new JsonObject
            {
                ["pid"] = Environment.ProcessId,
                ["version"] = InProcessHostDispatcher.HostVersion,
                ["epoch"] = _events.Epoch,
                ["idleTtlSecs"] = 300,
                ["agentMode"] = "inproc",
                ["rssMb"] = proc.WorkingSet64 / (1024 * 1024),
                ["privateMb"] = proc.PrivateMemorySize64 / (1024 * 1024),
                ["threads"] = proc.Threads.Count,
            },
            ["agent"] = new JsonObject
            {
                ["state"] = "cold",
                ["workspaces"] = 0,
            },
            ["settings"] = _settings.ReadSettings().DeepClone(),
            ["crashes"] = JsonNode.Parse(Encoding.UTF8.GetString(ListCrashReports())),
        };

        var scrubbed = ScrubHome(Redact(snapshot), _paths.HomeDir);
        var json = scrubbed?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}";
        var fileName = $"diagnostics-{now}.json";
        var outPath = Path.Combine(diagDir, fileName);

        try
        {
            using (var fs = new FileStream(outPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var utf8 = Encoding.UTF8.GetBytes(json);
                fs.Write(utf8, 0, utf8.Length);
            }

            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(outPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch { }
            }

            var bytesWritten = new FileInfo(outPath).Length;
            var res = InProcessHostDispatcher.WriteJsonObject(w =>
            {
                w.WriteString("path", outPath);
                w.WriteString("file", fileName);
                w.WriteNumber("bytes", bytesWritten);
                w.WriteNumber("createdAt", now);
            });
            return ValueTask.FromResult(res);
        }
        catch (Exception ex)
        {
            throw HostRpcException.DiagnosticsError("diagnostics.error", $"export failed: {ex.Message}");
        }
    }

    private byte[] ListCrashReports()
    {
        var dir = _paths.CrashReportsDir;
        var normDir = ZCodePaths.Normalize(dir);
        var entries = new List<(string File, long Size, long UpdatedAt, string? Kind, string? Time, string? Message)>();
        var warnings = new List<string>();

        if (Directory.Exists(dir))
        {
            foreach (var fullPath in Directory.EnumerateFiles(dir, "crash-*.json"))
            {
                try
                {
                    var fi = new FileInfo(fullPath);
                    if (fi.LinkTarget is not null) continue;
                    if (fi.Length > MaxCrashBytes)
                    {
                        warnings.Add($"skipped oversized crash file: {fi.Name}");
                        continue;
                    }

                    string? kind = null;
                    string? time = null;
                    string? message = null;
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllBytes(fullPath));
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            kind = HostDatabase.GetTrimmedString(doc.RootElement, "kind");
                            time = HostDatabase.GetTrimmedString(doc.RootElement, "time");
                            message = HostDatabase.GetTrimmedString(doc.RootElement, "message");
                            if (message is not null && message.Length > 240)
                                message = message[..240];
                        }
                    }
                    catch
                    {
                        kind = "unparsed";
                    }

                    var updatedMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    entries.Add((fi.Name, fi.Length, updatedMs, kind, time, message));
                }
                catch (Exception ex)
                {
                    warnings.Add(ex.Message);
                }
            }
        }

        entries.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));

        return InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteString("directory", normDir);
            w.WritePropertyName("crashes");
            w.WriteStartArray();
            foreach (var e in entries)
            {
                w.WriteStartObject();
                w.WriteString("file", e.File);
                w.WriteNumber("sizeBytes", e.Size);
                w.WriteNumber("updatedAt", e.UpdatedAt);
                if (e.Kind is not null) w.WriteString("kind", e.Kind); else w.WriteNull("kind");
                if (e.Time is not null) w.WriteString("time", e.Time); else w.WriteNull("time");
                if (e.Message is not null) w.WriteString("message", e.Message); else w.WriteNull("message");
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WritePropertyName("warnings");
            w.WriteStartArray();
            foreach (var warn in warnings) w.WriteStringValue(warn);
            w.WriteEndArray();
        });
    }

    private byte[] ReadCrashReport(string file)
    {
        if (string.IsNullOrWhiteSpace(file)
            || file.Contains('/')
            || file.Contains('\\')
            || file.Contains("..", StringComparison.Ordinal)
            || !file.StartsWith("crash-", StringComparison.Ordinal)
            || !file.EndsWith(".json", StringComparison.Ordinal))
        {
            throw HostRpcException.DiagnosticsError("diagnostics.invalid", $"invalid crash file name: {file}");
        }

        var dir = Path.GetFullPath(_paths.CrashReportsDir);
        var full = Path.GetFullPath(Path.Combine(dir, file));
        if (!ZCodePaths.PathWithin(full, dir))
            throw HostRpcException.DiagnosticsError("diagnostics.invalid", "crash path escapes directory");

        if (!File.Exists(full))
            throw HostRpcException.DiagnosticsError("diagnostics.not-found", $"crash file not found: {file}");

        var fi = new FileInfo(full);
        if (fi.LinkTarget is not null)
            throw HostRpcException.DiagnosticsError("diagnostics.invalid", "symlinks are not allowed");
        if (fi.Length > MaxCrashBytes)
            throw HostRpcException.DiagnosticsError("diagnostics.too-large", $"crash file exceeds {MaxCrashBytes} bytes");

        var bytes = File.ReadAllBytes(full);
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            return InProcessHostDispatcher.WriteJsonObject(w =>
            {
                w.WriteString("file", file);
                w.WritePropertyName("report");
                doc.RootElement.WriteTo(w);
            });
        }
        catch
        {
            var lossy = Encoding.UTF8.GetString(bytes);
            return InProcessHostDispatcher.WriteJsonObject(w =>
            {
                w.WriteString("file", file);
                w.WritePropertyName("report");
                w.WriteStartObject();
                w.WriteString("kind", "unparsed");
                w.WriteString("message", lossy);
                w.WriteEndObject();
            });
        }
    }

    public static JsonNode? Redact(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var kv in obj)
                {
                    if (IsSecretKey(kv.Key))
                        copy[kv.Key] = "***";
                    else
                        copy[kv.Key] = Redact(kv.Value);
                }
                return copy;

            case JsonArray arr:
                var arrCopy = new JsonArray();
                foreach (var item in arr)
                    arrCopy.Add(Redact(item));
                return arrCopy;

            case JsonValue val when val.TryGetValue<string>(out var s):
                return IsSecretValue(s) ? JsonValue.Create("***") : JsonValue.Create(s);

            default:
                return node?.DeepClone();
        }
    }

    public static JsonNode? ScrubHome(JsonNode? node, string homeDir)
    {
        if (string.IsNullOrWhiteSpace(homeDir) || homeDir == ".")
            return node;

        var normHome = ZCodePaths.Normalize(homeDir);
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var kv in obj)
                    copy[kv.Key] = ScrubHome(kv.Value, homeDir);
                return copy;

            case JsonArray arr:
                var arrCopy = new JsonArray();
                foreach (var item in arr)
                    arrCopy.Add(ScrubHome(item, homeDir));
                return arrCopy;

            case JsonValue val when val.TryGetValue<string>(out var s):
                var replaced = s.Replace(homeDir, "~", StringComparison.Ordinal);
                if (!string.Equals(normHome, homeDir, StringComparison.Ordinal))
                    replaced = replaced.Replace(normHome, "~", StringComparison.Ordinal);
                return JsonValue.Create(replaced);

            default:
                return node?.DeepClone();
        }
    }

    private static bool IsSecretKey(string key) => key.AsSpan().ContainsAny(SecretKeySubstrings);

    private static bool IsSecretValue(string value)
    {
        if (value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (value.Contains("-----begin ", StringComparison.OrdinalIgnoreCase)
            && value.Contains("private key", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (value.Length >= 32)
        {
            bool hexLike = true;
            foreach (char c in value)
            {
                if (!(char.IsAsciiHexDigit(c) || c == '_' || c == '-'))
                {
                    hexLike = false;
                    break;
                }
            }
            if (hexLike) return true;
        }

        return false;
    }
}
