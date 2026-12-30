using System.Diagnostics;
using System.Text.Json;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;

namespace ZCode.Host.Agent;

public enum AgentPoolMode
{
    Shared,
    PerWorkspace,
}

public sealed record AgentSupervisorOptions
{
    public AgentPoolMode Mode { get; init; } = AgentPoolMode.Shared;
    public TimeSpan IdleTtl { get; init; } = TimeSpan.FromSeconds(600);
    public TimeSpan MinAge { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan BusyHold { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan Grace { get; init; } = TimeSpan.FromMilliseconds(1800);
    public TimeSpan ReaperInterval { get; init; } = TimeSpan.FromSeconds(15);
    public bool EnableReaper { get; init; } = true;

    public static AgentSupervisorOptions FromEnvironment()
    {
        var modeEnv = Environment.GetEnvironmentVariable("ZCODE_AGENT_MODE")?.Trim().ToLowerInvariant();
        var mode = modeEnv is "per-workspace" or "per_workspace"
            ? AgentPoolMode.PerWorkspace
            : AgentPoolMode.Shared;

        var idleSecs = 600;
        var idleEnv = Environment.GetEnvironmentVariable("ZCODE_IDLE_TTL_SECS")?.Trim();
        if (int.TryParse(idleEnv, out var parsedIdle) && parsedIdle >= 0)
            idleSecs = parsedIdle;

        var idleTtl = TimeSpan.FromSeconds(idleSecs);
        var minAge = idleTtl < TimeSpan.FromSeconds(30) ? idleTtl : TimeSpan.FromSeconds(30);
        var reaperInterval = idleSecs > 0 && idleSecs < 15
            ? TimeSpan.FromSeconds(Math.Clamp(idleSecs / 2, 1, 5))
            : TimeSpan.FromSeconds(15);

        return new AgentSupervisorOptions
        {
            Mode = mode,
            IdleTtl = idleTtl,
            MinAge = minAge,
            ReaperInterval = reaperInterval,
            EnableReaper = idleSecs > 0,
        };
    }
}

public sealed record AgentStatusSnapshot(
    string State,
    int? Pid,
    double? RssMb,
    IReadOnlyList<string> Workspaces,
    string? LastError);

/// <summary>
/// Supervises lazily spawned Node agent processes across workspaces with idle reaping,
/// busy/interaction hold protection, LRU eviction in PerWorkspace mode, and status reporting.
/// Exact port of <c>zcode-hostd/src/supervisor.rs</c>.
/// </summary>
public sealed class AgentSupervisor : IAsyncDisposable
{
    private sealed class AgentSlot
    {
        public required string Key { get; init; }
        public required IAgentClient Agent { get; init; }
        public required DateTimeOffset StartedAt { get; init; }
        public DateTimeOffset LastUsedAt { get; set; }
        public HashSet<string> Workspaces { get; } = new(StringComparer.Ordinal);
    }

    private readonly IAgentFactory _factory;
    private readonly IHostEventSink _events;
    private readonly AgentSupervisorOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly Lock _stateGate = new();
    private readonly Dictionary<string, AgentSlot> _slots = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _reaperCts = new();
    private readonly Task? _reaperTask;

    private DateTimeOffset _busyUntil = DateTimeOffset.MinValue;
    private int _pendingInteractions;
    private string? _lastError;
    private int _spawnFailures;
    private int _disposed;

    public AgentSupervisor(
        IAgentFactory factory,
        IHostEventSink events,
        AgentSupervisorOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _options = options ?? AgentSupervisorOptions.FromEnvironment();
        _timeProvider = timeProvider ?? TimeProvider.System;

        if (_options.EnableReaper && _options.IdleTtl > TimeSpan.Zero)
        {
            _reaperTask = Task.Run(ReaperLoopAsync);
        }
    }

    /// <summary>
    /// Invoked right after a fresh agent starts (before returning to caller) so the V4 protocol
    /// translator can attach its event pump and resubscribe topics.
    /// </summary>
    public Func<IAgentClient, CancellationToken, Task>? OnAgentStartedAsync { get; set; }

    public int SpawnFailures => Volatile.Read(ref _spawnFailures);

    public IAgentClient? Current(string? workspacePath = null)
    {
        var key = SlotKey(workspacePath ?? string.Empty);
        lock (_stateGate)
        {
            if (_slots.TryGetValue(key, out var slot) && slot.Agent.IsAlive)
                return slot.Agent;
            if (_options.Mode == AgentPoolMode.PerWorkspace && !string.IsNullOrWhiteSpace(workspacePath))
                return null;
            foreach (var s in _slots.Values)
            {
                if (s.Agent.IsAlive)
                    return s.Agent;
            }
            return null;
        }
    }

    public IReadOnlyList<IAgentClient> AllAlive()
    {
        lock (_stateGate)
        {
            var alive = new List<IAgentClient>(_slots.Count);
            foreach (var slot in _slots.Values)
            {
                if (slot.Agent.IsAlive)
                    alive.Add(slot.Agent);
            }
            return alive;
        }
    }

    /// <summary>
    /// Best-effort <c>provider/refreshRegistry</c> fan-out to every alive agent process so changes
    /// written to <c>provider_config.json</c> take effect immediately without restarting the agent.
    /// </summary>
    public async Task RefreshProviderRegistriesAsync(
        string reason,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var alive = AllAlive();
        if (alive.Count == 0) return;

        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(10);
        foreach (var agent in alive)
        {
            try
            {
                await agent.RequestAsync(
                    "provider/refreshRegistry",
                    new System.Text.Json.Nodes.JsonObject { ["reason"] = reason },
                    effectiveTimeout,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Best-effort: an older or exiting agent must not block config persistence.
            }
        }
    }

    public async Task<IAgentClient> EnsureAsync(string workspacePath, CancellationToken ct = default)
    {
        var now = _timeProvider.GetUtcNow();
        var key = SlotKey(workspacePath);

        lock (_stateGate)
        {
            if (_slots.TryGetValue(key, out var existing) && existing.Agent.IsAlive)
            {
                existing.LastUsedAt = now;
                if (!string.IsNullOrWhiteSpace(workspacePath))
                    existing.Workspaces.Add(workspacePath);
                return existing.Agent;
            }
        }

        await _startLock.WaitAsync(ct).ConfigureAwait(false);
        IAgentClient? evicted = null;
        IAgentClient spawned;
        try
        {
            lock (_stateGate)
            {
                if (_slots.TryGetValue(key, out var existing) && existing.Agent.IsAlive)
                {
                    existing.LastUsedAt = _timeProvider.GetUtcNow();
                    if (!string.IsNullOrWhiteSpace(workspacePath))
                        existing.Workspaces.Add(workspacePath);
                    return existing.Agent;
                }
            }

            try
            {
                spawned = await _factory.SpawnAsync(workspacePath, ct).ConfigureAwait(false);
            }
            catch (HostRpcException ex)
            {
                Interlocked.Increment(ref _spawnFailures);
                lock (_stateGate) { _lastError = ex.Message; }
                throw new HostRpcException(
                    HostErrorCodes.AgentUnavailable,
                    ex.Message,
                    "agent.start_failed",
                    retryable: true,
                    retryAfterMs: 1000);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref _spawnFailures);
                lock (_stateGate) { _lastError = ex.Message; }
                throw new HostRpcException(
                    HostErrorCodes.AgentUnavailable,
                    $"agent start failed: {ex.Message}",
                    "agent.start_failed",
                    retryable: true,
                    retryAfterMs: 1000);
            }

            var startedAt = _timeProvider.GetUtcNow();
            var newSlot = new AgentSlot
            {
                Key = key,
                Agent = spawned,
                StartedAt = startedAt,
                LastUsedAt = startedAt,
            };
            if (!string.IsNullOrWhiteSpace(workspacePath))
                newSlot.Workspaces.Add(workspacePath);

            lock (_stateGate)
            {
                _lastError = null;
                if (_options.Mode == AgentPoolMode.PerWorkspace && _slots.Count >= 1 && !_slots.ContainsKey(key))
                {
                    var oldest = _slots.Values.OrderBy(s => s.LastUsedAt).First();
                    _slots.Remove(oldest.Key);
                    evicted = oldest.Agent;
                }
                else if (_slots.TryGetValue(key, out var deadSlot))
                {
                    evicted = deadSlot.Agent;
                }

                _slots[key] = newSlot;
            }

            if (OnAgentStartedAsync is not null)
            {
                await OnAgentStartedAsync(spawned, ct).ConfigureAwait(false);
            }

            EmitAgentStatus();
        }
        finally
        {
            _startLock.Release();
        }

        if (evicted is not null)
        {
            _ = Task.Run(() => evicted.ShutdownAsync(_options.Grace, CancellationToken.None));
        }

        return spawned;
    }

    public void Touch(IAgentClient agent, string? workspacePath = null)
    {
        lock (_stateGate)
        {
            foreach (var slot in _slots.Values)
            {
                if (ReferenceEquals(slot.Agent, agent))
                {
                    slot.LastUsedAt = _timeProvider.GetUtcNow();
                    if (!string.IsNullOrWhiteSpace(workspacePath))
                        slot.Workspaces.Add(workspacePath);
                    break;
                }
            }
        }
    }

    public void MarkBusy()
    {
        lock (_stateGate)
        {
            _busyUntil = _timeProvider.GetUtcNow() + _options.BusyHold;
        }
    }

    public void MarkIdle()
    {
        lock (_stateGate)
        {
            _busyUntil = DateTimeOffset.MinValue;
            var now = _timeProvider.GetUtcNow();
            foreach (var slot in _slots.Values)
                slot.LastUsedAt = now;
        }
    }

    public void BeginInteraction() => Interlocked.Increment(ref _pendingInteractions);

    public void EndInteraction()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _pendingInteractions);
            if (cur <= 0) return;
            if (Interlocked.CompareExchange(ref _pendingInteractions, cur - 1, cur) == cur)
                return;
        }
    }

    public bool Forget(IAgentClient agent, string? lastError = null)
    {
        bool removed = false;
        lock (_stateGate)
        {
            string? toRemove = null;
            foreach (var kv in _slots)
            {
                if (ReferenceEquals(kv.Value.Agent, agent))
                {
                    toRemove = kv.Key;
                    break;
                }
            }
            if (toRemove is not null)
            {
                _slots.Remove(toRemove);
                removed = true;
            }
            if (!string.IsNullOrWhiteSpace(lastError))
                _lastError = lastError;
        }
        return removed;
    }

    /// <summary>
    /// Reaps idle/exit slots. <paramref name="nowOverride"/> (tests / deterministic replay) wins;
    /// otherwise the injected <see cref="TimeProvider"/> supplies the current UTC time.
    /// </summary>
    public async Task<int> ReapIdleOnceAsync(DateTimeOffset? nowOverride = null, CancellationToken ct = default)
    {
        if (_options.IdleTtl <= TimeSpan.Zero)
            return 0;

        var now = nowOverride ?? _timeProvider.GetUtcNow();
        List<IAgentClient>? victims = null;

        lock (_stateGate)
        {
            if (now < _busyUntil || Volatile.Read(ref _pendingInteractions) > 0)
                return 0;

            var keysToRemove = new List<string>();
            foreach (var kv in _slots)
            {
                var slot = kv.Value;
                if (!slot.Agent.IsAlive ||
                    (now - slot.StartedAt >= _options.MinAge && now - slot.LastUsedAt >= _options.IdleTtl))
                {
                    keysToRemove.Add(kv.Key);
                    victims ??= [];
                    victims.Add(slot.Agent);
                }
            }

            foreach (var key in keysToRemove)
                _slots.Remove(key);
        }

        if (victims is null || victims.Count == 0)
            return 0;

        foreach (var v in victims)
        {
            try
            {
                await v.ShutdownAsync(_options.Grace, ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        EmitAgentStatus();
        return victims.Count;
    }

    public AgentStatusSnapshot GetStatus()
    {
        lock (_stateGate)
        {
            var active = _slots.Values.FirstOrDefault(s => s.Agent.IsAlive);
            if (active is null)
            {
                return new AgentStatusSnapshot("cold", null, null, [], _lastError);
            }

            var workspaces = _slots.Values
                .SelectMany(s => s.Workspaces)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(w => w, StringComparer.Ordinal)
                .ToArray();

            return new AgentStatusSnapshot(
                "ready",
                active.Agent.ProcessId,
                active.Agent.SampleRssMb(),
                workspaces,
                _lastError);
        }
    }

    public void EmitAgentStatus()
    {
        var status = GetStatus();
        var hostSample = ProcessTreeGuard.SampleProcess(Environment.ProcessId);
        var at = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

        _events.Emit(DomainProtocol.Events.AgentStatus, w =>
        {
            w.WriteString("state", status.State);
            if (status.Pid.HasValue) w.WriteNumber("pid", status.Pid.Value);
            if (status.RssMb.HasValue) w.WriteNumber("rssMb", status.RssMb.Value);
            w.WriteNumber("workspaces", status.Workspaces.Count);
            if (!string.IsNullOrWhiteSpace(status.LastError))
                w.WriteString("lastError", status.LastError);
            if (hostSample.RssMb.HasValue) w.WriteNumber("hostRssMb", hostSample.RssMb.Value);
            if (hostSample.PrivateMb.HasValue) w.WriteNumber("hostPrivateMb", hostSample.PrivateMb.Value);
            if (hostSample.Threads.HasValue) w.WriteNumber("hostThreads", hostSample.Threads.Value);
            w.WriteNumber("at", at);
        });
    }

    public void EmitAgentExited(string? statusText)
    {
        _events.Emit(DomainProtocol.Events.AgentStatus, w =>
        {
            w.WriteString("state", "exited");
            w.WriteNumber("workspaces", 0);
            if (!string.IsNullOrWhiteSpace(statusText))
                w.WriteString("lastError", statusText);
        });
    }

    public async Task ShutdownAllAsync(CancellationToken ct = default)
    {
        List<IAgentClient> agents;
        lock (_stateGate)
        {
            agents = _slots.Values.Select(s => s.Agent).ToList();
            _slots.Clear();
        }

        foreach (var agent in agents)
        {
            try
            {
                await agent.ShutdownAsync(_options.Grace, ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort shutdown.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _reaperCts.Cancel();
        if (_reaperTask is not null)
        {
            try { await _reaperTask.ConfigureAwait(false); } catch { }
        }
        await ShutdownAllAsync(CancellationToken.None).ConfigureAwait(false);
        _reaperCts.Dispose();
        _startLock.Dispose();
    }

    private string SlotKey(string workspacePath) =>
        _options.Mode == AgentPoolMode.Shared ? string.Empty : ZCodePaths.Normalize(workspacePath);

    private async Task ReaperLoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(_options.ReaperInterval);
            while (await timer.WaitForNextTickAsync(_reaperCts.Token).ConfigureAwait(false))
            {
                await ReapIdleOnceAsync(ct: _reaperCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }
}
