using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Host;

namespace ZCode.Host.Storage;

/// <summary>
/// Manages <c>&lt;home&gt;/.zcode/v2/setting.json</c> (with directory lock, checked read,
/// deep object merge, and atomic write) and <c>&lt;home&gt;/.zcode/AGENTS.md</c>.
/// Mirrors <c>hostsvc.rs::try_update_settings</c> and <c>methods/setting.rs</c>.
/// </summary>
public sealed class SettingsStore
{
    private readonly ZCodePaths _paths;
    private readonly object _gate = new();
    private long _revision;

    public SettingsStore(ZCodePaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    public long Revision => Volatile.Read(ref _revision);

    public JsonObject ReadSettings()
    {
        lock (_gate)
        {
            var path = _paths.SettingsPath;
            if (!File.Exists(path))
                return new JsonObject();

            try
            {
                var text = File.ReadAllText(path, Encoding.UTF8);
                var node = JsonNode.Parse(text);
                return node as JsonObject ?? new JsonObject();
            }
            catch
            {
                return new JsonObject();
            }
        }
    }

    /// <summary>
    /// Locked read-merge-write transaction. Aborts with <c>settings.unreadable</c> if the
    /// existing file is corrupt instead of silently overwriting it with defaults.
    /// </summary>
    public JsonObject UpdateSettings(JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object)
            throw HostRpcException.InvalidParams("patch must be an object");

        lock (_gate)
        {
            var path = _paths.SettingsPath;
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            using var fileLock = AcquireDirectoryLock(path + ".lock");

            JsonObject current;
            if (File.Exists(path))
            {
                try
                {
                    var text = File.ReadAllText(path, Encoding.UTF8);
                    var parsed = JsonNode.Parse(text);
                    if (parsed is not JsonObject obj)
                        throw new JsonException("expected top-level JSON object");
                    current = obj;
                }
                catch (Exception ex)
                {
                    throw HostRpcException.StorageError($"settings.unreadable: {ex.Message}");
                }
            }
            else
            {
                current = new JsonObject();
            }

            var patchNode = JsonNode.Parse(patch.GetRawText()) as JsonObject
                ?? throw HostRpcException.InvalidParams("patch must be an object");

            DeepMerge(current, patchNode);
            var jsonText = current.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            WriteAtomicPrivate(path, jsonText);
            Interlocked.Increment(ref _revision);
            return current;
        }
    }

    public (string Content, string NormalizedPath, bool Exists) GetUserInstructions()
    {
        var path = _paths.UserInstructionsPath;
        var norm = ZCodePaths.Normalize(path);
        if (!File.Exists(path))
            return (string.Empty, norm, false);

        try
        {
            var content = File.ReadAllText(path, Encoding.UTF8);
            return (content, norm, true);
        }
        catch (Exception ex)
        {
            throw HostRpcException.StorageError($"setting.user-instructions-read: {ex.Message}");
        }
    }

    public (string Content, string NormalizedPath, bool Exists) SaveUserInstructions(string content)
    {
        var path = _paths.UserInstructionsPath;
        var norm = ZCodePaths.Normalize(path);
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
        {
            try
            {
                Directory.CreateDirectory(parent);
            }
            catch (Exception ex)
            {
                throw HostRpcException.StorageError($"setting.user-instructions-dir: {ex.Message}");
            }
        }

        var tmp = Path.Combine(
            parent ?? ".",
            $".AGENTS.md.{Environment.ProcessId}-{DateTimeOffset.UtcNow.Ticks}.tmp");
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
            return (content, norm, true);
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch { }
            throw HostRpcException.StorageError($"setting.user-instructions-write: {ex.Message}");
        }
    }

    private static void DeepMerge(JsonObject target, JsonObject patch)
    {
        foreach (var kv in patch)
        {
            if (kv.Value is JsonObject patchChild && target[kv.Key] is JsonObject targetChild)
            {
                DeepMerge(targetChild, patchChild);
            }
            else
            {
                target[kv.Key] = kv.Value?.DeepClone();
            }
        }
    }

    private static void WriteAtomicPrivate(string path, string content)
    {
        var parent = Path.GetDirectoryName(path) ?? ".";
        var tmp = Path.Combine(parent, $".setting.json.{Environment.ProcessId}-{DateTimeOffset.UtcNow.Ticks}.tmp");
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                    // Best-effort private permissions on Unix.
                }
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch { }
            throw HostRpcException.StorageError($"settings.write: {ex.Message}");
        }
    }

    private static DirectoryLock AcquireDirectoryLock(string lockDir)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (true)
        {
            try
            {
                if (!Directory.Exists(lockDir))
                {
                    Directory.CreateDirectory(lockDir);
                    return new DirectoryLock(lockDir);
                }

                // Reclaim stale locks older than 30s.
                var age = DateTime.UtcNow - Directory.GetLastWriteTimeUtc(lockDir);
                if (age > TimeSpan.FromSeconds(30))
                {
                    try { Directory.Delete(lockDir, recursive: true); } catch { }
                    continue;
                }
            }
            catch
            {
                // Contended; retry until deadline.
            }

            if (Environment.TickCount64 >= deadline)
                throw HostRpcException.StorageError($"settings.lock-timeout: {lockDir}");

            Thread.Sleep(25);
        }
    }

    private sealed class DirectoryLock(string dir) : IDisposable
    {
        public void Dispose()
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
