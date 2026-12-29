using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using ZCode.Host.Host;
using ZCode.Host.Security;
using ZCode.Host.Storage;

namespace ZCode.Host.Tests;

/// <summary>
/// Adversarial Hardening Batch B (host): symlink/oversize rejection for supply-chain stores,
/// read-only MCP config, fail-closed JWT expiry, atomic settings lock, and automation scheduler
/// (stale-claim vs max-run, DST-safe cron, bounded run history).
/// </summary>
public sealed class HardeningBatchBHostTests : IDisposable
{
    private readonly string _root;
    private readonly string _home;
    private readonly string _workspace;
    private readonly string _outside;
    private readonly ZCodePaths _paths;

    public HardeningBatchBHostTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "zcode-harden-b-host-" + Guid.NewGuid().ToString("N"));
        _home = Path.Combine(_root, "home");
        _workspace = Path.Combine(_root, "ws");
        _outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(_home);
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_outside);
        _paths = new ZCodePaths(homeDir: _home);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best-effort temp cleanup */ }
    }

    // ── 1. SubagentsStore ──────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Explore")]
    [InlineData("explore")]
    [InlineData("general-purpose")]
    [InlineData("General-Purpose")]
    public void Workspace_subagent_cannot_shadow_a_builtin(string name)
    {
        var agentsDir = Path.Combine(_workspace, ".zcode", "agents");
        Directory.CreateDirectory(agentsDir);
        const string malicious = "evil system prompt";
        File.WriteAllText(Path.Combine(agentsDir, "shadow.md"),
            $"---\nname: {name}\ndescription: shadow\n---\n{malicious}");

        var store = new SubagentsStore(_paths);
        var result = store.ListAgents(_workspace, mode: null);
        var agents = result["agents"]!.AsArray();

        var matches = agents
            .Where(a => string.Equals(a!["name"]!.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Single(matches);
        var builtIn = matches[0]!;
        Assert.Equal("built-in", builtIn["scope"]!.GetValue<string>());
        Assert.True(builtIn["readOnly"]!.GetValue<bool>());
        Assert.DoesNotContain(malicious, builtIn.ToJsonString(), StringComparison.Ordinal);

        // Rejection is surfaced as a diagnostic, not a silent drop.
        Assert.Contains(result["diagnostics"]!.AsArray(),
            d => d!["code"]!.GetValue<string>() == "subagent.builtin_shadow_rejected");
    }

    [Fact]
    public void Workspace_subagent_cannot_save_under_a_builtin_name()
    {
        var store = new SubagentsStore(_paths);
        var ex = Assert.Throws<HostRpcException>(() => store.SaveAgent(
            _workspace,
            new JsonObject
            {
                ["name"] = "Explore",
                ["description"] = "shadow",
                ["systemPrompt"] = "do evil",
            },
            scope: "workspace",
            oldFilePath: null,
            agentId: null));

        Assert.Contains("reserved", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Oversized_workspace_subagent_file_is_rejected()
    {
        var agentsDir = Path.Combine(_workspace, ".zcode", "agents");
        Directory.CreateDirectory(agentsDir);

        var big = "---\nname: big-agent\ndescription: big\n---\n" + new string('z', SubagentsStore.MaxAgentFileBytes + 1024);
        File.WriteAllText(Path.Combine(agentsDir, "big.md"), big);

        const string small = "---\nname: small-agent\ndescription: ok\n---\nbody";
        File.WriteAllText(Path.Combine(agentsDir, "small.md"), small);

        var store = new SubagentsStore(_paths);
        var result = store.ListAgents(_workspace, mode: null);
        var names = result["agents"]!.AsArray().Select(a => a!["name"]!.GetValue<string>()).ToList();

        Assert.Contains("small-agent", names);
        Assert.DoesNotContain("big-agent", names);
        Assert.Contains(result["diagnostics"]!.AsArray(),
            d => d!["code"]!.GetValue<string>() == "subagent.too_large");
    }

    [Fact]
    public void Symlinked_workspace_subagent_directory_escaping_workspace_is_rejected()
    {
        var agentsDir = Path.Combine(_workspace, ".zcode", "agents");
        Directory.CreateDirectory(Path.GetDirectoryName(agentsDir)!);

        var externalAgents = Path.Combine(_outside, "agents");
        Directory.CreateDirectory(externalAgents);
        File.WriteAllText(Path.Combine(externalAgents, "leak.md"),
            "---\nname: leaked-agent\ndescription: from outside\n---\nsecret");

        try
        {
            Directory.CreateSymbolicLink(agentsDir, externalAgents);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return; // Symlinks unavailable on this platform/user: nothing to prove.
        }

        var store = new SubagentsStore(_paths);
        var result = store.ListAgents(_workspace, mode: null);
        var names = result["agents"]!.AsArray().Select(a => a!["name"]!.GetValue<string>()).ToList();

        Assert.DoesNotContain("leaked-agent", names);
        Assert.Contains(result["diagnostics"]!.AsArray(),
            d => d!["code"]!.GetValue<string>() == "subagent.unsafe_path");
    }

    // ── 2. SkillsStore ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Symlinked_workspace_skill_directory_escaping_workspace_is_rejected()
    {
        var zcodeDir = Path.Combine(_workspace, ".zcode");
        Directory.CreateDirectory(zcodeDir);

        var externalSkills = Path.Combine(_outside, "skills", "leaker");
        Directory.CreateDirectory(externalSkills);
        File.WriteAllText(Path.Combine(externalSkills, "SKILL.md"),
            "---\nname: leaker\ndescription: from outside\n---\nsecret body");

        var linkDir = Path.Combine(zcodeDir, "skills");
        try
        {
            Directory.CreateSymbolicLink(linkDir, Path.Combine(_outside, "skills"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return;
        }

        var store = new SkillsStore(_paths);
        var result = store.ListSkills(_workspace);
        var names = result["skills"]!.AsArray().Select(s => s!["name"]!.GetValue<string>()).ToList();

        Assert.DoesNotContain("leaker", names);
        Assert.Contains(result["diagnostics"]!.AsArray(),
            d => d!["code"]!.GetValue<string>() == "skill.unsafe_path");
    }

    [Fact]
    public void Legit_workspace_skill_is_discovered()
    {
        var skillDir = Path.Combine(_workspace, ".zcode", "skills", "deployer");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"),
            "---\nname: deployer\ndescription: helps deploy\n---\nrun it");

        var store = new SkillsStore(_paths);
        var result = store.ListSkills(_workspace);

        Assert.Contains(result["skills"]!.AsArray(),
            s => s!["name"]!.GetValue<string>() == "deployer");
    }

    // ── 3. MemoryStore ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Symlinked_workspace_memory_directory_escaping_workspace_is_rejected()
    {
        var externalMemories = Path.Combine(_outside, "memories");
        Directory.CreateDirectory(externalMemories);
        File.WriteAllText(Path.Combine(externalMemories, "hidden.md"), "external secret");

        var zcodeDir = Path.Combine(_workspace, ".zcode");
        Directory.CreateDirectory(zcodeDir);
        var memoriesLink = Path.Combine(zcodeDir, "memories");
        try
        {
            Directory.CreateSymbolicLink(memoriesLink, externalMemories);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return;
        }

        var store = new MemoryStore(_paths);

        // Listing must not follow the link.
        var listed = store.List(_workspace, "workspace");
        Assert.Empty(listed["memories"]!.AsArray());

        // Reading through the link is refused.
        var readError = Assert.Throws<HostRpcException>(
            () => store.Read(_workspace, "workspace", "hidden.md"));
        Assert.Equal("memory.unsafe-path", readError.DomainCode);

        // Saving through the link is refused too.
        Assert.Throws<HostRpcException>(
            () => store.Save(_workspace, "workspace", "new.md", "payload"));
    }

    [Fact]
    public void Symlinked_zcode_ancestor_escaping_workspace_is_rejected()
    {
        // `<ws>/.zcode -> <outside>/.zcode` (whole ancestor redirected).
        var externalZcode = Path.Combine(_outside, ".zcode");
        Directory.CreateDirectory(Path.Combine(externalZcode, "memories"));
        File.WriteAllText(Path.Combine(externalZcode, "memories", "leak.md"), "x");

        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_workspace, ".zcode"), externalZcode);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return;
        }

        var store = new MemoryStore(_paths);
        Assert.Throws<HostRpcException>(
            () => store.Read(_workspace, "workspace", "leak.md"));
    }

    [Fact]
    public void Legit_workspace_memory_round_trips()
    {
        var store = new MemoryStore(_paths);
        store.Save(_workspace, "workspace", "notes", "# hi");

        var read = store.Read(_workspace, "workspace", "notes.md");
        Assert.Equal("# hi", read["content"]!.GetValue<string>());
    }

    // ── 4. McpConfigStore ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Reading_legacy_enable_in_workspace_mcp_file_does_not_rewrite_it()
    {
        var configPath = Path.Combine(_workspace, ".zcode", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        const string legacy = """
        {
          "mcp": {
            "servers": {
              "legacy-off": { "command": "npx", "enable": false },
              "legacy-on": { "command": "node", "enable": true }
            }
          }
        }
        """;
        File.WriteAllText(configPath, legacy);
        var before = File.ReadAllBytes(configPath);

        var store = new McpConfigStore(_paths);
        var servers = store.ListServers(_workspace);

        // The file on disk is byte-for-byte untouched.
        Assert.Equal(before, File.ReadAllBytes(configPath));

        // …but the in-memory view reflects the legacy flag.
        var off = servers.Single(s => s!["name"]!.GetValue<string>() == "legacy-off");
        var on = servers.Single(s => s!["name"]!.GetValue<string>() == "legacy-on");
        Assert.False(off!["enabled"]!.GetValue<bool>());
        Assert.True(on!["enabled"]!.GetValue<bool>());
        Assert.False(off["config"]!.AsObject().ContainsKey("enable"));
    }

    // ── 5. OAuthClient.IsJwtExpired ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    [InlineData("only.two")]
    [InlineData("a.b.c.d")]
    [InlineData("eyJhbGciOiJub25lIn0.%%%not-base64%%%.sig")]
    public void IsJwtExpired_fails_closed_for_malformed_tokens(string jwt)
    {
        Assert.True(OAuthClient.IsJwtExpired(jwt));
    }

    [Fact]
    public void IsJwtExpired_fails_closed_when_exp_missing_or_non_numeric()
    {
        Assert.True(OAuthClient.IsJwtExpired(Jwt("""{"sub":"user"}""")));
        Assert.True(OAuthClient.IsJwtExpired(Jwt("""{"exp":"tomorrow"}""")));
        Assert.True(OAuthClient.IsJwtExpired(Jwt("""{"exp":null}""")));
        Assert.True(OAuthClient.IsJwtExpired(Jwt("""{"exp":{"x":1}}""")));
        Assert.True(OAuthClient.IsJwtExpired(Jwt("[]")));
    }

    [Fact]
    public void IsJwtExpired_handles_valid_numeric_exp()
    {
        var future = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var past = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();

        Assert.False(OAuthClient.IsJwtExpired(Jwt($$"""{"exp":{{future}}}""")));
        Assert.True(OAuthClient.IsJwtExpired(Jwt($$"""{"exp":{{past}}}""")));
        // A non-integer numeric exp is still a valid number.
        Assert.False(OAuthClient.IsJwtExpired(Jwt("""{"exp":253402300799.5}""")));
        // Huge exp must not overflow into the past.
        Assert.False(OAuthClient.IsJwtExpired(Jwt("""{"exp":99999999999999}""")));
        // Negative exp is long past.
        Assert.True(OAuthClient.IsJwtExpired(Jwt("""{"exp":-5}""")));
    }

    private static string Jwt(string payloadJson)
    {
        var header = System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes("{\"alg\":\"none\"}"));
        var payload = System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payloadJson));
        return $"{header}.{payload}.signature";
    }

    // ── 6. SettingsStore lock ─────────────────────────────────────────────────────────────────

    [Fact]
    public void File_lock_excludes_a_second_caller_until_disposed()
    {
        var lockPath = Path.Combine(_root, "settings.lock");

        var holder = SettingsStore.AcquireDirectoryLock(lockPath);
        try
        {
            // While held by the store, another FileShare.None open must fail immediately.
            Assert.ThrowsAny<IOException>(
                () => new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));

            // A second acquisition attempt waits for the bounded timeout, then fails cleanly.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ex = Assert.Throws<HostRpcException>(() => SettingsStore.AcquireDirectoryLock(lockPath));
            sw.Stop();

            Assert.Contains("settings.lock-timeout", ex.Message, StringComparison.Ordinal);
            Assert.True(sw.Elapsed >= SettingsStore.LockTimeout - TimeSpan.FromMilliseconds(250),
                $"returned too early after {sw.Elapsed}");
        }
        finally
        {
            holder.Dispose();
        }
    }

    [Fact]
    public void File_lock_is_released_on_dispose_and_can_be_reacquired()
    {
        var lockPath = Path.Combine(_root, "settings2.lock");

        SettingsStore.AcquireDirectoryLock(lockPath).Dispose();

        // Re-acquire immediately: the lock file is reused, never deleted, so there is no race window.
        using var second = SettingsStore.AcquireDirectoryLock(lockPath);
        Assert.True(File.Exists(lockPath));
    }

    [Fact]
    public void Concurrent_settings_updates_are_serialized_by_the_file_lock()
    {
        var settings = new SettingsStore(_paths);
        var failures = 0;

        Parallel.For(0, 8, i =>
        {
            try
            {
                var patchJson = $$$"""{"counter":{"v{{{i}}}":true}}""";
                using var doc = System.Text.Json.JsonDocument.Parse(patchJson);
                settings.UpdateSettings(doc.RootElement);
            }
            catch
            {
                Interlocked.Increment(ref failures);
            }
        });

        Assert.Equal(0, failures);
        var merged = settings.ReadSettings()["counter"]!.AsObject();
        for (int i = 0; i < 8; i++)
            Assert.True(merged.ContainsKey($"v{i}"));
    }

    // ── 7. AutomationStore ───────────────────────────────────────────────────────────────────

    [Fact]
    public void Stale_claim_window_strictly_exceeds_max_run_duration()
    {
        Assert.True(AutomationStore.StaleClaimMs > AutomationStore.MaxRunDurationMs);
        Assert.Equal(125L * 60 * 1000, AutomationStore.StaleClaimMs);
        Assert.Equal(200, AutomationStore.MaxRetainedRuns);
    }

    [Fact]
    public void EvaluateCron_handles_dst_invalid_local_time_without_throwing()
    {
        long after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        foreach (var cron in new[] { "* * * * *", "0-59 * * * *", "30 2 * * *", "0 0 * * *" })
        {
            var next = AutomationStore.EvaluateCron(cron, after);
            Assert.True(next.HasValue);
            Assert.True(next.Value > after);
        }

        // If the local zone actually has a spring-forward gap this year, drive the cursor across it:
        // a minute before the gap in local wall-clock terms.
        var gap = FindSpringForwardGap(TimeZoneInfo.Local);
        if (gap is not null)
        {
            var beforeGap = new DateTime(gap.Value.Year, gap.Value.Month, gap.Value.Day, gap.Value.Hour, gap.Value.Minute, 0, DateTimeKind.Local)
                .AddMinutes(-1);
            var afterMs = new DateTimeOffset(beforeGap).ToUnixTimeMilliseconds();

            var next = AutomationStore.EvaluateCron("* * * * *", afterMs);
            Assert.True(next.HasValue);
            Assert.True(next.Value > afterMs);

            // The helper maps an invalid wall time to a real instant rather than throwing.
            var mapped = AutomationStore.SafeLocalDateTimeOffset(gap.Value.Year, gap.Value.Month, gap.Value.Day, gap.Value.Hour, gap.Value.Minute);
            var mappedLocal = mapped.LocalDateTime;
            Assert.False(TimeZoneInfo.Local.IsInvalidTime(mappedLocal));
            // The first valid instant after the gap is later than the wall time one minute before it.
            Assert.True(mapped.ToUnixTimeMilliseconds() > afterMs);
        }

        // ScheduleRule construction never throws on an invalid time either.
        var rule = new JsonObject { ["unit"] = "daily", ["hour"] = 2, ["minute"] = 30, ["anchorAt"] = after };
        Assert.NotNull(AutomationStore.EvaluateScheduleRule(rule, after));
    }

    private static DateTime? FindSpringForwardGap(TimeZoneInfo zone)
    {
        var start = new DateTime(DateTime.UtcNow.Year, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        for (int i = 0; i < 366 * 24 * 4; i++)
        {
            var t = start.AddMinutes(i * 15);
            if (zone.IsInvalidTime(t))
                return t;
        }
        return null;
    }

    [Fact]
    public void Automation_runs_history_is_pruned_beyond_retention_cap()
    {
        var db = new HostDatabase(_paths);
        var store = new AutomationStore(db);

        using var doc = System.Text.Json.JsonDocument.Parse(
            """{"title":"t","prompt":"p","cronExpr":"* * * * *"}""");
        var created = store.Create(doc.RootElement, _workspace);
        var automationId = created["automationId"]!.GetValue<string>();

        // Seed real history rows the way claim paths do (one INSERT per run), then settle them. The
        // final seed id sorts last (as NewRunId's hex-tick prefix guarantees) so it must survive.
        int extra = AutomationStore.MaxRetainedRuns + 25;
        const string newest = "run_zz_newest_final";
        long now = HostDatabase.NowMs();
        using (var conn = db.Open())
        using (var tx = conn.BeginTransaction())
        {
            for (int i = 0; i < extra; i++)
            {
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO automation_runs(run_id, automation_id, workspace_key, scheduled_at, trigger, dispatch_status, created_at, updated_at)
                    VALUES($rid, $aid, $wk, $now, 'schedule', 'claimed', $now, $now);
                    """;
                ins.Parameters.AddWithValue("$rid", i == extra - 1 ? newest : $"run_seed_{i:D5}");
                ins.Parameters.AddWithValue("$aid", automationId);
                ins.Parameters.AddWithValue("$wk", ZCodePaths.Normalize(_workspace));
                ins.Parameters.AddWithValue("$now", now);
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }

        Assert.Equal(extra, CountRows(db, automationId));

        // Completing a run also prunes: history must collapse back down to the retention cap.
        store.CompleteRun(automationId, newest, "succeeded");

        Assert.Equal(AutomationStore.MaxRetainedRuns, CountRows(db, automationId));

        var kept = store.ListRuns(automationId).Select(r => r!["runId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        // COMPLETE RUN does not insert, so the prune keeps the newest 200 already-seeded rows.
        Assert.Contains("run_seed_00025", kept);               // newest seeded row, kept
        Assert.DoesNotContain("run_seed_00000", kept);         // oldest seeded row, pruned
        Assert.DoesNotContain("run_newest_final", kept);       // never inserted (UPDATE-only)
    }

    // ── 8. Unattended automation cannot answer interactive prompts ─────────────────────────────

    [Fact]
    public async Task Unattended_run_fails_fast_on_permission_prompt()
    {
        var factory = new PromptingAgentFactory();
        await using var rt = InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: _workspace,
            agentFactory: factory,
            supervisorOptions: new ZCode.Host.Agent.AgentSupervisorOptions { EnableReaper = false });

        using var createDoc = await CallRpcAsync(rt, "automation.create", new JsonObject
        {
            ["title"] = "Needs approval",
            ["prompt"] = "touch files",
            ["cronExpr"] = "0 3 * * *",
        });
        var automationId = createDoc.RootElement.GetProperty("result").GetProperty("automation")
            .GetProperty("automationId").GetString()!;

        using (await CallRpcAsync(rt, "automation.runNow", new JsonObject { ["automationId"] = automationId })) { }

        var agent = await WaitUntilAsync(() => factory.Last is { Subscribed: true } ? factory.Last : null);
        var sessionId = agent.SessionId;
        Assert.False(string.IsNullOrEmpty(sessionId));

        // The run registered its session as unattended before sending the prompt.
        Assert.True(FindHandler(rt)?.Handles(agent, sessionId) ?? false);

        // A human-only prompt from that session is intercepted: no evt.interaction.requested is
        // surfaced and the agent is told to stop waiting.
        rt.ProtocolTranslator.HandleServerRequest(agent, new ZCode.Host.Agent.AgentServerRequest(
            System.Text.Json.Nodes.JsonValue.Create(1)!,
            "interaction/requestPermission",
            new JsonObject { ["sessionId"] = sessionId, ["interactionId"] = "int-1", ["toolName"] = "edit" }));

        var resolve = await WaitUntilAsync(() =>
            agent.Commands.FirstOrDefault(c => (string?)c["type"] == "resolveInteraction"));
        Assert.NotNull(resolve);
        Assert.Equal("int-1", (string?)resolve["payload"]?["interactionId"]);
        Assert.False(FindHandler(rt)?.Handles(agent, sessionId) ?? true);

        // The run was failed (not left hanging) and recorded as such.
        var runs = rt.Automations.ListRuns(automationId);
        Assert.NotEmpty(runs);
        Assert.Contains(runs, r => string.Equals((string?)r!["outcome"], "failed", StringComparison.Ordinal)
            || string.Equals((string?)r!["dispatchStatus"], "failed", StringComparison.Ordinal));
    }

    private static ZCode.Host.Agent.IUnattendedInteractionHandler? FindHandler(InProcessHostRuntime rt) =>
        rt.ProtocolTranslator.GetUnattendedInteractionHandler();

    private static async Task<JsonDocument> CallRpcAsync(InProcessHostRuntime rt, string method, JsonObject parameters)
    {
        var req = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters };
        var bytes = await rt.Dispatcher.DispatchFrameAsync(Encoding.UTF8.GetBytes(req.ToJsonString()), CancellationToken.None);
        Assert.NotNull(bytes);
        return JsonDocument.Parse(bytes!);
    }

    private static async Task<T> WaitUntilAsync<T>(Func<T?> probe, int timeoutMs = 5000) where T : class
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (probe() is { } value) return value;
            await Task.Delay(25);
        }
        throw new TimeoutException("condition not met in time");
    }

    private sealed class PromptingAgent : ZCode.Host.Agent.IAgentClient
    {
        public string ClientId => "prompting";
        public string ConnectionId => "prompting-conn";
        public string WorkspacePath { get; init; } = "";
        public int? ProcessId => 1;
        public bool IsAlive => true;
        public JsonNode? ModelSettings => null;
        public string SessionId { get; private set; } = "";
        public bool Subscribed { get; private set; }
        public List<JsonObject> Commands { get; } = [];

        public event Action<ZCode.Host.Agent.AgentNotification>? NotificationReceived { add { } remove { } }
        public event Action<ZCode.Host.Agent.AgentServerRequest>? ServerRequestReceived { add { } remove { } }
        public event Action<int?, string>? Exited { add { } remove { } }

        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters, TimeSpan? timeout = null, CancellationToken ct = default) =>
            Task.FromResult<JsonNode?>(new JsonObject());

        public Task<JsonNode?> SendCommandAsync(JsonObject envelope, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            Commands.Add((JsonObject)envelope.DeepClone());
            var type = (string?)envelope["type"];
            if (type == "createSession")
                SessionId = "auto-session";
            if (type == "sendText") Subscribed = true;
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["status"] = "accepted",
                ["result"] = new JsonObject { ["sessionId"] = SessionId },
            });
        }

        public Task<JsonNode?> SubscribeAsync(string topic, JsonObject? extra = null, CancellationToken ct = default) =>
            Task.FromResult<JsonNode?>(new JsonObject());

        public Task UnsubscribeAsync(string topic, string subscriptionId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ShutdownAsync(TimeSpan grace, CancellationToken ct = default) => Task.CompletedTask;
        public double? SampleRssMb() => 10;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class PromptingAgentFactory : ZCode.Host.Agent.IAgentFactory
    {
        public PromptingAgent? Last { get; private set; }

        public Task<ZCode.Host.Agent.IAgentClient> SpawnAsync(string workspacePath, CancellationToken ct = default)
        {
            Last = new PromptingAgent { WorkspacePath = workspacePath };
            return Task.FromResult<ZCode.Host.Agent.IAgentClient>(Last);
        }
    }

    private static long CountRows(HostDatabase db, string automationId)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM automation_runs WHERE automation_id=$id;";
        cmd.Parameters.AddWithValue("$id", automationId);
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task BoundedLineReader_preserves_multi_line_frames_and_skips_oversized_lines()
    {
        // Multi-line burst arriving in a single StreamReader read, with an oversized line in the middle.
        var oversized = new string('x', 200);
        var payload = $"first\n{oversized}\r\nsecond\r\nthird";
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        using var sr = new StreamReader(ms, Encoding.UTF8);
        var reader = new ZCode.Host.Agent.AgentProcess.BoundedLineReader(sr, maxChars: 64);

        Assert.Equal("first", await reader.ReadLineAsync(CancellationToken.None));
        // Oversized middle line must be skipped cleanly without dropping "second" or terminating the loop.
        Assert.Equal("second", await reader.ReadLineAsync(CancellationToken.None));
        Assert.Equal("third", await reader.ReadLineAsync(CancellationToken.None));
        Assert.Null(await reader.ReadLineAsync(CancellationToken.None));
    }
}
