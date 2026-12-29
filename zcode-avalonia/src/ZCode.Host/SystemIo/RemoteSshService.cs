using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;

namespace ZCode.Host.SystemIo;

/// <summary>
/// Pure .NET implementation of <c>zcode-core/src/remote.rs</c>.
/// Manages persisted SSH host profiles/projects in <c>remote-state.json</c>,
/// validates OpenSSH targets safely, parses <c>~/.ssh/config</c>, and manages
/// OpenSSH CLI probe + local port-forward tunnel lifecycle.
/// </summary>
public sealed class RemoteSshService : IAsyncDisposable
{
    /// <summary>Hard cap on each captured stream of a one-shot probe (<c>ssh …</c>), in chars.</summary>
    internal const int MaxProbeStreamChars = 256 * 1024;

    /// <summary>How many chars of tunnel stdout/stderr are retained for diagnostics (the rest is drained and dropped).</summary>
    internal const int MaxTunnelTailChars = 8 * 1024;

    private readonly ZCodePaths _paths;
    private readonly IHostEventSink _events;
    private readonly Lock _stateGate = new();
    private readonly ConcurrentDictionary<string, ActiveTunnel> _tunnels = new(StringComparer.Ordinal);
    private JsonObject _state;
    private int _disposed;

    public RemoteSshService(ZCodePaths paths, IHostEventSink events)
    {
        _paths = paths;
        _events = events;
        _state = LoadState();
    }

    public string StatePath => Path.Combine(_paths.ZCodeHome, "remote-state.json");

    public JsonObject GetStatusSnapshot(bool includeAutoReconnect = true)
    {
        lock (_stateGate)
        {
            var hosts = BuildHostsArray();
            var entries = BuildEntriesArray();
            var obj = new JsonObject
            {
                ["hosts"] = hosts,
                ["entries"] = entries,
            };
            if (includeAutoReconnect)
                obj["autoReconnect"] = GetAutoReconnectLocked();
            return obj;
        }
    }

    public JsonObject SaveHost(string id, string? displayName, JsonObject target)
    {
        var trimmedId = id.Trim();
        if (string.IsNullOrEmpty(trimmedId))
            throw HostRpcException.InvalidParams("id is required");

        var sanitized = ValidateAndSanitizeTarget(target);

        lock (_stateGate)
        {
            var hosts = EnsureHostsArrayLocked();
            JsonObject? existing = null;
            int position = hosts.Count;

            for (int i = 0; i < hosts.Count; i++)
            {
                if (hosts[i] is JsonObject h && string.Equals(h["id"]?.GetValue<string>(), trimmedId, StringComparison.Ordinal))
                {
                    existing = h;
                    position = h["position"]?.GetValue<int>() ?? i;
                    break;
                }
            }

            var membershipId = existing?["membershipId"]?.GetValue<string>()
                ?? StableUuid($"remote-project-host:{trimmedId}");

            var record = new JsonObject
            {
                ["id"] = trimmedId,
                ["membershipId"] = membershipId,
                ["kind"] = "ssh",
                ["target"] = sanitized,
                ["position"] = position,
            };
            if (!string.IsNullOrWhiteSpace(displayName))
                record["displayName"] = displayName.Trim();

            if (existing is not null)
            {
                int idx = hosts.IndexOf(existing);
                hosts[idx] = record;
            }
            else
            {
                hosts.Add((JsonNode)record);
            }

            PersistStateLocked();
            return (JsonObject)record.DeepClone();
        }
    }

    public JsonObject RemoveHost(string hostId)
    {
        var trimmed = hostId.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw HostRpcException.InvalidParams("hostId is required");

        if (_tunnels.TryRemove(trimmed, out var active))
            active.Dispose();

        lock (_stateGate)
        {
            var hosts = EnsureHostsArrayLocked();
            for (int i = hosts.Count - 1; i >= 0; i--)
            {
                if (hosts[i] is JsonObject h && string.Equals(h["id"]?.GetValue<string>(), trimmed, StringComparison.Ordinal))
                    hosts.RemoveAt(i);
            }

            var entries = EnsureEntriesArrayLocked();
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (entries[i] is JsonObject e && string.Equals(e["hostId"]?.GetValue<string>(), trimmed, StringComparison.Ordinal))
                    entries.RemoveAt(i);
            }

            PersistStateLocked();

            return new JsonObject
            {
                ["removed"] = trimmed,
                ["hosts"] = BuildHostsArray(),
            };
        }
    }

    public async Task<JsonObject> ConnectAsync(string hostId, CancellationToken ct)
    {
        var trimmed = hostId.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw HostRpcException.InvalidParams("hostId is required");

        JsonObject? hostSnapshot;
        JsonObject? target;
        lock (_stateGate)
        {
            hostSnapshot = FindHostLocked(trimmed);
            target = hostSnapshot?["target"] as JsonObject;
        }

        if (hostSnapshot is null || target is null)
            throw RemoteError("remote.error", $"remote-project.host-not-found: {trimmed}");

        if (_tunnels.TryGetValue(trimmed, out var existing) && existing.IsAlive)
        {
            var online = (JsonObject)hostSnapshot.DeepClone();
            online["connectionStatus"] = "online";
            online["lastConnectionStatus"] = "online";
            return online;
        }

        var spec = ParseSpec(target);
        // Probe remote Linux host via OpenSSH CLI (30s timeout)
        var probeArgs = BuildSshBaseArgs(spec);
        probeArgs.Add("--");
        probeArgs.Add(spec.Destination);
        probeArgs.Add("sh -lc 'printf \"%s\\n%s\\n%s\\n\" \"$(uname -s)\" \"$(uname -m)\" \"$HOME\"'");

        var probeRes = await RunSshCommandAsync(probeArgs, 30_000, ct).ConfigureAwait(false);
        if (probeRes.ExitCode != 0)
            throw RemoteError("remote.ssh-failed", string.IsNullOrWhiteSpace(probeRes.Stderr) ? "SSH probe failed" : probeRes.Stderr.Trim());

        var lines = probeRes.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var os = lines.Length > 0 ? lines[0].Trim() : "";
        var arch = lines.Length > 1 ? lines[1].Trim() : "";
        if (!string.Equals(os, "Linux", StringComparison.OrdinalIgnoreCase)
            || (arch != "x86_64" && arch != "aarch64" && arch != "arm64"))
        {
            throw RemoteError("remote.unsupported-platform", $"Unsupported remote platform: {os}/{arch} (only Linux x86_64/arm64 supported)");
        }

        int localPort = FindFreeLocalPort();
        var tunnelArgs = BuildSshBaseArgs(spec);
        tunnelArgs.Add("-N");
        tunnelArgs.Add("-L");
        tunnelArgs.Add($"127.0.0.1:{localPort}:127.0.0.1:22");
        tunnelArgs.Add("--");
        tunnelArgs.Add(spec.Destination);

        var tunnelProc = StartSshBackground(tunnelArgs);
        var tunnel = new ActiveTunnel(trimmed, localPort, tunnelProc);
        _tunnels[trimmed] = tunnel;

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_stateGate)
        {
            SetHostStateLocked(trimmed, "online", nowMs);
            PersistStateLocked();
        }

        EmitRemoteStatus(trimmed, "online", nowMs);

        var result = (JsonObject)hostSnapshot.DeepClone();
        result["connectionStatus"] = "online";
        result["lastConnectionStatus"] = "online";
        return result;
    }

    public JsonObject Disconnect(string hostId)
    {
        var trimmed = hostId.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw HostRpcException.InvalidParams("hostId is required");

        bool wasActive = false;
        if (_tunnels.TryRemove(trimmed, out var tunnel))
        {
            wasActive = tunnel.IsAlive;
            tunnel.Dispose();
        }

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_stateGate)
        {
            SetHostStateLocked(trimmed, "offline", nowMs);
            PersistStateLocked();
        }

        if (wasActive)
        {
            EmitRemoteStatus(trimmed, "offline", nowMs);
            _events.Emit(DomainProtocol.Events.RemoteClosed, writer =>
            {
                writer.WriteString("remoteSessionId", trimmed);
                writer.WriteString("reason", "disconnected");
            });
        }

        return new JsonObject
        {
            ["hostId"] = trimmed,
            ["connectionStatus"] = "offline",
            ["alreadyDisconnected"] = !wasActive,
        };
    }

    public JsonObject AddProject(string hostId, JsonObject project)
    {
        var trimmedHost = hostId.Trim();
        if (string.IsNullOrEmpty(trimmedHost))
            throw HostRpcException.InvalidParams("hostId is required");

        var projectId = project["projectId"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrEmpty(projectId))
            throw HostRpcException.InvalidParams("project.projectId is required");

        lock (_stateGate)
        {
            if (FindHostLocked(trimmedHost) is null)
                throw RemoteError("remote.error", $"remote-project.host-not-found: {trimmedHost}");

            var entryId = StableUuid($"remote-project-entry:{trimmedHost}:{projectId}");
            var name = project["name"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(name))
                name = projectId;

            var roots = new JsonArray();
            if (project["roots"] is JsonArray rawRoots)
            {
                int pos = 0;
                foreach (var r in rawRoots)
                {
                    if (r is JsonObject ro && ro["rootPath"]?.GetValue<string>() is { Length: > 0 } rp)
                    {
                        roots.Add((JsonNode)new JsonObject
                        {
                            ["rootPath"] = rp,
                            ["position"] = ro["position"]?.GetValue<int>() ?? pos,
                            ["isPrimary"] = ro["isPrimary"]?.GetValue<bool>() ?? (pos == 0),
                        });
                        pos++;
                    }
                }
            }

            bool deleted = project["deleted"]?.GetValue<bool>() ?? false;
            var entry = new JsonObject
            {
                ["id"] = entryId,
                ["hostId"] = trimmedHost,
                ["projectId"] = projectId,
                ["name"] = name,
                ["roots"] = roots,
                ["legacyWorkspace"] = null,
                ["lastSyncedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["deleted"] = deleted,
            };

            var entries = EnsureEntriesArrayLocked();
            int existingIdx = -1;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i] is JsonObject e && string.Equals(e["id"]?.GetValue<string>(), entryId, StringComparison.Ordinal))
                {
                    existingIdx = i;
                    break;
                }
            }

            if (existingIdx >= 0)
                entries[existingIdx] = entry;
            else
                entries.Add((JsonNode)entry);

            PersistStateLocked();
            return (JsonObject)entry.DeepClone();
        }
    }

    public JsonObject RemoveProject(string entryId)
    {
        var trimmed = entryId.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw HostRpcException.InvalidParams("entryId is required");

        lock (_stateGate)
        {
            var entries = EnsureEntriesArrayLocked();
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (entries[i] is JsonObject e && string.Equals(e["id"]?.GetValue<string>(), trimmed, StringComparison.Ordinal))
                    entries.RemoveAt(i);
            }
            PersistStateLocked();
        }

        return new JsonObject { ["removed"] = trimmed };
    }

    public JsonObject SetAutoReconnect(bool enabled)
    {
        lock (_stateGate)
        {
            var prefs = EnsurePrefsLocked();
            prefs["remoteStartupAutoReconnectEnabled"] = enabled;
            PersistStateLocked();
        }

        return new JsonObject { ["autoReconnect"] = enabled };
    }

    public static List<string> ParseSshConfigAliases(string? sshConfigPath = null)
    {
        var path = sshConfigPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
        if (!File.Exists(path))
            return [];

        var aliases = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                    continue;
                if (!line.StartsWith("Host ", StringComparison.OrdinalIgnoreCase)
                    && !line.StartsWith("Host\t", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rest = line[4..].Trim();
                foreach (var token in rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token.Contains('*') || token.Contains('?') || token.StartsWith('!'))
                        continue;
                    aliases.Add(token);
                }
            }
        }
        catch
        {
        }

        var list = aliases.ToList();
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        var snapshot = _tunnels.Values.ToArray();
        _tunnels.Clear();
        foreach (var t in snapshot)
        {
            try { t.Dispose(); } catch { }
        }
        return ValueTask.CompletedTask;
    }

    public static JsonObject ValidateAndSanitizeTarget(JsonObject rawTarget)
    {
        if (rawTarget["password"] is JsonValue pv && pv.TryGetValue<string>(out var pw) && !string.IsNullOrEmpty(pw))
            throw RemoteError("remote.password-unsupported", "SSH password auth is not supported yet; use a key or ssh-agent");

        var alias = ReadOptString(rawTarget, "sshConfigAlias");
        var host = ReadOptString(rawTarget, "host");
        var username = ReadOptString(rawTarget, "username");
        var keyPath = ReadOptString(rawTarget, "privateKeyPath");

        if (string.IsNullOrEmpty(alias) && string.IsNullOrEmpty(host))
            throw RemoteError("remote.invalid-target", "Either target.host or target.sshConfigAlias is required");

        ValidateSafeToken(alias, "sshConfigAlias");
        ValidateSafeToken(host, "host");
        ValidateSafeToken(username, "username");
        ValidateSafeKeyPath(keyPath);

        int? port = null;
        if (rawTarget["port"] is JsonValue portVal && portVal.TryGetValue<long>(out long p))
        {
            if (p < 1 || p > 65535)
                throw RemoteError("remote.invalid-target", $"SSH port out of range: {p}");
            port = (int)p;
        }

        var sanitized = new JsonObject
        {
            ["kind"] = "ssh",
        };
        if (alias is not null) sanitized["sshConfigAlias"] = alias;
        if (host is not null) sanitized["host"] = host;
        if (username is not null) sanitized["username"] = username;
        if (port.HasValue) sanitized["port"] = port.Value;
        if (keyPath is not null) sanitized["privateKeyPath"] = keyPath;
        return sanitized;
    }

    private static void ValidateSafeToken(string? value, string field)
    {
        if (value is null)
            return;
        if (value.StartsWith('-'))
            throw RemoteError("remote.invalid-target", $"SSH {field} cannot start with '-'");
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                throw RemoteError("remote.invalid-target", $"SSH {field} contains illegal characters");
        }
    }

    private static void ValidateSafeKeyPath(string? value)
    {
        if (value is null)
            return;
        if (value.StartsWith('-'))
            throw RemoteError("remote.invalid-target", "SSH privateKeyPath cannot start with '-'");
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
                throw RemoteError("remote.invalid-target", "SSH privateKeyPath contains control characters");
        }
    }

    private sealed record SshSpec(string Destination, int? Port, string? PrivateKeyPath);

    private static SshSpec ParseSpec(JsonObject target)
    {
        var alias = ReadOptString(target, "sshConfigAlias");
        var host = ReadOptString(target, "host");
        var user = ReadOptString(target, "username");
        var key = ReadOptString(target, "privateKeyPath");
        int? port = target["port"] is JsonValue pv && pv.TryGetValue<int>(out int p) ? p : null;

        string dest = !string.IsNullOrEmpty(alias)
            ? alias
            : (!string.IsNullOrEmpty(user) ? $"{user}@{host}" : host!);
        return new SshSpec(dest, port, key);
    }

    private static List<string> BuildSshBaseArgs(SshSpec spec)
    {
        List<string> args =
        [
            "-o", "BatchMode=yes",
            "-o", "StrictHostKeyChecking=accept-new",
            "-o", "ConnectTimeout=15",
            "-o", "ServerAliveInterval=15",
            "-o", "ServerAliveCountMax=3",
        ];
        if (spec.Port.HasValue)
        {
            args.Add("-p");
            args.Add(spec.Port.Value.ToString(CultureInfo.InvariantCulture));
        }
        if (!string.IsNullOrEmpty(spec.PrivateKeyPath))
        {
            args.Add("-i");
            args.Add(spec.PrivateKeyPath);
        }
        return args;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunSshCommandAsync(
        List<string> args,
        int timeoutMs,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ssh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            throw RemoteError("remote.ssh-not-found", $"Failed to start ssh: {ex.Message}");
        }

        if (proc is null)
            throw RemoteError("remote.ssh-not-found", "Failed to start ssh process");

        using (proc)
        {
            try { proc.StandardInput.Close(); } catch { }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);

            // Bounded reads: a hostile/broken remote that floods stdout or stderr must not be able to
            // exhaust host memory before the 30 s timeout fires.
            var outTask = ReadBoundedAsync(proc.StandardOutput, MaxProbeStreamChars, cts.Token);
            var errTask = ReadBoundedAsync(proc.StandardError, MaxProbeStreamChars, cts.Token);
            try
            {
                await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                ProcessTreeGuard.KillProcessTree(proc);
                throw RemoteError("remote.timeout", $"SSH command timed out after {timeoutMs}ms");
            }

            return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
    }

    /// <summary>
    /// Reads a text stream to EOF but keeps at most <paramref name="maxChars"/> characters. The
    /// remainder is still drained (so the child never blocks on a full pipe) and dropped.
    /// </summary>
    internal static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var buf = new char[8192];
        var sb = new StringBuilder(Math.Min(maxChars, 8192));
        while (true)
        {
            int n = await reader.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
            if (n <= 0)
                break;
            int room = maxChars - sb.Length;
            if (room > 0)
                sb.Append(buf, 0, Math.Min(room, n));
        }
        return sb.ToString();
    }

    private static Process StartSshBackground(List<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ssh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        var proc = Process.Start(psi) ?? throw RemoteError("remote.ssh-failed", "Failed to start SSH tunnel");
        try { proc.StandardInput.Close(); } catch { }
        return proc;
    }

    private static int FindFreeLocalPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private void EmitRemoteStatus(string hostId, string state, long updatedAt)
    {
        _events.Emit(DomainProtocol.Events.RemoteStatus, writer =>
        {
            writer.WriteString("profileId", hostId);
            writer.WriteString("sourceServerId", hostId);
            writer.WriteString("state", state);
            writer.WriteNumber("updatedAt", updatedAt);
        });
        _events.EmitTaskIndex();
    }

    private JsonArray BuildHostsArray()
    {
        var result = new JsonArray();
        foreach (var item in EnsureHostsArrayLocked())
        {
            if (item is not JsonObject h)
                continue;
            var clone = (JsonObject)h.DeepClone();
            var id = clone["id"]?.GetValue<string>() ?? "";
            bool online = _tunnels.TryGetValue(id, out var t) && t.IsAlive;
            clone["connectionStatus"] = online ? "online" : "offline";
            clone["lastConnectionStatus"] = online ? "online" : "offline";
            result.Add((JsonNode)clone);
        }
        return result;
    }

    private JsonArray BuildEntriesArray()
    {
        var result = new JsonArray();
        foreach (var item in EnsureEntriesArrayLocked())
        {
            if (item is JsonObject e)
                result.Add(e.DeepClone());
        }
        return result;
    }

    private JsonObject? FindHostLocked(string hostId)
    {
        foreach (var item in EnsureHostsArrayLocked())
        {
            if (item is JsonObject h && string.Equals(h["id"]?.GetValue<string>(), hostId, StringComparison.Ordinal))
                return h;
        }
        return null;
    }

    private void SetHostStateLocked(string hostId, string state, long nowMs)
    {
        var dir = EnsureDirectoryLocked();
        if (dir["states"] is not JsonArray states)
        {
            states = new JsonArray();
            dir["states"] = states;
        }

        foreach (var item in states)
        {
            if (item is JsonObject s && string.Equals(s["sourceServerId"]?.GetValue<string>(), hostId, StringComparison.Ordinal))
            {
                s["state"] = state;
                s["updatedAt"] = nowMs;
                return;
            }
        }

        states.Add((JsonNode)new JsonObject
        {
            ["profileId"] = hostId,
            ["sourceServerId"] = hostId,
            ["state"] = state,
            ["updatedAt"] = nowMs,
        });
    }

    private bool GetAutoReconnectLocked()
    {
        var prefs = EnsurePrefsLocked();
        if (prefs["remoteStartupAutoReconnectEnabled"] is JsonValue v && v.TryGetValue<bool>(out bool b))
            return b;
        return true;
    }

    private JsonObject EnsureDirectoryLocked()
    {
        if (_state["directory"] is not JsonObject dir)
        {
            dir = new JsonObject
            {
                ["generation"] = 0,
                ["profiles"] = new JsonArray(),
                ["servers"] = new JsonArray(),
                ["states"] = new JsonArray(),
                ["history"] = new JsonArray(),
            };
            _state["directory"] = dir;
        }
        return dir;
    }

    private JsonArray EnsureHostsArrayLocked()
    {
        if (_state["projects"] is not JsonObject projects)
        {
            projects = new JsonObject { ["hosts"] = new JsonArray(), ["entries"] = new JsonArray() };
            _state["projects"] = projects;
        }
        if (projects["hosts"] is not JsonArray hosts)
        {
            hosts = new JsonArray();
            projects["hosts"] = hosts;
        }
        return hosts;
    }

    private JsonArray EnsureEntriesArrayLocked()
    {
        if (_state["projects"] is not JsonObject projects)
        {
            projects = new JsonObject { ["hosts"] = new JsonArray(), ["entries"] = new JsonArray() };
            _state["projects"] = projects;
        }
        if (projects["entries"] is not JsonArray entries)
        {
            entries = new JsonArray();
            projects["entries"] = entries;
        }
        return entries;
    }

    private JsonObject EnsurePrefsLocked()
    {
        if (_state["prefs"] is not JsonObject prefs)
        {
            prefs = new JsonObject { ["remoteStartupAutoReconnectEnabled"] = true };
            _state["prefs"] = prefs;
        }
        return prefs;
    }

    private JsonObject LoadState()
    {
        if (File.Exists(StatePath))
        {
            try
            {
                var parsed = JsonNode.Parse(File.ReadAllText(StatePath)) as JsonObject;
                if (parsed is not null)
                {
                    // Force all persisted directory states to "offline" on startup
                    if (parsed["directory"] is JsonObject dir && dir["states"] is JsonArray states)
                    {
                        foreach (var item in states)
                        {
                            if (item is JsonObject s)
                                s["state"] = "offline";
                        }
                    }
                    return parsed;
                }
            }
            catch
            {
            }
        }

        return new JsonObject
        {
            ["directory"] = new JsonObject
            {
                ["generation"] = 0,
                ["profiles"] = new JsonArray(),
                ["servers"] = new JsonArray(),
                ["states"] = new JsonArray(),
                ["history"] = new JsonArray(),
            },
            ["projects"] = new JsonObject
            {
                ["hosts"] = new JsonArray(),
                ["entries"] = new JsonArray(),
            },
            ["prefs"] = new JsonObject
            {
                ["remoteStartupAutoReconnectEnabled"] = true,
            },
        };
    }

    private void PersistStateLocked()
    {
        Directory.CreateDirectory(_paths.ZCodeHome);
        // A unique temp name keeps two host instances (or a crashed write) from sharing/truncating
        // the same scratch file; the rename stays atomic on the same volume.
        var tmp = StatePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            var json = _state.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var fs = new FileStream(tmp, options))
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, StatePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public static string StableUuid(string seed)
    {
        // Deterministic FNV-1a 128-bit UUIDv4-shaped ID matching Rust remote.rs
        ulong h1 = 0xcbf29ce484222325UL;
        ulong h2 = 0x84222325cbf29ce4UL;
        foreach (byte b in Encoding.UTF8.GetBytes(seed))
        {
            h1 ^= b;
            h1 *= 0x100000001b3UL;
            h2 ^= (byte)(b ^ 0x5A);
            h2 *= 0x100000001b3UL;
        }

        Span<byte> bytes = stackalloc byte[16];
        BitConverter.TryWriteBytes(bytes[..8], h1);
        BitConverter.TryWriteBytes(bytes[8..], h2);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

        return $"{bytes[0]:x2}{bytes[1]:x2}{bytes[2]:x2}{bytes[3]:x2}-" +
               $"{bytes[4]:x2}{bytes[5]:x2}-" +
               $"{bytes[6]:x2}{bytes[7]:x2}-" +
               $"{bytes[8]:x2}{bytes[9]:x2}-" +
               $"{bytes[10]:x2}{bytes[11]:x2}{bytes[12]:x2}{bytes[13]:x2}{bytes[14]:x2}{bytes[15]:x2}";
    }

    private static string? ReadOptString(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue v && v.TryGetValue<string>(out var s))
        {
            var t = s.Trim();
            return string.IsNullOrEmpty(t) ? null : t;
        }
        return null;
    }

    private static HostRpcException RemoteError(string domainCode, string message) =>
        new(HostErrorCodes.RemoteError, message, domainCode.StartsWith("remote.", StringComparison.Ordinal) ? domainCode : "remote.error", retryable: false);

    /// <summary>
    /// A long-lived <c>ssh -N -L</c> port-forward. Owns the ssh process, a kill-on-close job object
    /// (Windows) and two drain tasks reading the redirected pipes.
    /// </summary>
    private sealed class ActiveTunnel : IDisposable
    {
        private readonly ProcessTreeGuard? _treeGuard;
        private readonly StringBuilder _stderrTail = new();
        private readonly Lock _tailGate = new();
        private readonly CancellationTokenSource _drainCts = new();
        private int _disposed;

        public ActiveTunnel(string hostId, int localPort, Process process)
        {
            HostId = hostId;
            LocalPort = localPort;
            Process = process;

            // Never leave redirected stdout/stderr unread: ssh diagnostics are chatty and a full pipe
            // would block the tunnel. Both streams are drained continuously; stderr keeps a bounded tail.
            _treeGuard = ProcessTreeGuard.TryAttach(process);
            _ = DrainingLoop(process.StandardOutput, keepTail: false);
            _ = DrainingLoop(process.StandardError, keepTail: true);
        }

        public string HostId { get; }
        public int LocalPort { get; }
        public Process Process { get; }
        public bool IsAlive
        {
            get
            {
                try { return !Process.HasExited; }
                catch { return false; }
            }
        }

        public string StderrTail
        {
            get
            {
                lock (_tailGate) return _stderrTail.ToString();
            }
        }

        private async Task DrainingLoop(StreamReader reader, bool keepTail)
        {
            var buf = new char[4096];
            try
            {
                while (true)
                {
                    int n = await reader.ReadAsync(buf.AsMemory(), _drainCts.Token).ConfigureAwait(false);
                    if (n <= 0)
                        break;
                    if (!keepTail)
                        continue;
                    lock (_tailGate)
                    {
                        _stderrTail.Append(buf, 0, n);
                        if (_stderrTail.Length > MaxTunnelTailChars)
                            _stderrTail.Remove(0, _stderrTail.Length - MaxTunnelTailChars);
                    }
                }
            }
            catch
            {
                // Pipe closed with the tunnel (or the reader disposed); nothing to report.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            ProcessTreeGuard.KillProcessTree(Process);
            _treeGuard?.Dispose();
            try { _drainCts.Cancel(); } catch { }
            try { _drainCts.Dispose(); } catch { }
            try { Process.Dispose(); } catch { }
        }
    }
}
