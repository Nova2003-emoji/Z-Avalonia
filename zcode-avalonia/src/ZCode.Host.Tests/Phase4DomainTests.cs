using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Tests;

public sealed class Phase4DomainTests : IDisposable
{
    private readonly string _tempHome;
    private readonly string _tempWorkspace;
    private readonly ZCodePaths _paths;

    public Phase4DomainTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), $"zcode-p4-home-{Guid.NewGuid():N}");
        _tempWorkspace = Path.Combine(_tempHome, "ws-p4");
        Directory.CreateDirectory(_tempWorkspace);
        _paths = new ZCodePaths(_tempHome);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    private sealed class StubAgent : IAgentClient
    {
        public string ClientId => "p4-client";
        public string ConnectionId => "p4-conn";
        public string WorkspacePath { get; init; } = string.Empty;
        public int? ProcessId => 9999;
        public bool IsAlive => true;
        public JsonNode? ModelSettings => null;
        public List<(string Method, JsonObject? Params)> Requests { get; } = [];
        public Func<string, JsonObject?, Task<JsonNode?>>? OnRequest { get; set; }
        public Func<JsonObject, Task<JsonNode?>>? OnCommand { get; set; }

        public event Action<AgentNotification>? NotificationReceived;
        public event Action<AgentServerRequest>? ServerRequestReceived { add { } remove { } }
        public event Action<int?, string>? Exited { add { } remove { } }

        public void Emit(string method, JsonNode? p) => NotificationReceived?.Invoke(new AgentNotification(method, p));

        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            Requests.Add((method, parameters is null ? null : (JsonObject)parameters.DeepClone()));
            return OnRequest is not null ? OnRequest(method, parameters) : Task.FromResult<JsonNode?>(new JsonObject());
        }

        public Task<JsonNode?> SendCommandAsync(JsonObject envelope, TimeSpan? timeout = null, CancellationToken ct = default) =>
            OnCommand is not null ? OnCommand(envelope) : Task.FromResult<JsonNode?>(new JsonObject { ["status"] = "accepted" });

        public Task<JsonNode?> SubscribeAsync(string topic, JsonObject? extra = null, CancellationToken ct = default) =>
            Task.FromResult<JsonNode?>(new JsonObject { ["subscriptionId"] = "sub-1" });

        public Task UnsubscribeAsync(string topic, string subscriptionId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ShutdownAsync(TimeSpan grace, CancellationToken ct = default) => Task.CompletedTask;
        public double? SampleRssMb() => 30.0;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubFactory(Func<string, StubAgent> builder) : IAgentFactory
    {
        public StubAgent? Last { get; private set; }
        public Task<IAgentClient> SpawnAsync(string workspacePath, CancellationToken ct = default)
        {
            Last = builder(workspacePath);
            return Task.FromResult<IAgentClient>(Last);
        }
    }

    private InProcessHostRuntime CreateRuntime(IAgentFactory? factory = null) =>
        InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: _tempWorkspace,
            agentFactory: factory,
            supervisorOptions: new AgentSupervisorOptions { EnableReaper = false });

    private static async Task<JsonDocument> CallAsync(InProcessHostRuntime rt, string method, JsonObject? parameters = null)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = method,
            ["params"] = parameters ?? new JsonObject(),
        };
        var bytes = await rt.Dispatcher.DispatchFrameAsync(Encoding.UTF8.GetBytes(req.ToJsonString()), CancellationToken.None);
        Assert.NotNull(bytes);
        return JsonDocument.Parse(bytes!);
    }

    // ── 1. Usage Detail SQLite Aggregation & CSV/JSON Export ────────────────────────────────────

    [Fact]
    public async Task UsageDetail_AggregatesSqliteCostsRatesPercentilesAndExportsCsvAndJson()
    {
        var dbDir = Path.Combine(_tempHome, ".zcode", "cli", "db");
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "db.sqlite");
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                CREATE TABLE session (id TEXT PRIMARY KEY, title TEXT, project_id TEXT, directory TEXT);
                CREATE TABLE turn_usage (session_id TEXT, turn_id TEXT, started_at INTEGER, duration_ms INTEGER, time_to_first_token_ms INTEGER, input_tokens INTEGER, output_tokens INTEGER, cache_read_input_tokens INTEGER, cache_creation_input_tokens INTEGER, tool_call_count INTEGER, tool_error_count INTEGER);
                CREATE TABLE model_usage (session_id TEXT, turn_id TEXT, provider_id TEXT, model_id TEXT, started_at INTEGER, duration_ms INTEGER, time_to_first_token_ms INTEGER, input_tokens INTEGER, output_tokens INTEGER, cache_read_input_tokens INTEGER, cache_creation_input_tokens INTEGER, computed_total_tokens INTEGER, status TEXT);
                CREATE TABLE tool_usage (session_id TEXT, turn_id TEXT, tool_name TEXT, status TEXT, started_at INTEGER, duration_ms INTEGER);

                INSERT INTO session VALUES ('s1', 'Refactor Host', 'proj-1', '/repo/a');
                INSERT INTO turn_usage VALUES ('s1', 't1', {now}, 2000, 300, 10000, 1000, 5000, 0, 2, 1);
                INSERT INTO model_usage VALUES ('s1', 't1', 'anthropic', 'claude-sonnet-4', {now}, 2000, 300, 10000, 1000, 5000, 0, 11000, 'ok');
                INSERT INTO tool_usage VALUES ('s1', 't1', 'Bash', 'ok', {now}, 400);
                INSERT INTO tool_usage VALUES ('s1', 't1', 'EditFile', 'error', {now}, 200);
                """;
            cmd.ExecuteNonQuery();
        }

        await using var rt = CreateRuntime();
        using (var det = await CallAsync(rt, "usage.detail", new JsonObject { ["window"] = "7d", ["currency"] = "CNY" }))
        {
            var r = det.RootElement.GetProperty("result");
            Assert.Equal("CNY", r.GetProperty("currency").GetString());
            var ov = r.GetProperty("overview");
            Assert.Equal(11000, ov.GetProperty("totalTokens").GetInt64());
            Assert.Equal(0.5, ov.GetProperty("cacheHitRate").GetDouble());
            Assert.Equal(300.0, ov.GetProperty("avgTtftMs").GetDouble());
            Assert.Equal(500.0, ov.GetProperty("avgTokPerSec").GetDouble());
            Assert.Equal(2, ov.GetProperty("toolCalls").GetInt64());
            Assert.Equal(1, ov.GetProperty("toolErrors").GetInt64());
            Assert.True(ov.GetProperty("costUsd").GetDouble() > 0);
            Assert.Equal(1, r.GetProperty("models").GetArrayLength());
            Assert.Equal(1, r.GetProperty("sessions").GetArrayLength());
            Assert.Equal(2, r.GetProperty("tools").GetArrayLength());
        }

        using (var expCsv = await CallAsync(rt, "usage.export", new JsonObject { ["format"] = "csv", ["path"] = "report" }))
        {
            var r = expCsv.RootElement.GetProperty("result");
            Assert.Equal("csv", r.GetProperty("format").GetString());
            Assert.Equal(1, r.GetProperty("rows").GetInt32());
            var csvPath = r.GetProperty("path").GetString()!;
            Assert.EndsWith(".csv", csvPath);
            var text = await File.ReadAllTextAsync(csvPath);
            Assert.Contains("startedAt,sessionId,turnId,providerId,modelId", text);
            Assert.Contains("claude-sonnet-4", text);
        }

        using (var expJson = await CallAsync(rt, "usage.export", new JsonObject { ["format"] = "json" }))
        {
            var r = expJson.RootElement.GetProperty("result");
            Assert.Equal("json", r.GetProperty("format").GetString());
            var jsonPath = r.GetProperty("path").GetString()!;
            Assert.True(File.Exists(jsonPath));
        }

        // Reject path traversal
        using (var badExp = await CallAsync(rt, "usage.export", new JsonObject { ["format"] = "csv", ["path"] = "../escape.csv" }))
        {
            Assert.Equal(HostErrorCodes.InvalidParams, badExp.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    // ── 2. MCP, Memory, Skills, Subagents Local CRUD ────────────────────────────────────────────

    [Fact]
    public async Task McpMemorySkillsSubagents_FullLocalCrudAndValidation()
    {
        await using var rt = CreateRuntime();

        // MCP save, setEnabled, delete
        using (var mcpSave = await CallAsync(rt, "mcp.save", new JsonObject
        {
            ["name"] = "my-mcp",
            ["config"] = new JsonObject { ["command"] = "npx", ["args"] = new JsonArray { (JsonNode)JsonValue.Create("srv")! } },
        }))
        {
            var servers = mcpSave.RootElement.GetProperty("result").GetProperty("servers");
            Assert.Equal(1, servers.GetArrayLength());
            Assert.True(servers[0].GetProperty("enabled").GetBoolean());
        }

        using (var mcpDis = await CallAsync(rt, "mcp.setEnabled", new JsonObject { ["name"] = "my-mcp", ["enabled"] = false }))
        {
            Assert.False(mcpDis.RootElement.GetProperty("result").GetProperty("servers")[0].GetProperty("enabled").GetBoolean());
        }

        using (var mcpDel = await CallAsync(rt, "mcp.delete", new JsonObject { ["name"] = "my-mcp" }))
        {
            Assert.Equal(0, mcpDel.RootElement.GetProperty("result").GetProperty("servers").GetArrayLength());
        }

        // Memory save, read, list, reject traversal, delete, clear
        using (var memSave = await CallAsync(rt, "memory.save", new JsonObject
        {
            ["scope"] = "global",
            ["name"] = "notes",
            ["content"] = "# Hello Memory",
        }))
        {
            Assert.True(memSave.RootElement.GetProperty("result").GetProperty("saved").GetBoolean());
            Assert.Equal("notes.md", memSave.RootElement.GetProperty("result").GetProperty("memory").GetProperty("name").GetString());
        }

        using (var memRead = await CallAsync(rt, "memory.read", new JsonObject { ["scope"] = "global", ["name"] = "notes.md" }))
        {
            Assert.Equal("# Hello Memory", memRead.RootElement.GetProperty("result").GetProperty("content").GetString());
        }

        using (var memBad = await CallAsync(rt, "memory.save", new JsonObject { ["scope"] = "global", ["name"] = "../evil", ["content"] = "x" }))
        {
            Assert.Equal(HostErrorCodes.MemoryError, memBad.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        using (var memClear = await CallAsync(rt, "memory.clear", new JsonObject { ["scope"] = "global" }))
        {
            Assert.Equal(1, memClear.RootElement.GetProperty("result").GetProperty("cleared").GetInt64());
        }

        // Skills save, read, setEnabled, deleteSkill alias
        string skillId;
        using (var skSave = await CallAsync(rt, "skills.save", new JsonObject
        {
            ["name"] = "deploy-helper",
            ["scope"] = "user",
            ["description"] = "Helps deploy services",
            ["body"] = "Run deploy script.",
        }))
        {
            var skills = skSave.RootElement.GetProperty("result").GetProperty("skills");
            Assert.Equal(1, skills.GetArrayLength());
            skillId = skills[0].GetProperty("id").GetString()!;
            Assert.StartsWith("glm:user:deploy-helper:", skillId);
        }

        using (var skRead = await CallAsync(rt, "skills.read", new JsonObject { ["skillId"] = skillId }))
        {
            Assert.Contains("Helps deploy services", skRead.RootElement.GetProperty("result").GetProperty("content").GetString());
        }

        using (var skDis = await CallAsync(rt, "skills.setEnabled", new JsonObject { ["skillId"] = skillId, ["enabled"] = false }))
        {
            Assert.False(skDis.RootElement.GetProperty("result").GetProperty("skills")[0].GetProperty("enabled").GetBoolean());
        }

        using (var skDel = await CallAsync(rt, "skills.deleteSkill", new JsonObject { ["skillId"] = skillId }))
        {
            Assert.Equal(0, skDel.RootElement.GetProperty("result").GetProperty("skills").GetArrayLength());
        }

        // Subagents list (built-ins), setBuiltInModelOverride, createAgent alias, setEnabled, deleteAgent alias
        using (var subOv = await CallAsync(rt, "subagents.setBuiltInModelOverride", new JsonObject
        {
            ["agentName"] = "Explore",
            ["modelSelection"] = new JsonObject { ["providerId"] = "p1", ["modelId"] = "m1" },
        }))
        {
            var explore = subOv.RootElement.GetProperty("result").GetProperty("agents").EnumerateArray()
                .First(a => a.GetProperty("name").GetString() == "Explore");
            Assert.Equal("m1", explore.GetProperty("modelSelection").GetProperty("modelId").GetString());
        }

        string customPath;
        string customId;
        using (var subSave = await CallAsync(rt, "subagents.createAgent", new JsonObject
        {
            ["scope"] = "user",
            ["config"] = new JsonObject
            {
                ["name"] = "code-reviewer",
                ["description"] = "Reviews PRs",
                ["systemPrompt"] = "Be concise.",
            },
        }))
        {
            var custom = subSave.RootElement.GetProperty("result").GetProperty("agents").EnumerateArray()
                .First(a => a.GetProperty("name").GetString() == "code-reviewer");
            customPath = custom.GetProperty("path").GetString()!;
            customId = custom.GetProperty("id").GetString()!;
        }

        using (var subDis = await CallAsync(rt, "subagents.setEnabled", new JsonObject { ["agentId"] = customId, ["enabled"] = false }))
        {
            var custom = subDis.RootElement.GetProperty("result").GetProperty("agents").EnumerateArray()
                .First(a => a.GetProperty("id").GetString() == customId);
            Assert.False(custom.GetProperty("enabled").GetBoolean());
        }

        using (var subDel = await CallAsync(rt, "subagents.deleteAgent", new JsonObject { ["filePath"] = customPath, ["agentId"] = customId }))
        {
            Assert.DoesNotContain(
                subDel.RootElement.GetProperty("result").GetProperty("agents").EnumerateArray(),
                a => a.GetProperty("name").GetString() == "code-reviewer");
        }
    }

    // ── 3. Plugins Overview Sandbox Annotation & Workflows Validation ───────────────────────────

    [Fact]
    public async Task PluginsAndWorkflows_ForwardAndAnnotateOverviewSandbox()
    {
        var factory = new StubFactory(ws => new StubAgent
        {
            WorkspacePath = ws,
            OnRequest = (method, p) => method switch
            {
                "plugins/overview" => Task.FromResult<JsonNode?>(new JsonObject { ["plugins"] = new JsonArray() }),
                "workflows/list" => Task.FromResult<JsonNode?>(new JsonObject { ["workflows"] = new JsonArray() }),
                _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            },
        });

        await using var rt = CreateRuntime(factory);

        using (var ov = await CallAsync(rt, "plugins.overview"))
        {
            var cap = ov.RootElement.GetProperty("result").GetProperty("capability");
            Assert.True(cap.GetProperty("supported").GetBoolean());
            Assert.False(cap.GetProperty("uiSandboxSupported").GetBoolean());
        }

        // plugins.configure requires options object
        using (var badCfg = await CallAsync(rt, "plugins.configure", new JsonObject { ["pluginId"] = "p1" }))
        {
            Assert.Equal(HostErrorCodes.InvalidParams, badCfg.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // workflows.runs clamps limit to 50
        using (await CallAsync(rt, "workflows.runs", new JsonObject { ["limit"] = 999 })) { }
        var runsReq = factory.Last!.Requests.Last(r => r.Method == "workflows/runs");
        Assert.Equal(50, runsReq.Params!["limit"]!.GetValue<long>());
    }

    // ── 4. Automation CRUD, Cron/ScheduleRule & Off-Peak Lifecycle ──────────────────────────────

    [Fact]
    public async Task AutomationAndOffPeak_CrudCronPauseResumeAndSupport()
    {
        var factory = new StubFactory(ws => new StubAgent
        {
            WorkspacePath = ws,
            OnCommand = env =>
            {
                if (env["type"]!.GetValue<string>() == "createSession")
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["status"] = "accepted",
                        ["result"] = new JsonObject { ["sessionId"] = "auto-sess-1" },
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject { ["status"] = "accepted" });
            },
        });

        await using var rt = CreateRuntime(factory);

        // Automation create, pause, resume, restart, runNow, delete
        string autoId;
        using (var createDoc = await CallAsync(rt, "automation.create", new JsonObject
        {
            ["title"] = "Daily Digest",
            ["prompt"] = "Summarize repo changes",
            ["cronExpr"] = "30 9 * * 1-5",
        }))
        {
            var a = createDoc.RootElement.GetProperty("result").GetProperty("automation");
            autoId = a.GetProperty("automationId").GetString()!;
            Assert.True(a.GetProperty("enabled").GetBoolean());
            Assert.True(a.GetProperty("nextRunAt").GetInt64() > 0);
        }

        using (var pauseDoc = await CallAsync(rt, "automation.pause", new JsonObject { ["automationId"] = autoId }))
        {
            Assert.False(pauseDoc.RootElement.GetProperty("result").GetProperty("automation").GetProperty("enabled").GetBoolean());
            Assert.Equal("paused", pauseDoc.RootElement.GetProperty("result").GetProperty("automation").GetProperty("lifecycleStatus").GetString());
        }

        using (var resumeDoc = await CallAsync(rt, "automation.resume", new JsonObject { ["automationId"] = autoId }))
        {
            Assert.True(resumeDoc.RootElement.GetProperty("result").GetProperty("automation").GetProperty("enabled").GetBoolean());
        }

        using (var runDoc = await CallAsync(rt, "automation.runNow", new JsonObject { ["automationId"] = autoId }))
        {
            Assert.Equal("queued", runDoc.RootElement.GetProperty("result").GetProperty("status").GetString());
        }

        // Invalid cron rejected with AUTOMATION_ERROR (-32140)
        using (var badCron = await CallAsync(rt, "automation.create", new JsonObject
        {
            ["title"] = "Bad",
            ["prompt"] = "x",
            ["cronExpr"] = "not a cron",
        }))
        {
            Assert.Equal(HostErrorCodes.AutomationError, badCron.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        using (var delDoc = await CallAsync(rt, "automation.delete", new JsonObject { ["automationId"] = autoId }))
        {
            Assert.True(delDoc.RootElement.GetProperty("result").GetProperty("deleted").GetBoolean());
        }

        // Off-peak: seed table, list, pause, resume, update, delete, support
        using (var supDoc = await CallAsync(rt, "offpeak.support"))
        {
            Assert.False(supDoc.RootElement.GetProperty("result").GetProperty("supported").GetBoolean());
            Assert.Equal("coding-plan-remote-unsupported", supDoc.RootElement.GetProperty("result").GetProperty("reason").GetString());
        }

        using (var conn = rt.Database.Open())
        using (var cmd = conn.CreateCommand())
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS off_peak_tasks (
                  off_peak_task_id TEXT PRIMARY KEY, title TEXT, prompt TEXT, permission_mode TEXT,
                  model TEXT, thought_level TEXT, model_selection TEXT, workspace_key TEXT, workspace_path TEXT,
                  session_id TEXT, status TEXT, queued_at INTEGER, ended_at INTEGER, schedulable INTEGER,
                  created_at INTEGER, updated_at INTEGER
                );
                INSERT INTO off_peak_tasks VALUES (
                  'op-1', 'Nightly Bench', 'Run bench', 'build', 'm1', NULL,
                  '{"providerId":"p1","modelId":"m1"}', $ws, $ws,
                  NULL, 'queued', $now, NULL, 1, $now, $now
                );
                """;
            cmd.Parameters.AddWithValue("$ws", _tempWorkspace);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }

        using (var opPause = await CallAsync(rt, "offpeak.pause", new JsonObject { ["offPeakTaskId"] = "op-1" }))
        {
            Assert.Equal("paused", opPause.RootElement.GetProperty("result").GetProperty("task").GetProperty("status").GetString());
        }

        using (var opUpd = await CallAsync(rt, "offpeak.update", new JsonObject
        {
            ["offPeakTaskId"] = "op-1",
            ["title"] = "Updated Bench",
        }))
        {
            Assert.Equal("Updated Bench", opUpd.RootElement.GetProperty("result").GetProperty("task").GetProperty("title").GetString());
        }

        using (var opRes = await CallAsync(rt, "offpeak.resume", new JsonObject { ["offPeakTaskId"] = "op-1" }))
        {
            Assert.Equal("queued", opRes.RootElement.GetProperty("result").GetProperty("task").GetProperty("status").GetString());
        }

        using (var opDel = await CallAsync(rt, "offpeak.delete", new JsonObject { ["offPeakTaskId"] = "op-1" }))
        {
            Assert.True(opDel.RootElement.GetProperty("result").GetProperty("deleted").GetBoolean());
        }
    }
}
