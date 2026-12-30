using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ZCode.Host.Host;
using ZCode.Host.Security;
using ZCode.Host.Storage;

namespace ZCode.Host.Agent;

/// <summary>
/// Manages a single Node <c>zcode.cjs</c> / <c>zcode-agent</c> child process speaking
/// v4 NDJSON stdio RPC. Exact port of <c>zcode-core/src/agent.rs</c>.
/// </summary>
public sealed class AgentProcess : IAgentClient
{
    public static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromMilliseconds(1800);
    private const int StderrTailLimit = 16_000;
    private const int StderrTailKeep = 12_000;

    /// <summary>
    /// Hard cap on a single stdout NDJSON frame. The agent stream protocol carries large inline
    /// payloads (diffs, base64 images), so the cap is generous — but a buggy/adversarial agent
    /// emitting an endless line must never be able to allocate host memory without bound.
    /// </summary>
    internal const int MaxStdoutLineChars = 16 * 1024 * 1024;

    /// <summary>Hard cap on a single stderr diagnostic line (the tail buffer itself keeps only 16 KiB).</summary>
    internal const int MaxStderrLineChars = 64 * 1024;

    /// <summary>Bounded outbound queue: back-pressure instead of unbounded memory when the agent stops reading.</summary>
    internal const int WriteChannelCapacity = 4096;

    private readonly Process _process;
    private readonly ProcessTreeGuard? _jobGuard;
    private readonly CredentialStore _credentials;
    private readonly SettingsStore? _settings;
    private readonly SubagentsStore? _subagents;
    private readonly Channel<string> _writeChannel;
    private readonly Lock _readerOrderGate = new();
    private readonly Queue<string> _readerOverflow = new();
    private bool _readerDrainActive;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly TaskCompletionSource<bool> _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _stderrGate = new();
    private readonly StringBuilder _stderrTail = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Task _writeLoopTask;
    private readonly Task _stdoutTask;
    private readonly Task _stderrTask;
    private readonly Task _exitMonitorTask;
    private static readonly TimeSpan LoopDrainTimeout = TimeSpan.FromSeconds(2);

    private long _nextRequestId;
    private double? _lastRssMb;
    private int _exitedNotified;
    private int _disposed;

    private AgentProcess(
        Process process,
        ProcessTreeGuard? jobGuard,
        CredentialStore credentials,
        string workspacePath,
        SettingsStore? settings = null,
        SubagentsStore? subagents = null)
    {
        _process = process;
        _jobGuard = jobGuard;
        _credentials = credentials;
        _settings = settings;
        _subagents = subagents;
        WorkspacePath = workspacePath;

        var msHex = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString("x", CultureInfo.InvariantCulture);
        ClientId = $"tauri-host-{msHex}";
        ConnectionId = $"host-conn-{msHex}";

        _writeChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(WriteChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

        _writeLoopTask = Task.Run(WriteLoopAsync);
        _stdoutTask = Task.Run(ReadStdoutLoopAsync);
        _stderrTask = Task.Run(ReadStderrLoopAsync);
        _exitMonitorTask = Task.Run(MonitorExitLoopAsync);
    }

    public string ClientId { get; }
    public string ConnectionId { get; }
    public string WorkspacePath { get; }
    public int? ProcessId => SafeGetPid();
    public bool IsAlive => !SafeHasExited();
    public JsonNode? ModelSettings { get; private set; }

    public event Action<AgentNotification>? NotificationReceived;
    public event Action<AgentServerRequest>? ServerRequestReceived;
    public event Action<int?, string>? Exited;

    public static async Task<AgentProcess> SpawnAsync(
        ZCodePaths paths,
        CredentialStore credentials,
        string workspacePath,
        DiscoveredAgent? discoveredOverride = null,
        bool skipBootstrapProbe = false,
        CancellationToken ct = default,
        SettingsStore? settings = null,
        SubagentsStore? subagents = null)
    {
        var discovered = discoveredOverride ?? paths.DiscoverAgent()
            ?? throw HostRpcException.AgentUnavailable(
                "zcode agent binary/script not found (set ZCODE_AGENT_ENTRY or install zcode agent)",
                retryAfterMs: 1000);

        var psi = BuildStartInfo(paths, discovered, workspacePath);
        Process process;
        try
        {
            process = Process.Start(psi)
                ?? throw HostRpcException.AgentUnavailable("failed to start zcode agent process", retryAfterMs: 1000);
        }
        catch (HostRpcException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw HostRpcException.AgentUnavailable($"failed to spawn zcode agent: {ex.Message}", retryAfterMs: 1000);
        }

        var guard = ProcessTreeGuard.TryAttach(process);
        var agent = new AgentProcess(process, guard, credentials, workspacePath, settings, subagents);

        try
        {
            await agent.WaitForReadyAndBootstrapAsync(skipBootstrapProbe, ct).ConfigureAwait(false);
            return agent;
        }
        catch
        {
            await agent.ShutdownAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static ProcessStartInfo BuildStartInfo(ZCodePaths paths, DiscoveredAgent discovered, string workspacePath)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Directory.Exists(workspacePath) ? workspacePath : paths.HomeDir,
        };

        if (discovered.Kind == AgentEntryKind.NodeBundle)
        {
            psi.FileName = !string.IsNullOrWhiteSpace(discovered.NodeExecutable)
                ? discovered.NodeExecutable
                : (OperatingSystem.IsWindows() ? "node.exe" : "node");
            psi.ArgumentList.Add(discovered.EntryPath);
            psi.ArgumentList.Add("app-server");
            psi.ArgumentList.Add("--stdio");
            psi.ArgumentList.Add("--surface");
            psi.ArgumentList.Add("desktop");
        }
        else
        {
            psi.FileName = discovered.EntryPath;
            psi.ArgumentList.Add("app-server");
            psi.ArgumentList.Add("--stdio");
        }

        psi.Environment["ZCODE_PERSONAL_PROVIDER_CONFIG_FILE"] = paths.ProviderConfigPath;
        psi.Environment["ZCODE_HOME"] = paths.ZCodeHome;
        psi.Environment["ZCODE_DATA_BASE_DIR"] = paths.HomeDir;
        psi.Environment["HOME"] = paths.HomeDir;
        psi.Environment["USERPROFILE"] = paths.HomeDir;

        if (!string.IsNullOrWhiteSpace(discovered.BuiltinProviderConfigPath))
        {
            psi.Environment["ZCODE_BUILTIN_PROVIDER_CONFIG_FILE"] = discovered.BuiltinProviderConfigPath;
        }

        var nodeFileName = Path.GetFileName(psi.FileName);
        if (discovered.ElectronAsNode || string.Equals(nodeFileName, "zcode.exe", StringComparison.OrdinalIgnoreCase))
        {
            psi.Environment["ELECTRON_RUN_AS_NODE"] = "1";
        }

        return psi;
    }

    private async Task WaitForReadyAndBootstrapAsync(bool skipBootstrapProbe, CancellationToken ct)
    {
        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startupCts.CancelAfter(StartupTimeout);

        try
        {
            await _readyTcs.Task.WaitAsync(startupCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw HostRpcException.AgentUnavailable(
                $"zcode agent did not become ready within {StartupTimeout.TotalSeconds:0}s. {FormatStderrTail(8)}",
                retryAfterMs: 1000);
        }

        if (SafeHasExited())
        {
            throw HostRpcException.AgentUnavailable(
                $"zcode agent exited during startup (code {SafeExitCode()?.ToString(CultureInfo.InvariantCulture) ?? "?"}). {FormatStderrTail(8)}",
                retryAfterMs: 1000);
        }

        // Best-effort runtime/capabilities
        try
        {
            await RequestAsync("runtime/capabilities", new JsonObject(), TimeSpan.FromSeconds(30), ct)
                .ConfigureAwait(false);
        }
        catch
        {
            // Rust agent.rs logs and ignores capabilities probe failure.
        }

        if (skipBootstrapProbe)
            return;

        // Model bootstrap probe: create ephemeral deferred session, capture settings.model, close it.
        var bootSessionId = $"sess_hostboot_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        try
        {
            var createParams = new JsonObject
            {
                ["workspace"] = CasCommandRunner.WorkspaceShape(WorkspacePath),
                ["persistence"] = "deferred",
                ["titleGenerationEnabled"] = false,
                ["sessionId"] = bootSessionId,
            };
            var res = await RequestAsync("session/create", createParams, TimeSpan.FromSeconds(60), ct)
                .ConfigureAwait(false);
            var modelNode = res?["settings"]?["model"];
            if (modelNode is not null)
            {
                ModelSettings = modelNode.DeepClone();
            }
        }
        catch
        {
            // Non-fatal; model_view will fall back to provider_config.json.
        }
        finally
        {
            try
            {
                await RequestAsync("session/close", new JsonObject { ["sessionId"] = bootSessionId }, TimeSpan.FromSeconds(20), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Ignore cleanup failure.
            }
        }
    }

    public async Task<JsonNode?> RequestAsync(
        string method,
        JsonObject? parameters,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || SafeHasExited())
            throw HostRpcException.AgentUnavailable("agent process is not running");

        long id = Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var frame = new JsonObject
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters?.DeepClone() ?? new JsonObject(),
        };

        var effectiveTimeout = timeout ?? DefaultRequestTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        timeoutCts.CancelAfter(effectiveTimeout);

        try
        {
            // Bounded channel: when the agent stops draining stdin, wait (up to the request timeout)
            // instead of growing host memory without bound. A closed channel surfaces as a failure
            // only if the frame was definitely NOT queued; if it was queued we must honour the reply.
            var queued = await EnqueueAsync(frame.ToJsonString(), timeoutCts.Token).ConfigureAwait(false);
            if (!queued && !tcs.Task.IsCompleted)
            {
                _pending.TryRemove(id, out _);
                throw HostRpcException.AgentUnavailable("agent stdin channel is closed");
            }

            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _pending.TryRemove(id, out _);
            throw HostRpcException.AgentUnavailable($"agent request '{method}' timed out after {effectiveTimeout.TotalSeconds:0}s");
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    public Task<JsonNode?> SendCommandAsync(
        JsonObject envelope,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var copy = (JsonObject)envelope.DeepClone();
        copy["clientId"] ??= ClientId;
        copy["connectionId"] ??= ConnectionId;
        copy["inputOrigin"] ??= "desktop";
        copy["workspace"] ??= CasCommandRunner.WorkspaceShape(WorkspacePath);
        return RequestAsync("v4/command", copy, timeout, ct);
    }

    public Task<JsonNode?> SubscribeAsync(
        string topic,
        JsonObject? extra = null,
        CancellationToken ct = default)
    {
        var parameters = extra is not null ? (JsonObject)extra.DeepClone() : new JsonObject();
        parameters["topic"] = topic;
        parameters["connectionId"] = ConnectionId;
        parameters["clientMode"] = "desktop-continuous";
        parameters["workspace"] ??= CasCommandRunner.WorkspaceShape(WorkspacePath);
        if (parameters["base"] is null && parameters["historyFirst"] is null)
        {
            parameters["historyFirst"] = true;
        }
        return RequestAsync("v4/conversation/subscribe", parameters, DefaultRequestTimeout, ct);
    }

    public async Task UnsubscribeAsync(string topic, string subscriptionId, CancellationToken ct = default)
    {
        var parameters = new JsonObject
        {
            ["topic"] = topic,
            ["subscriptionId"] = subscriptionId,
            ["connectionId"] = ConnectionId,
        };
        try
        {
            await RequestAsync("v4/conversation/unsubscribe", parameters, TimeSpan.FromSeconds(15), ct)
                .ConfigureAwait(false);
        }
        catch
        {
            // Unsubscribe errors are logged/ignored per Rust agent.rs.
        }
    }

    public double? SampleRssMb()
    {
        var pid = SafeGetPid();
        if (pid is null || SafeHasExited())
            return _lastRssMb;

        var sample = ProcessTreeGuard.SampleProcess(pid.Value);
        if (sample.RssMb.HasValue)
            _lastRssMb = sample.RssMb.Value;
        return _lastRssMb;
    }

    public async Task ShutdownAsync(TimeSpan grace, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _writeChannel.Writer.TryComplete();

        if (!SafeHasExited() && grace > TimeSpan.Zero)
        {
            // Wait on the process handle instead of polling: the exit signal wakes us immediately.
            using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            graceCts.CancelAfter(grace);
            try
            {
                await _process.WaitForExitAsync(graceCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Grace expired (or the caller cancelled): fall through to the forced kill.
            }
            catch (InvalidOperationException)
            {
                // Process handle already gone.
            }
        }

        ProcessTreeGuard.KillProcessTree(_process);
        try
        {
            using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Ignore timeout on force exit.
        }

        _lifetimeCts.Cancel();
        FailAllPending("agent shut down");
        _readyTcs.TrySetResult(false);

        // Let every background loop observe the cancellation and finish BEFORE the Process and the
        // lifetime CTS are disposed, otherwise a loop can touch a disposed handle (ObjectDisposed)
        // or hit a disposed token source. Bounded so a wedged pipe can never hang shutdown.
        await DrainLoopsAsync().ConfigureAwait(false);

        _jobGuard?.Dispose();
        try { _process.Dispose(); } catch { }
        _lifetimeCts.Dispose();
    }

    private async Task DrainLoopsAsync()
    {
        var loops = Task.WhenAll(_writeLoopTask, _stdoutTask, _stderrTask, _exitMonitorTask);
        if (loops.IsCompleted) return;

        try
        {
            await loops.WaitAsync(LoopDrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A loop is still blocked on a pipe; the forced kill above already unblocked the OS side.
        }
        catch
        {
            // Loop exceptions were already handled locally; drain is best effort.
        }
    }

    public ValueTask DisposeAsync() => new(ShutdownAsync(DefaultGrace, CancellationToken.None));

    private async Task WriteLoopAsync()
    {
        try
        {
            var reader = _writeChannel.Reader;
            var ct = _lifetimeCts.Token;
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                // Drain everything already queued, then flush once per batch: a burst of requests
                // (subscribe + commands + server replies) costs one pipe flush instead of N.
                while (reader.TryRead(out var line))
                {
                    await _process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
                }

                await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled drain (view model / host shutdown).
        }
        catch
        {
            // Pipe closed or cancelled.
        }
        finally
        {
            try { _process.StandardInput.Close(); } catch { }
        }
    }

    private async Task ReadStdoutLoopAsync()
    {
        try
        {
            var lineReader = new BoundedLineReader(_process.StandardOutput, MaxStdoutLineChars);
            while (!_lifetimeCts.IsCancellationRequested)
            {
                var line = await lineReader.ReadLineAsync(_lifetimeCts.Token).ConfigureAwait(false);
                if (line is null)
                    break;
                if (line.Length == 0 || string.IsNullOrWhiteSpace(line))
                    continue;

                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(line);
                }
                catch
                {
                    continue;
                }

                if (node is not JsonObject obj)
                    continue;

                HandleIncomingMessage(obj);
            }
        }
        catch
        {
            // Stream closed or cancelled.
        }
        finally
        {
            _readyTcs.TrySetResult(true);
            FailAllPending("agent stdout closed");
        }
    }

    private void HandleIncomingMessage(JsonObject obj)
    {
        var hasId = obj.TryGetPropertyValue("id", out var idNode) && idNode is not null;
        var method = obj["method"]?.GetValue<string>();

        if (hasId && method is null)
        {
            // Response to our request
            if (CasCommandRunner.TryGetInt64(idNode, out var id) && _pending.TryRemove(id, out var tcs))
            {
                if (obj.TryGetPropertyValue("error", out var errNode) && errNode is not null)
                {
                    var errMsg = errNode["message"]?.GetValue<string>() ?? errNode.ToJsonString();
                    int? errCode = CasCommandRunner.TryGetInt64(errNode["code"], out var c) ? (int)c : null;
                    if (errCode == HostErrorCodes.MethodNotFound)
                    {
                        tcs.TrySetException(new HostRpcException(HostErrorCodes.MethodNotFound, errMsg));
                    }
                    else
                    {
                        tcs.TrySetException(HostRpcException.AgentError(errMsg));
                    }
                }
                else
                {
                    tcs.TrySetResult(obj["result"]);
                }
            }
            return;
        }

        if (hasId && method is not null)
        {
            // Bidirectional server->host request
            var reqParams = obj["params"];
            try
            {
                ServerRequestReceived?.Invoke(new AgentServerRequest(idNode?.DeepClone(), method, reqParams?.DeepClone()));
            }
            catch
            {
                // Listener exceptions must not break stdio loop.
            }

            HandleServerRequest(idNode!, method, reqParams);
            return;
        }

        if (method is not null)
        {
            var notifParams = obj["params"];
            if (string.Equals(method, "startup/storageState", StringComparison.Ordinal))
            {
                var phase = notifParams?["phase"]?.GetValue<string>();
                if (string.Equals(phase, "ready", StringComparison.Ordinal))
                {
                    _readyTcs.TrySetResult(true);
                }
            }

            try
            {
                NotificationReceived?.Invoke(new AgentNotification(method, notifParams));
            }
            catch
            {
                // Listener exceptions must not break stdio loop.
            }
        }
    }

    private void HandleServerRequest(JsonNode idNode, string method, JsonNode? reqParams)
    {
        switch (method)
        {
            case "interaction/requestPermission":
            case "interaction/requestUserInput":
                // Intentionally left unanswered on the legacy RPC channel; resolved via v4 resolveInteraction command.
                return;

            case "session/requestRuntimePreferences":
                SendServerReply(idNode, BuildRuntimePreferences(_settings));
                return;

            case "subagents/readRuntimeConfig":
                SendServerReply(idNode, BuildSubagentRuntimeConfig(_subagents, reqParams, WorkspacePath));
                return;

            case "interaction/browserList":
                SendServerReply(idNode, new JsonObject { ["browsers"] = new JsonArray() });
                return;

            case "interaction/browserExecute":
                SendServerReply(idNode, BuildBrowserUnavailableReply(reqParams));
                return;

            case "interaction/requestOfficialMcpAuthHeaders":
                // Official Server MCP requires paired ZCode JWT + MaaS JWT entitlement headers
                // bound to a verified ZCode API origin; keep safe anonymous downgrade when absent.
                SendServerReply(idNode, new JsonObject
                {
                    ["ok"] = false,
                    ["reason"] = "official_auth_unavailable",
                });
                return;

            case "interaction/requestCredentialCipher":
                HandleCredentialCipherRequest(idNode, reqParams);
                return;

            case "interaction/requestProviderRuntimeHeaders":
                SendServerError(idNode, HostErrorCodes.InvalidParams, "Provider runtime headers are unavailable");
                return;

            case "session/readReplyLanguage":
                SendServerReply(idNode, new JsonObject
                {
                    ["language"] = ReadReplyLanguage(_settings),
                });
                return;

            default:
                SendServerError(idNode, HostErrorCodes.MethodNotFound, $"host has no handler for {method}");
                return;
        }
    }

    private void HandleCredentialCipherRequest(JsonNode idNode, JsonNode? reqParams)
    {
        var op = reqParams?["operation"]?.GetValue<string>();
        var value = reqParams?["value"]?.GetValue<string>();
        if (op is not ("encrypt" or "decrypt") || value is null)
        {
            SendServerError(idNode, HostErrorCodes.InvalidParams, "Invalid credential cipher request");
            return;
        }

        try
        {
            var resultValue = op == "encrypt"
                ? _credentials.Encrypt(value)
                : _credentials.Decrypt(value);
            SendServerReply(idNode, new JsonObject
            {
                ["ok"] = true,
                ["value"] = resultValue,
            });
        }
        catch (CredentialStoreException ex)
        {
            SendServerReply(idNode, new JsonObject
            {
                ["ok"] = false,
                ["error"] = new JsonObject
                {
                    ["code"] = ex.ErrorCode,
                    ["message"] = ex.Message,
                },
            });
        }
        catch (Exception ex)
        {
            SendServerReply(idNode, new JsonObject
            {
                ["ok"] = false,
                ["error"] = new JsonObject
                {
                    ["code"] = "CREDENTIAL_STORE_INVALID",
                    ["message"] = ex.Message,
                },
            });
        }
    }

    /// <summary>
    /// Writes one frame into the bounded outbound queue. Returns <c>true</c> when the frame was
    /// accepted (or may still be delivered), <c>false</c> when the channel is already closed.
    /// </summary>
    private async ValueTask<bool> EnqueueAsync(string frame, CancellationToken ct = default)
    {
        try
        {
            await _writeChannel.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            // The frame was never queued; the request loop reports the timeout.
            return false;
        }
        catch (ChannelClosedException)
        {
            // Shutdown raced the write. If the request already settled, the reply won the race.
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    internal static JsonObject BuildSubagentRuntimeConfig(
        SubagentsStore? subagents,
        JsonNode? reqParams,
        string fallbackWorkspacePath)
    {
        if (subagents is null)
            return new JsonObject { ["kind"] = "built-in-fallback" };

        var reqWorkspace = TryGetNonEmptyString(reqParams?["workspace"]?["workspacePath"], out var wsPath)
            ? wsPath
            : fallbackWorkspacePath;
        return subagents.ReadRuntimeConfig(reqWorkspace);
    }

    internal static JsonObject BuildBrowserUnavailableReply(JsonNode? reqParams)
    {
        var reply = new JsonObject
        {
            ["ok"] = false,
            ["error"] = new JsonObject
            {
                ["code"] = "backend_unavailable",
                ["message"] = "browser control not available",
            },
            ["elapsedMs"] = 0,
        };

        var cmdMethod = reqParams?["command"]?["method"]?.GetValue<string>();
        if (string.Equals(cmdMethod, "openScope", StringComparison.Ordinal) &&
            TryGetNonEmptyString(reqParams?["controlScopeId"], out var scopeId))
        {
            reply["scope"] = new JsonObject
            {
                ["id"] = scopeId,
                ["state"] = "rejected",
            };
        }

        return reply;
    }

    internal static JsonObject BuildRuntimePreferences(SettingsStore? settings)
    {
        JsonObject? root = null;
        try
        {
            root = settings?.ReadSettings();
        }
        catch
        {
            // Fall back to safe defaults if settings.json is momentarily unreadable.
        }

        var askUserAuto = ReadBoolSetting(root, "askUserQuestionAutoResolutionEnabled", defaultValue: true);
        var nativeSearch = ReadBoolSetting(root, "nativeSearchEnhancementsEnabled", defaultValue: true);
        var memoryEnabled = ReadBoolSetting(root, "memoryEnabled", nestedSection: "memory", nestedKey: "enabled", defaultValue: false);
        var subagentRuntime = ReadBoolSetting(root, "subagentRuntimeConfigEnabled", nestedSection: "subagents", nestedKey: "enabled", defaultValue: true);
        var appControl = ReadBoolSetting(root, "appControlEnabled", defaultValue: false);

        return new JsonObject
        {
            ["askUserQuestionAutoResolutionEnabled"] = askUserAuto,
            ["nativeSearchEnhancementsEnabled"] = nativeSearch,
            ["memoryEnabled"] = memoryEnabled,
            ["subagentRuntimeConfigEnabled"] = subagentRuntime,
            ["appControlEnabled"] = appControl,
        };
    }

    internal static string ReadReplyLanguage(SettingsStore? settings)
    {
        try
        {
            var root = settings?.ReadSettings();
            if (root is not null)
            {
                if (TryGetNonEmptyString(root["replyLanguage"], out var replyLang))
                    return replyLang;
                if (TryGetNonEmptyString(root["language"], out var lang))
                    return lang;
            }
        }
        catch
        {
            // Keep default reply language when settings cannot be read.
        }

        return "zh-CN";
    }

    private static bool ReadBoolSetting(
        JsonObject? root,
        string topKey,
        string? nestedSection = null,
        string? nestedKey = null,
        bool defaultValue = false)
    {
        if (root is null) return defaultValue;
        if (root[topKey] is JsonValue v && v.TryGetValue<bool>(out var topBool))
            return topBool;
        if (nestedSection is not null && nestedKey is not null
            && root[nestedSection] is JsonObject section
            && section[nestedKey] is JsonValue nv
            && nv.TryGetValue<bool>(out var nestedBool))
        {
            return nestedBool;
        }
        return defaultValue;
    }

    private static bool TryGetNonEmptyString(JsonNode? node, out string value)
    {
        if (node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
        {
            value = s.Trim();
            return true;
        }
        value = string.Empty;
        return false;
    }

    /// <summary>
    /// Fire-and-forget reply from the stdout reader thread: never blocks the read loop while
    /// strictly preserving FIFO order even when the bounded write channel experiences backpressure.
    /// </summary>
    private void EnqueueFromReader(string frame)
    {
        var shouldStartDrain = false;
        lock (_readerOrderGate)
        {
            if (!_readerDrainActive && _readerOverflow.Count == 0 && _writeChannel.Writer.TryWrite(frame))
                return;

            if (_readerOverflow.Count >= WriteChannelCapacity)
                return;

            _readerOverflow.Enqueue(frame);
            if (!_readerDrainActive)
            {
                _readerDrainActive = true;
                shouldStartDrain = true;
            }
        }

        if (shouldStartDrain)
        {
            _ = Task.Run(DrainReaderOverflowAsync);
        }
    }

    private async Task DrainReaderOverflowAsync()
    {
        CancellationToken ct;
        try
        {
            ct = _lifetimeCts.Token;
        }
        catch (ObjectDisposedException)
        {
            lock (_readerOrderGate)
            {
                _readerOverflow.Clear();
                _readerDrainActive = false;
            }
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            string next;
            lock (_readerOrderGate)
            {
                if (_readerOverflow.Count == 0)
                {
                    _readerDrainActive = false;
                    return;
                }
                next = _readerOverflow.Dequeue();
            }

            if (!await EnqueueAsync(next, ct).ConfigureAwait(false))
            {
                lock (_readerOrderGate)
                {
                    _readerOverflow.Clear();
                    _readerDrainActive = false;
                }
                return;
            }
        }

        lock (_readerOrderGate)
        {
            _readerOverflow.Clear();
            _readerDrainActive = false;
        }
    }

    private void SendServerReply(JsonNode idNode, JsonNode result)
    {
        var frame = new JsonObject
        {
            ["id"] = idNode.DeepClone(),
            ["result"] = result,
        };
        EnqueueFromReader(frame.ToJsonString());
    }

    private void SendServerError(JsonNode idNode, int code, string message)
    {
        var frame = new JsonObject
        {
            ["id"] = idNode.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };
        EnqueueFromReader(frame.ToJsonString());
    }

    private async Task ReadStderrLoopAsync()
    {
        try
        {
            var lineReader = new BoundedLineReader(_process.StandardError, MaxStderrLineChars);
            while (!_lifetimeCts.IsCancellationRequested)
            {
                var line = await lineReader.ReadLineAsync(_lifetimeCts.Token).ConfigureAwait(false);
                if (line is null)
                    break;
                if (line.Length == 0)
                    continue;

                lock (_stderrGate)
                {
                    _stderrTail.AppendLine(line);
                    if (_stderrTail.Length > StderrTailLimit)
                    {
                        _stderrTail.Remove(0, _stderrTail.Length - StderrTailKeep);
                    }
                }
            }
        }
        catch
        {
            // Stream closed or cancelled.
        }
    }

    /// <summary>
    /// Stateful <c>\n</c>-delimited line reader with a hard character cap and a persistent residual
    /// buffer across calls so multi-line pipe reads never lose trailing frames. Oversized lines are
    /// drained straight through the pipe and skipped transparently; <c>null</c> strictly means EOF.
    /// </summary>
    internal sealed class BoundedLineReader(StreamReader reader, int maxChars)
    {
        private readonly char[] _buf = new char[4096];
        private int _pos;
        private int _len;

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            var sb = new StringBuilder(Math.Min(maxChars, 1024));

            while (true)
            {
                sb.Clear();
                var overflow = false;
                var sawAny = false;

                while (true)
                {
                    if (_pos >= _len)
                    {
                        _pos = 0;
                        _len = await reader.ReadAsync(_buf.AsMemory(), ct).ConfigureAwait(false);
                        if (_len <= 0)
                        {
                            if (!sawAny) return null;
                            if (overflow) return null;
                            if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                            return sb.ToString();
                        }
                    }

                    sawAny = true;
                    var newline = Array.IndexOf(_buf, '\n', _pos, _len - _pos);
                    var count = newline >= 0 ? (newline - _pos) : (_len - _pos);

                    if (!overflow)
                    {
                        if (sb.Length + count <= maxChars)
                        {
                            sb.Append(_buf, _pos, count);
                        }
                        else
                        {
                            overflow = true;
                            sb.Clear();
                        }
                    }

                    _pos = newline >= 0 ? newline + 1 : _len;
                    if (newline >= 0) break;
                }

                // Oversized line was completely drained up to its '\n': skip it and read the next line.
                if (overflow) continue;

                if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                return sb.ToString();
            }
        }
    }

    private async Task MonitorExitLoopAsync()
    {
        try
        {
            if (SafeHasExited())
            {
                EmitExitedOnce();
                return;
            }

            // Event-driven: the OS signals the process handle on exit, so there is no 750ms polling
            // latency and zero idle CPU wakeups while a long turn streams.
            await _process.WaitForExitAsync(_lifetimeCts.Token).ConfigureAwait(false);
            EmitExitedOnce();
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
        catch (ObjectDisposedException)
        {
            // Lifetime token / process handle disposed concurrently with shutdown.
        }
        catch (InvalidOperationException)
        {
            // Process handle already released (disposed): nothing left to monitor.
        }
    }

    private void EmitExitedOnce()
    {
        if (Interlocked.Exchange(ref _exitedNotified, 1) != 0)
            return;

        int? code = SafeExitCode();
        var statusText = code.HasValue ? $"exit code {code.Value}" : "exited";
        var paramsObj = new JsonObject
        {
            ["status"] = statusText,
        };
        if (code.HasValue)
            paramsObj["code"] = code.Value;

        try { NotificationReceived?.Invoke(new AgentNotification("agent/exited", paramsObj)); } catch { }
        try { Exited?.Invoke(code, statusText); } catch { }
    }

    private string FormatStderrTail(int maxLines)
    {
        string snapshot;
        lock (_stderrGate)
        {
            snapshot = _stderrTail.ToString();
        }
        if (string.IsNullOrWhiteSpace(snapshot))
            return string.Empty;

        var lines = snapshot.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tail = lines.Length > maxLines ? lines[^maxLines..] : lines;
        return "stderr: " + string.Join(" | ", tail);
    }

    private void FailAllPending(string reason)
    {
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetException(HostRpcException.AgentUnavailable(reason));
            }
        }
    }

    private int? SafeGetPid()
    {
        try { return _process.Id; } catch { return null; }
    }

    private bool SafeHasExited()
    {
        try { return _process.HasExited; } catch { return true; }
    }

    private int? SafeExitCode()
    {
        try { return _process.HasExited ? _process.ExitCode : null; } catch { return null; }
    }
}

/// <summary>
/// Default <see cref="IAgentFactory"/> spawning real <see cref="AgentProcess"/> instances.
/// </summary>
public sealed class ProcessAgentFactory : IAgentFactory
{
    private readonly ZCodePaths _paths;
    private readonly CredentialStore _credentials;
    private readonly SettingsStore? _settings;
    private readonly SubagentsStore? _subagents;

    public ProcessAgentFactory(
        ZCodePaths paths,
        CredentialStore credentials,
        SettingsStore? settings = null,
        SubagentsStore? subagents = null)
    {
        _paths = paths;
        _credentials = credentials;
        _settings = settings;
        _subagents = subagents;
    }

    public async Task<IAgentClient> SpawnAsync(string workspacePath, CancellationToken ct = default) =>
        await AgentProcess.SpawnAsync(_paths, _credentials, workspacePath, ct: ct, settings: _settings, subagents: _subagents).ConfigureAwait(false);
}
