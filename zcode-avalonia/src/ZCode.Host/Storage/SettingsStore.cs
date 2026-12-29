using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Host;

namespace ZCode.Host.Storage;

/// <summary>
/// Manages <c>&lt;home&gt;/.zcode/v2/setting.json</c> (with an atomic OS file lock, checked read,
/// deep object merge, and atomic write) and <c>&lt;home&gt;/.zcode/AGENTS.md</c>.
/// Mirrors <c>hostsvc.rs::try_update_settings</c> and <c>methods/setting.rs</c>.
/// </summary>
public sealed class SettingsStore
{
    private readonly ZCodePaths _paths;
    private readonly Lock _gate = new();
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

    internal static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Takes an exclusive OS-level lock on <paramref name="lockPath"/> — an atomic
    /// <c>FileShare.None</c> open. Unlike a "check then create directory" scheme this cannot race:
    /// the kernel grants the handle to exactly one opener, and the OS releases it if the holder
    /// crashes (so a stale lock can never wedge future updates). The lock file itself is deliberately
    /// left on disk and reused; deleting it would reintroduce a create/delete race.
    /// </summary>
    internal static IDisposable AcquireDirectoryLock(string lockPath)
    {
        var deadline = Environment.TickCount64 + (long)LockTimeout.TotalMilliseconds;
        var directory = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // Upgrade safety: earlier releases used `setting.json.lock` as a directory lock. If a
        // leftover directory sits at `lockPath`, remove it if empty or fall back to a sibling file
        // so FileStream open never fails with UnauthorizedAccessException on Windows.
        if (Directory.Exists(lockPath))
        {
            try { Directory.Delete(lockPath, recursive: false); }
            catch { lockPath += ".file"; }
        }

        while (true)
        {
            try
            {
                var stream = new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
                if (!OperatingSystem.IsWindows())
                {
                    try { File.SetUnixFileMode(lockPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                }
                return stream;
            }
            catch (IOException)
            {
                // Held by another writer (or a transient sharing violation); retry until deadline.
            }
            catch (UnauthorizedAccessException)
            {
                throw HostRpcException.StorageError($"settings.lock-denied: {lockPath}");
            }

            if (Environment.TickCount64 >= deadline)
                throw HostRpcException.StorageError($"settings.lock-timeout: {lockPath}");

            Thread.Sleep(20);
        }
    }
}
