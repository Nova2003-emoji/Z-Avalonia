using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;

namespace ZCode.Host.Host;

public delegate ValueTask<byte[]> HostRpcHandler(JsonElement? parameters, CancellationToken ct);

/// <summary>
/// Controls which Domain RPC v1 method domains are handled in-process vs. forwarded to
/// <c>zcode-hostd</c> when running under <see cref="HybridHostTransport"/>.
/// Parsed from <c>ZCODE_INPROC_DOMAINS</c> (<c>all</c>, <c>*</c>, <c>none</c>, or comma-separated
/// prefixes such as <c>project,task,setting,system,diagnostics,notification</c>).
/// </summary>
public sealed class InProcessDomainFilter
{
    public static readonly InProcessDomainFilter None = new(all: false, []);
    public static readonly InProcessDomainFilter All = new(all: true, []);

    private readonly bool _all;
    private readonly HashSet<string> _domains;

    private InProcessDomainFilter(bool all, HashSet<string> domains)
    {
        _all = all;
        _domains = domains;
    }

    public bool IsEmpty => !_all && _domains.Count == 0;
    public bool IsAll => _all;

    public static InProcessDomainFilter Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return None;

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "0", StringComparison.Ordinal))
        {
            return None;
        }

        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "pure", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "*", StringComparison.Ordinal))
        {
            return All;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0)
            {
                var dot = part.IndexOf('.');
                set.Add(dot > 0 ? part[..dot] : part);
            }
        }

        return set.Count == 0 ? None : new InProcessDomainFilter(all: false, set);
    }

    public static InProcessDomainFilter FromEnvironment() =>
        Parse(Environment.GetEnvironmentVariable("ZCODE_INPROC_DOMAINS"));

    public bool Allows(string canonicalMethod)
    {
        if (_all) return true;
        if (_domains.Count == 0) return false;
        var dot = canonicalMethod.IndexOf('.');
        var domain = dot > 0 ? canonicalMethod[..dot] : canonicalMethod;
        return _domains.Contains(domain);
    }
}

/// <summary>
/// AOT-safe Domain RPC v1 dispatcher that routes JSON-RPC 2.0 request frames directly to
/// in-process C# handlers without reflection.
/// </summary>
public sealed class InProcessHostDispatcher
{
    public static string HostVersion { get; } = $"{DomainProtocol.ProductVersion}-dotnet";

    private static readonly Dictionary<string, string> MethodAliases = new(StringComparer.Ordinal)
    {
        ["rpc.hello"] = DomainProtocol.Methods.Hello,
        ["rpc.ping"] = DomainProtocol.Methods.Ping,
        ["rpc.shutdown"] = DomainProtocol.Methods.Shutdown,
        ["rpc.metrics"] = DomainProtocol.Methods.Metrics,
        ["task.groups"] = DomainProtocol.Methods.TaskGroupList,
        ["taskGroup.list"] = DomainProtocol.Methods.TaskGroupList,
        ["taskGroup.save"] = DomainProtocol.Methods.TaskGroupSave,
        ["taskGroup.move"] = "task.move",
        ["session.messages"] = DomainProtocol.Methods.SessionRowsRange,
        ["session.stop"] = DomainProtocol.Methods.SessionInterrupt,
        ["session.rename"] = DomainProtocol.Methods.SessionSet,
        ["skills.deleteSkill"] = DomainProtocol.Methods.SkillsDelete,
        ["subagents.createAgent"] = DomainProtocol.Methods.SubagentsSave,
        ["subagents.updateAgent"] = DomainProtocol.Methods.SubagentsSave,
        ["subagents.deleteAgent"] = DomainProtocol.Methods.SubagentsDelete,
    };

    private static readonly string[] Capabilities =
    [
        "domain.rpc.v1",
        "session.frames.v3",
        "session.snapshot.resume",
        "agent.multi_workspace",
        "agent.idle_reap",
        "host.metrics",
        "pty.events",
        "pty.open",
        "git.status",
        "git.worktree",
        "fs.events",
        "fs.read",
        "fs.write",
        "fs.search",
        "fs.watch",
        "setting.get",
        "setting.update",
        "setting.userInstructions",
        "provider.manage",
        "mcp.manage",
        "skills.manage",
        "subagents.manage",
        "task.group.organize",
        "project.data",
        "automation.manage",
        "offpeak.local",
        "notification.task",
        "remote.ssh",
        "remote.tunnel",
        "commands.query",
        "mentions.query",
        "session.contextComposition",
        "session.compact",
        "session.plans",
        "session.backgroundBash",
        "plugins.manage",
        "plugins.marketplace",
        "workspace.hookTrust",
        "workspace.mcpTrust",
        "workflows.manage",
        "workflows.runs",
        "memory.manage",
        "session.goal",
        "session.inputPrediction",
        "workspace.preferences",
        "system.editors",
        "diagnostics.local",
        "agent.status.heartbeat",
        "session.turnMetrics",
        "usage.detail",
        "usage.export",
        "provider.listModels",
        "project.icons",
    ];

    private readonly Dictionary<string, HostRpcHandler> _handlers = new(StringComparer.Ordinal);
    private readonly IHostEventSink _events;
    private readonly InProcessDomainFilter _filter;
    private readonly Stopwatch _uptime = Stopwatch.StartNew();
    private int _shutdownRequested;

    public Func<AgentStatusSnapshot>? AgentStatusProvider { get; set; }

    public InProcessHostDispatcher(IHostEventSink events, InProcessDomainFilter? filter = null)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _filter = filter ?? InProcessDomainFilter.All;
        RegisterBuiltInHostHandlers();
    }

    public bool ShutdownRequested => Volatile.Read(ref _shutdownRequested) != 0;

    public static string ResolveAlias(string method) =>
        MethodAliases.TryGetValue(method, out var canonical) ? canonical : method;

    public void Register(string method, HostRpcHandler handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(handler);
        _handlers[method] = handler;
    }

    public bool CanHandle(string method)
    {
        if (string.IsNullOrWhiteSpace(method))
            return false;

        var canonical = ResolveAlias(method.Trim());
        return _filter.Allows(canonical) && _handlers.ContainsKey(canonical);
    }

    /// <summary>
    /// Fast, allocation-light peek of the JSON-RPC <c>method</c> field for hybrid routing.
    /// </summary>
    public static bool TryPeekMethod(ReadOnlySpan<byte> frame, out string method) =>
        TryPeekMethodAndSessionId(frame, out method, out _);

    public static bool TryPeekMethodAndSessionId(ReadOnlySpan<byte> frame, out string method, out string? sessionId)
    {
        method = string.Empty;
        sessionId = null;
        try
        {
            var reader = new Utf8JsonReader(frame);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    continue;

                bool isMethod = reader.ValueTextEquals("method"u8);
                bool isParams = reader.ValueTextEquals("params"u8);
                if (!reader.Read())
                    return false;

                if (isMethod && reader.TokenType == JsonTokenType.String)
                {
                    method = reader.GetString() ?? string.Empty;
                    continue;
                }

                if (isParams && reader.TokenType == JsonTokenType.StartObject)
                {
                    int depth = reader.CurrentDepth;
                    while (reader.Read())
                    {
                        if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == depth)
                            break;
                        if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != depth + 1)
                            continue;

                        bool isSessionId = reader.ValueTextEquals("sessionId"u8);
                        if (!reader.Read())
                            break;

                        if (isSessionId && reader.TokenType == JsonTokenType.String)
                        {
                            var sid = reader.GetString();
                            if (!string.IsNullOrWhiteSpace(sid))
                                sessionId = sid.Trim();
                        }
                        else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        {
                            reader.Skip();
                        }
                    }
                    continue;
                }

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(method);
    }

    public async ValueTask<byte[]?> DispatchFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame.Length > DomainProtocol.MaxFrameBytes)
        {
            return WriteErrorFrame(
                id: null,
                new RpcError
                {
                    Code = RpcErrorCodes.FrameTooLarge,
                    Message = $"frame exceeds {DomainProtocol.MaxFrameBytes} bytes",
                    Data = new RpcErrorData { Code = DomainErrorCodes.FrameTooLarge },
                });
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(frame);
        }
        catch (JsonException ex)
        {
            return WriteErrorFrame(null, new RpcError { Code = HostErrorCodes.ParseError, Message = $"parse error: {ex.Message}" });
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return WriteErrorFrame(null, new RpcError { Code = HostErrorCodes.InvalidRequest, Message = "request must be a JSON object" });
            }

            bool hasId = root.TryGetProperty("id", out var idElem);
            JsonElement? id = hasId ? idElem : null;

            if (!root.TryGetProperty("method", out var methodElem) || methodElem.ValueKind != JsonValueKind.String)
            {
                return hasId
                    ? WriteErrorFrame(id, new RpcError { Code = HostErrorCodes.InvalidRequest, Message = "method must be a non-empty string" })
                    : null;
            }

            var rawMethod = methodElem.GetString()?.Trim();
            if (string.IsNullOrEmpty(rawMethod))
            {
                return hasId
                    ? WriteErrorFrame(id, new RpcError { Code = HostErrorCodes.InvalidRequest, Message = "method must be a non-empty string" })
                    : null;
            }

            JsonElement? parameters = null;
            if (root.TryGetProperty("params", out var paramsElem) && paramsElem.ValueKind != JsonValueKind.Null)
            {
                if (paramsElem.ValueKind != JsonValueKind.Object)
                {
                    return hasId
                        ? WriteErrorFrame(id, new RpcError { Code = HostErrorCodes.InvalidParams, Message = "params must be a JSON object" })
                        : null;
                }
                parameters = paramsElem;
            }

            var canonical = ResolveAlias(rawMethod);
            if (!_handlers.TryGetValue(canonical, out var handler))
            {
                return hasId
                    ? WriteErrorFrame(id, HostRpcException.MethodNotFound(rawMethod).ToRpcError())
                    : null;
            }

            try
            {
                ct.ThrowIfCancellationRequested();
                var resultJson = await handler(parameters, ct).ConfigureAwait(false);
                if (!hasId)
                    return null;

                var response = WriteResultFrame(id, resultJson);
                if (response.Length > DomainProtocol.MaxFrameBytes)
                {
                    return WriteErrorFrame(id, new RpcError
                    {
                        Code = RpcErrorCodes.FrameTooLarge,
                        Message = $"response exceeds {DomainProtocol.MaxFrameBytes} bytes",
                        Data = new RpcErrorData { Code = DomainErrorCodes.FrameTooLarge },
                    });
                }

                return response;
            }
            catch (HostRpcException ex)
            {
                return hasId ? WriteErrorFrame(id, ex.ToRpcError()) : null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return hasId
                    ? WriteErrorFrame(id, new RpcError { Code = HostErrorCodes.InternalError, Message = ex.Message })
                    : null;
            }
        }
    }

    private void RegisterBuiltInHostHandlers()
    {
        Register(DomainProtocol.Methods.Hello, (_, _) =>
        {
            var bytes = WriteJsonObject(w =>
            {
                w.WriteString("protocol", DomainProtocol.Name);
                w.WriteString("hostd", HostVersion);
                w.WriteNumber("pid", Environment.ProcessId);
                w.WritePropertyName("agent");
                w.WriteStartObject();
                w.WriteString("state", "cold");
                w.WriteNumber("workspaces", 0);
                w.WriteEndObject();
                w.WritePropertyName("limits");
                w.WriteStartObject();
                w.WriteNumber("maxFrameBytes", DomainProtocol.MaxFrameBytes);
                w.WriteNumber("ptyChunkBytes", DomainProtocol.DefaultPtyChunkBytes);
                w.WriteNumber("eventBuffer", DomainProtocol.DefaultEventBuffer);
                w.WriteEndObject();
                w.WritePropertyName("capabilities");
                w.WriteStartArray();
                foreach (var cap in Capabilities)
                    w.WriteStringValue(cap);
                w.WriteEndArray();
                w.WriteString("agentMode", "inproc");
                w.WriteString("epoch", _events.Epoch);
                w.WriteNumber("idleTtlSecs", 300);
            });
            return ValueTask.FromResult(bytes);
        });

        Register(DomainProtocol.Methods.Ping, (p, _) =>
        {
            string? echo = null;
            if (p is { ValueKind: JsonValueKind.Object } obj
                && obj.TryGetProperty("echo", out var echoElem)
                && echoElem.ValueKind == JsonValueKind.String)
            {
                echo = echoElem.GetString();
            }

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var bytes = WriteJsonObject(w =>
            {
                w.WriteBoolean("pong", true);
                if (echo is not null)
                    w.WriteString("echo", echo);
                w.WriteNumber("now", nowMs);
                w.WriteNumber("serverTimeMs", nowMs);
                w.WriteString("epoch", _events.Epoch);
            });
            return ValueTask.FromResult(bytes);
        });

        Register(DomainProtocol.Methods.Shutdown, (_, _) =>
        {
            Interlocked.Exchange(ref _shutdownRequested, 1);
            _events.Emit(DomainProtocol.Events.HostShutdown, w =>
            {
                w.WriteString("reason", "requested");
                w.WriteNumber("deadlineMs", 3000);
            });
            var bytes = WriteJsonObject(w => w.WriteBoolean("ok", true));
            return ValueTask.FromResult(bytes);
        });

        Register(DomainProtocol.Methods.Metrics, (_, _) =>
        {
            using var proc = Process.GetCurrentProcess();
            long rssMb = proc.WorkingSet64 / (1024 * 1024);
            long privateMb = proc.PrivateMemorySize64 / (1024 * 1024);
            int threads = proc.Threads.Count;
            long uptimeMs = _uptime.ElapsedMilliseconds;

            var bytes = WriteJsonObject(w =>
            {
                w.WritePropertyName("hostd");
                w.WriteStartObject();
                w.WriteNumber("pid", Environment.ProcessId);
                w.WriteNumber("rssMb", rssMb);
                w.WriteNumber("privateMb", privateMb);
                w.WriteNumber("threads", threads);
                w.WriteNumber("uptimeMs", uptimeMs);
                w.WriteEndObject();
                w.WritePropertyName("agent");
                WriteAgentStatus(w, AgentStatusProvider?.Invoke());
            });
            return ValueTask.FromResult(bytes);
        });

        Register(DomainProtocol.Methods.AppInfo, (_, _) =>
        {
            var platform = OperatingSystem.IsWindows() ? "windows"
                : OperatingSystem.IsMacOS() ? "macos"
                : OperatingSystem.IsLinux() ? "linux"
                : "unknown";
            var bytes = WriteJsonObject(w =>
            {
                w.WriteString("name", "zcode-host-dotnet");
                w.WriteString("version", HostVersion);
                w.WriteString("platform", platform);
            });
            return ValueTask.FromResult(bytes);
        });
    }

    public static byte[] WriteJsonObject(Action<Utf8JsonWriter> writeProperties)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] WriteResultFrame(JsonElement? id, byte[] rawResultJson)
    {
        var buffer = new ArrayBufferWriter<byte>(rawResultJson.Length + 64);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            WriteId(writer, id);
            writer.WritePropertyName("result");
            writer.WriteRawValue(rawResultJson, skipInputValidation: true);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] WriteErrorFrame(JsonElement? id, RpcError error)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            WriteId(writer, id);
            writer.WritePropertyName("error");
            writer.WriteStartObject();
            writer.WriteNumber("code", error.Code);
            writer.WriteString("message", error.Message);
            if (error.Data is { } data)
            {
                writer.WritePropertyName("data");
                writer.WriteStartObject();
                if (data.Code is not null)
                    writer.WriteString("code", data.Code);
                writer.WriteBoolean("retryable", data.Retryable);
                if (data.RetryAfterMs is { } retryAfterMs)
                    writer.WriteNumber("retryAfterMs", retryAfterMs);
                if (data.Detail is not null)
                    writer.WriteString("detail", data.Detail);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteId(Utf8JsonWriter writer, JsonElement? id)
    {
        writer.WritePropertyName("id");
        if (id is not { } elem || elem.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            writer.WriteNullValue();
        }
        else
        {
            elem.WriteTo(writer);
        }
    }

    private static void WriteAgentStatus(Utf8JsonWriter w, AgentStatusSnapshot? status)
    {
        w.WriteStartObject();
        if (status is null)
        {
            w.WriteString("state", "cold");
            w.WriteNumber("workspaces", 0);
        }
        else
        {
            w.WriteString("state", status.State);
            if (status.Pid.HasValue) w.WriteNumber("pid", status.Pid.Value);
            if (status.RssMb.HasValue) w.WriteNumber("rssMb", status.RssMb.Value);
            w.WriteNumber("workspaces", status.Workspaces.Count);
            if (!string.IsNullOrWhiteSpace(status.LastError))
                w.WriteString("lastError", status.LastError);
        }
        w.WriteEndObject();
    }
}
