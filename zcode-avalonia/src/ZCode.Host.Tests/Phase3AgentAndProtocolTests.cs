using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Security;

namespace ZCode.Host.Tests;

public sealed class Phase3AgentAndProtocolTests : IDisposable
{
    private readonly string _tempHome;
    private readonly string _tempWorkspace;
    private readonly ZCodePaths _paths;

    public Phase3AgentAndProtocolTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), $"zcode-p3-home-{Guid.NewGuid():N}");
        _tempWorkspace = Path.Combine(_tempHome, "ws-alpha");
        Directory.CreateDirectory(_tempWorkspace);
        _paths = new ZCodePaths(_tempHome);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    // ── Fake Agent & Factory ────────────────────────────────────────────────────────────────────

    private sealed class FakeAgentClient : IAgentClient
    {
        public string ClientId { get; } = "fake-client-1";
        public string ConnectionId { get; } = "fake-conn-1";
        public string WorkspacePath { get; init; } = "/tmp/ws";
        public int? ProcessId { get; init; } = 42424;
        public bool IsAlive { get; set; } = true;
        public JsonNode? ModelSettings { get; set; }
        public int ShutdownCount { get; private set; }
        public List<(string Method, JsonObject? Params)> Requests { get; } = [];
        public List<JsonObject> Commands { get; } = [];
        public Func<string, JsonObject?, Task<JsonNode?>>? OnRequest { get; set; }
        public Func<JsonObject, Task<JsonNode?>>? OnCommand { get; set; }

        public event Action<AgentNotification>? NotificationReceived;
        public event Action<AgentServerRequest>? ServerRequestReceived;
        public event Action<int?, string>? Exited;

        public void EmitNotification(string method, JsonNode? p) =>
            NotificationReceived?.Invoke(new AgentNotification(method, p));

        public void EmitServerRequest(JsonNode? id, string method, JsonNode? p) =>
            ServerRequestReceived?.Invoke(new AgentServerRequest(id, method, p));

        public void EmitExited(int? code, string status)
        {
            IsAlive = false;
            Exited?.Invoke(code, status);
        }

        public async Task<JsonNode?> RequestAsync(string method, JsonObject? parameters, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            Requests.Add((method, parameters is null ? null : (JsonObject)parameters.DeepClone()));
            if (OnRequest is not null)
                return await OnRequest(method, parameters).ConfigureAwait(false);
            return new JsonObject();
        }

        public async Task<JsonNode?> SendCommandAsync(JsonObject envelope, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            Commands.Add((JsonObject)envelope.DeepClone());
            if (OnCommand is not null)
                return await OnCommand(envelope).ConfigureAwait(false);
            return new JsonObject { ["status"] = "accepted", ["commandId"] = envelope["commandId"]?.DeepClone() };
        }

        public async Task<JsonNode?> SubscribeAsync(string topic, JsonObject? extra = null, CancellationToken ct = default)
        {
            var p = extra is not null ? (JsonObject)extra.DeepClone() : new JsonObject();
            p["topic"] = topic;
            return await RequestAsync("v4/conversation/subscribe", p, ct: ct).ConfigureAwait(false);
        }

        public Task UnsubscribeAsync(string topic, string subscriptionId, CancellationToken ct = default) =>
            RequestAsync("v4/conversation/unsubscribe", new JsonObject { ["topic"] = topic, ["subscriptionId"] = subscriptionId }, ct: ct);

        public Task ShutdownAsync(TimeSpan grace, CancellationToken ct = default)
        {
            ShutdownCount++;
            IsAlive = false;
            return Task.CompletedTask;
        }

        public double? SampleRssMb() => 42.5;

        public ValueTask DisposeAsync() => new(ShutdownAsync(TimeSpan.Zero));
    }

    private sealed class FakeAgentFactory : IAgentFactory
    {
        private readonly Func<string, FakeAgentClient> _builder;
        public List<FakeAgentClient> Spawned { get; } = [];

        public FakeAgentFactory(Func<string, FakeAgentClient> builder) => _builder = builder;

        public Task<IAgentClient> SpawnAsync(string workspacePath, CancellationToken ct = default)
        {
            var agent = _builder(workspacePath);
            Spawned.Add(agent);
            return Task.FromResult<IAgentClient>(agent);
        }
    }

    private async Task<JsonDocument> CallRpcAsync(InProcessHostRuntime rt, string method, JsonObject? parameters = null)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = method,
            ["params"] = parameters ?? new JsonObject(),
        };
        var frame = Encoding.UTF8.GetBytes(req.ToJsonString());
        var resp = await rt.Dispatcher.DispatchFrameAsync(frame, CancellationToken.None);
        Assert.NotNull(resp);
        return JsonDocument.Parse(resp!);
    }

    // ── 1. CAS Retry & Humanize Tests ───────────────────────────────────────────────────────────

    [Fact]
    public async Task CasCommandRunner_RetriesStaleRevisionWithNewCommandIdAndRevisionAtDecision()
    {
        int attempt = 0;
        var seenRevisions = new List<long>();
        var seenCommandIds = new HashSet<string>(StringComparer.Ordinal);

        var agent = new FakeAgentClient
        {
            OnCommand = env =>
            {
                attempt++;
                seenRevisions.Add(env["baseRevision"]!.GetValue<long>());
                seenCommandIds.Add(env["commandId"]!.GetValue<string>());

                if (attempt == 1)
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["status"] = "stale",
                        ["reasonCode"] = "proto.staleRevision",
                        ["revisionAtDecision"] = 7,
                    });
                }
                if (attempt == 2)
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["status"] = "rejected",
                        ["reasonCode"] = "proto.staleRevision",
                        ["revisionAtDecision"] = 11,
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["status"] = "accepted",
                    ["commandId"] = env["commandId"]!.DeepClone(),
                });
            },
        };

        var env = CasCommandRunner.BuildEnvelope(agent, "sess-1", "switchModelConfig", new JsonObject(), _tempWorkspace);
        var ack = await CasCommandRunner.SendCasAsync(agent, env, baseRevision: 3);

        Assert.Equal("accepted", ack?["status"]?.GetValue<string>());
        Assert.Equal([3L, 7L, 11L], seenRevisions);
        Assert.Equal(3, seenCommandIds.Count);
    }

    [Fact]
    public async Task CasCommandRunner_FailsAfterFourStaleRetriesAndFlattensZodErrors()
    {
        int attempts = 0;
        var agent = new FakeAgentClient
        {
            OnCommand = _ =>
            {
                attempts++;
                return Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["status"] = "stale",
                    ["reasonCode"] = "proto.staleRevision",
                    ["revisionAtDecision"] = attempts * 2,
                    ["message"] = """[{"path":["payload","model"],"message":"Required"}]""",
                });
            },
        };

        var env = CasCommandRunner.BuildEnvelope(agent, "sess-1", "switchModelConfig", new JsonObject(), _tempWorkspace);
        var ex = await Assert.ThrowsAsync<HostRpcException>(() => CasCommandRunner.SendCasAsync(agent, env, 0));

        Assert.Equal(5, attempts); // 1 initial + 4 retries
        Assert.Equal(HostErrorCodes.AgentRejected, ex.Code);
        Assert.Contains("payload.model: Required", ex.Message);
    }

    [Fact]
    public async Task CasCommandRunner_RetriesTransientRuntimeGuard()
    {
        int attempts = 0;
        var agent = new FakeAgentClient
        {
            OnCommand = _ =>
            {
                attempts++;
                if (attempts < 3)
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["status"] = "rejected",
                        ["reasonCode"] = "guard.runtimeInitializing",
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject { ["status"] = "accepted" });
            },
        };

        var env = CasCommandRunner.BuildEnvelope(agent, "sess-1", "sendText", new JsonObject { ["text"] = "hi" }, _tempWorkspace);
        var ack = await CasCommandRunner.SendWithRetryAsync(
            agent, env, transientDeadline: TimeSpan.FromSeconds(5), initialBackoff: TimeSpan.FromMilliseconds(10));

        Assert.Equal(3, attempts);
        Assert.Equal("accepted", ack?["status"]?.GetValue<string>());
    }

    // ── 2. V4 Transcript Separation, HasMoreBefore & Null-Safe Seq ──────────────────────────────

    [Fact]
    public void V4ProtocolTranslator_SeparatesReasoningPartIdAndDropsSeparators()
    {
        var rows = new JsonArray
        {
            (JsonNode)new JsonObject { ["rowId"] = 1, ["kind"] = "turnHeader", ["entityId"] = "turn-1" },
            (JsonNode)new JsonObject { ["rowId"] = 2, ["kind"] = "userInput", ["entityId"] = "u-1", ["text"] = "hello" },
            (JsonNode)new JsonObject { ["rowId"] = 3, ["kind"] = "reasoning", ["entityId"] = "a-1", ["text"] = "thinking..." },
            (JsonNode)new JsonObject { ["rowId"] = 4, ["kind"] = "assistantText", ["entityId"] = "a-1", ["text"] = "answer" },
            (JsonNode)new JsonObject { ["rowId"] = 0, ["kind"] = "reasoning", ["entityId"] = "a-0", ["text"] = "zero row" },
            (JsonNode)new JsonObject { ["rowId"] = 5, ["kind"] = "timelineMarker", ["entityId"] = "m-1" },
            (JsonNode)new JsonObject { ["rowId"] = 6, ["kind"] = "hookInvocation", ["entityId"] = "h-1" },
        };

        var (items, start, count, totalRows) = V4ProtocolTranslator.TransformTranscriptItems(rows);

        Assert.Equal(4, count);
        Assert.Equal(2, start);
        Assert.Equal(7, totalRows);

        Assert.Equal("u-1", items[0]!["partId"]!.GetValue<string>());
        Assert.Equal("a-1:reasoning:3", items[1]!["partId"]!.GetValue<string>());
        Assert.Equal("reasoning", items[1]!["kind"]!.GetValue<string>());
        Assert.Equal("a-1", items[2]!["partId"]!.GetValue<string>());
        Assert.Equal("text", items[2]!["kind"]!.GetValue<string>());
        Assert.Equal("a-0:reasoning", items[3]!["partId"]!.GetValue<string>());
    }

    [Fact]
    public async Task V4ProtocolTranslator_NullSafeFromSeqToSeqAndAccurateHasMoreBefore()
    {
        var factory = new FakeAgentFactory(ws => new FakeAgentClient
        {
            WorkspacePath = ws,
            OnRequest = (method, _) =>
            {
                if (method == "v4/conversation/rowsRange")
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["rows"] = new JsonArray
                        {
                            (JsonNode)new JsonObject { ["rowId"] = 1, ["kind"] = "userInput", ["entityId"] = "u-1", ["text"] = "hi" },
                            (JsonNode)new JsonObject { ["rowId"] = 2, ["kind"] = "assistantText", ["entityId"] = "a-1", ["text"] = "hello" },
                        },
                        ["hasMore"] = false,
                        ["atSeq"] = 2,
                        ["atRevision"] = 1,
                        ["atLogEpoch"] = "ep-1",
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject());
            },
        });

        await using var rt = InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: _tempWorkspace,
            agentFactory: factory,
            supervisorOptions: new AgentSupervisorOptions { EnableReaper = false });

        var emittedFrames = new ConcurrentQueue<string>();
        using var sub = rt.EventBus.Subscribe(bytes => emittedFrames.Enqueue(Encoding.UTF8.GetString(bytes)));

        using var rowsDoc = await CallRpcAsync(rt, "session.rowsRange", new JsonObject { ["sessionId"] = "s-1", ["workspacePath"] = _tempWorkspace });
        var result = rowsDoc.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("hasMoreBefore").GetBoolean());
        Assert.Equal(2, result.GetProperty("items").GetArrayLength());

        // Emit conversation frame with null fromSeq/toSeq
        var agent = factory.Spawned[0];
        agent.EmitNotification("v4/conversation/frame", new JsonObject
        {
            ["topic"] = "conversation/s-1",
            ["frame"] = new JsonObject
            {
                ["fromSeq"] = null,
                ["toSeq"] = null,
                ["payload"] = new JsonObject
                {
                    ["kind"] = "delta",
                    ["deltas"] = new JsonArray(),
                },
            },
        });

        var frameJson = emittedFrames.FirstOrDefault(f => f.Contains("evt.session.frame", StringComparison.Ordinal));
        Assert.NotNull(frameJson);
        using var fDoc = JsonDocument.Parse(frameJson!);
        var p = fDoc.RootElement.GetProperty("params");
        Assert.Equal(0, p.GetProperty("fromSeq").GetInt64());
        Assert.Equal(0, p.GetProperty("toSeq").GetInt64());
    }

    // ── 3. Per-Session Model Tracking & Draft Rename Persistence ────────────────────────────────

    [Fact]
    public async Task SessionModelsPersistAcrossSendAndDraftRenamePersistsToHostDb()
    {
        var modelSettings = JsonNode.Parse("""
        {
          "available": [
            {
              "providerId": "prov-a",
              "providerName": "Provider A",
              "enabled": true,
              "models": [
                { "modelId": "default-m", "displayName": "Default M", "selectable": true }
              ]
            },
            {
              "providerId": "prov-b",
              "providerName": "Provider B",
              "enabled": true,
              "models": [
                {
                  "modelId": "smart-m",
                  "displayName": "Smart M",
                  "selectable": true,
                  "optionSpecs": { "reasoningLevel": { "values": ["low", "medium", "high"] } }
                }
              ]
            }
          ],
          "current": { "providerId": "prov-a", "modelId": "default-m" }
        }
        """);

        bool renameFound = false;
        var factory = new FakeAgentFactory(ws => new FakeAgentClient
        {
            WorkspacePath = ws,
            ModelSettings = modelSettings,
            OnCommand = env =>
            {
                var type = env["type"]!.GetValue<string>();
                if (type == "createSession")
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["status"] = "accepted",
                        ["result"] = new JsonObject { ["sessionId"] = "sess-draft-1" },
                    });
                }
                if (type == "renameSession" && !renameFound)
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["status"] = "rejected",
                        ["reasonCode"] = "session.notFound",
                        ["message"] = "session not found",
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["status"] = "accepted",
                    ["commandId"] = env["commandId"]!.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["input"] = new JsonObject { ["inputId"] = "turn-1", ["messageId"] = "msg-1" },
                    },
                });
            },
        });

        await using var rt = InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: _tempWorkspace,
            agentFactory: factory,
            supervisorOptions: new AgentSupervisorOptions { EnableReaper = false });

        using (var createDoc = await CallRpcAsync(rt, "session.create", new JsonObject { ["workspacePath"] = _tempWorkspace }))
        {
            Assert.Equal("sess-draft-1", createDoc.RootElement.GetProperty("result").GetProperty("sessionId").GetString());
        }

        // Draft rename before first turn -> deferred + persisted to hostdb
        using (var renameDoc = await CallRpcAsync(rt, "session.set", new JsonObject
        {
            ["sessionId"] = "sess-draft-1",
            ["title"] = "My Draft Title",
        }))
        {
            var r = renameDoc.RootElement.GetProperty("result");
            Assert.Equal("My Draft Title", r.GetProperty("title").GetString());
            Assert.Equal("deferred", r.GetProperty("ack").GetProperty("status").GetString());
        }

        var taskMeta = rt.Database.GetTaskMeta("sess-draft-1");
        Assert.NotNull(taskMeta);
        Assert.Equal("My Draft Title", taskMeta!.Title);

        // Switch session model -> resolves highest reasoningLevel ("high")
        using (var selDoc = await CallRpcAsync(rt, "model.select", new JsonObject
        {
            ["sessionId"] = "sess-draft-1",
            ["providerId"] = "prov-b",
            ["modelId"] = "smart-m",
        }))
        {
            var r = selDoc.RootElement.GetProperty("result");
            Assert.Equal("high", r.GetProperty("thoughtLevel").GetString());
        }

        // model.list(sessionId) reflects per-session effectiveSelection
        using (var listDoc = await CallRpcAsync(rt, "model.list", new JsonObject { ["sessionId"] = "sess-draft-1" }))
        {
            var eff = listDoc.RootElement.GetProperty("result").GetProperty("view").GetProperty("effectiveSelection");
            Assert.Equal("prov-b", eff.GetProperty("providerId").GetString());
            Assert.Equal("smart-m", eff.GetProperty("modelId").GetString());
        }

        // session.send without modelSelection uses prov-b/smart-m (not default prov-a/default-m)
        renameFound = true;
        using (var sendDoc = await CallRpcAsync(rt, "session.send", new JsonObject
        {
            ["sessionId"] = "sess-draft-1",
            ["text"] = "hello world",
        }))
        {
            Assert.True(sendDoc.RootElement.GetProperty("result").GetProperty("accepted").GetBoolean());
        }

        var sendCmd = factory.Spawned[0].Commands.Last(c => c["type"]!.GetValue<string>() == "sendText");
        Assert.Equal("prov-b", sendCmd["payload"]!["modelSelection"]!["providerId"]!.GetValue<string>());
        Assert.Equal("smart-m", sendCmd["payload"]!["modelSelection"]!["modelId"]!.GetValue<string>());
    }

    // ── 4. Supervisor Idle Reap, Interaction Hold & Resubscribe Replay ──────────────────────────

    [Fact]
    public async Task Supervisor_RespectsInteractionHoldReapsIdleAndResubscribesOnRespawn()
    {
        var factory = new FakeAgentFactory(ws => new FakeAgentClient
        {
            WorkspacePath = ws,
            OnRequest = (method, p) =>
            {
                if (method == "v4/conversation/subscribe")
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["subscriptionId"] = "agent-sub-1",
                        ["mode"] = "snapshot",
                        ["logEpoch"] = "ep-1",
                        ["snapshot"] = new JsonObject { ["rows"] = new JsonArray() },
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject());
            },
        });

        await using var rt = InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: _tempWorkspace,
            agentFactory: factory,
            supervisorOptions: new AgentSupervisorOptions
            {
                EnableReaper = false,
                IdleTtl = TimeSpan.FromSeconds(10),
                MinAge = TimeSpan.FromSeconds(5),
            });

        var events = new ConcurrentQueue<string>();
        using var evSub = rt.EventBus.Subscribe(b => events.Enqueue(Encoding.UTF8.GetString(b)));

        using (await CallRpcAsync(rt, "session.subscribe", new JsonObject { ["sessionId"] = "s-reap", ["workspacePath"] = _tempWorkspace })) { }
        Assert.Single(factory.Spawned);
        var firstAgent = factory.Spawned[0];

        // Server requests permission -> blocks idle reap
        firstAgent.EmitServerRequest(JsonValue.Create(99), "interaction/requestPermission", new JsonObject
        {
            ["interactionId"] = "int-1",
            ["sessionId"] = "s-reap",
            ["toolName"] = "Bash",
        });

        Assert.Contains(events, e => e.Contains("evt.interaction.requested", StringComparison.Ordinal));

        var future = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(2);
        Assert.Equal(0, await rt.AgentSupervisor.ReapIdleOnceAsync(future));
        Assert.True(firstAgent.IsAlive);

        // Resolve interaction -> unblocks idle reap
        using (var resDoc = await CallRpcAsync(rt, "interaction.resolve", new JsonObject
        {
            ["interactionId"] = "int-1",
            ["optionId"] = "allow_once",
        }))
        {
            Assert.True(resDoc.RootElement.GetProperty("result").GetProperty("accepted").GetBoolean());
        }

        Assert.Equal(1, await rt.AgentSupervisor.ReapIdleOnceAsync(future));
        Assert.False(firstAgent.IsAlive);
        Assert.Equal(1, firstAgent.ShutdownCount);

        // Next call lazily respawns and resubscribes s-reap, emitting inline snapshot evt.session.frame
        events.Clear();
        using (await CallRpcAsync(rt, "session.list")) { }
        Assert.Equal(2, factory.Spawned.Count);
        Assert.Contains(factory.Spawned[1].Requests, r => r.Method == "v4/conversation/subscribe");
        Assert.Contains(events, e => e.Contains("evt.session.frame", StringComparison.Ordinal));
    }

    // ── 5. Attachment Chunked Upload, Workspace, Trust, Goal, Provider, Project Purge ───────────

    [Fact]
    public async Task Phase3Handlers_AttachmentTrustGoalWorkspaceProviderAndProjectPurgeWork()
    {
        var factory = new FakeAgentFactory(ws => new FakeAgentClient
        {
            WorkspacePath = ws,
            OnRequest = (method, p) => method switch
            {
                "v4/attachment/begin" => Task.FromResult<JsonNode?>(new JsonObject { ["state"] = "open", ["nextChunkIndex"] = 0 }),
                "v4/attachment/chunk" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["nextChunkIndex"] = p!["chunkIndex"]!.GetValue<int>() + 1,
                }),
                "v4/attachment/commit" => Task.FromResult<JsonNode?>(new JsonObject { ["ref"] = "att://ref-1" }),
                "workspace/updateDynamicWorkflowPolicy" => Task.FromResult<JsonNode?>(new JsonObject { ["workspace"] = ws }),
                "workspace/hooks/trustGrant" => Task.FromResult<JsonNode?>(new JsonObject { ["accepted"] = true }),
                "session/goal" => Task.FromResult<JsonNode?>(new JsonObject { ["response"] = new JsonObject { ["ok"] = true } }),
                "v4/conversation/inputPrediction" => Task.FromResult<JsonNode?>(new JsonObject { ["decision"] = "show", ["candidates"] = new JsonArray() }),
                "provider/testModelConnectivity" => Task.FromResult<JsonNode?>(new JsonObject { ["success"] = true, ["message"] = "ok" }),
                "v4/storage/sessionData/measure" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["sessions"] = new JsonArray(),
                    ["directories"] = new JsonArray(),
                }),
                "v4/storage/sessionData/purge" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["deleted"] = new JsonArray(),
                    ["memory"] = new JsonArray(),
                }),
                _ => Task.FromResult<JsonNode?>(new JsonObject()),
            },
        });

        await using var rt = InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: _tempWorkspace,
            agentFactory: factory,
            supervisorOptions: new AgentSupervisorOptions { EnableReaper = false });

        // Attachment upload (multi-chunk: 400 KiB > 384 KiB)
        var payloadBytes = new byte[400 * 1024];
        RandomNumberGenerator.Fill(payloadBytes);
        using (var upDoc = await CallRpcAsync(rt, "attachment.upload", new JsonObject
        {
            ["sessionId"] = "s-1",
            ["workspacePath"] = _tempWorkspace,
            ["fileName"] = "blob.bin",
            ["contentBase64"] = Convert.ToBase64String(payloadBytes),
        }))
        {
            var r = upDoc.RootElement.GetProperty("result");
            Assert.Equal("att://ref-1", r.GetProperty("ref").GetString());
            Assert.Equal(2, r.GetProperty("chunks").GetInt32());
        }

        // Trust grant with 64-hex sha256
        var hex64 = new string('a', 64);
        using (var trustDoc = await CallRpcAsync(rt, "workspace.hooksTrustGrant", new JsonObject
        {
            ["bundleDigest"] = hex64,
            ["hookDeclarationDigest"] = hex64,
        }))
        {
            Assert.True(trustDoc.RootElement.GetProperty("result").GetProperty("accepted").GetBoolean());
        }

        // Invalid digest rejected with -32602
        using (var badTrust = await CallRpcAsync(rt, "workspace.hooksTrustGrant", new JsonObject
        {
            ["bundleDigest"] = "not-a-digest",
            ["hookDeclarationDigest"] = hex64,
        }))
        {
            Assert.Equal(HostErrorCodes.InvalidParams, badTrust.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Goal & inputPrediction
        using (var goalDoc = await CallRpcAsync(rt, "session.goal", new JsonObject
        {
            ["sessionId"] = "s-1",
            ["workspacePath"] = _tempWorkspace,
            ["action"] = "set",
            ["objective"] = "Ship Phase 3",
        }))
        {
            Assert.True(goalDoc.RootElement.GetProperty("result").GetProperty("response").GetProperty("ok").GetBoolean());
        }

        using (var predDoc = await CallRpcAsync(rt, "session.inputPrediction", new JsonObject
        {
            ["sessionId"] = "s-1",
            ["workspacePath"] = _tempWorkspace,
            ["revision"] = 5,
            ["draft"] = "git ",
        }))
        {
            Assert.Equal("show", predDoc.RootElement.GetProperty("result").GetProperty("decision").GetString());
        }

        // Provider save + testConnectivity
        using (await CallRpcAsync(rt, "provider.save", new JsonObject
        {
            ["providerId"] = "test-prov",
            ["providerName"] = "Test Prov",
            ["baseUrl"] = "https://example.invalid/v1",
            ["apiType"] = "openai-chat-completions",
            ["apiKey"] = "unit-test-token-value",
            ["models"] = new JsonArray
            {
                (JsonNode)new JsonObject { ["modelId"] = "m-1", ["displayName"] = "M1", ["enabled"] = true },
            },
        })) { }

        using (var connDoc = await CallRpcAsync(rt, "provider.testConnectivity", new JsonObject
        {
            ["providerId"] = "test-prov",
        }))
        {
            Assert.True(connDoc.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
        }

        // Project measure + soft-delete + purgeData with local checkpoint bytes
        var projDir = Path.Combine(_tempHome, "proj-purge");
        Directory.CreateDirectory(projDir);
        string projId;
        using (var pCreate = await CallRpcAsync(rt, "project.create", new JsonObject
        {
            ["name"] = "PurgeMe",
            ["roots"] = new JsonArray { (JsonNode)JsonValue.Create(projDir)! },
        }))
        {
            projId = pCreate.RootElement.GetProperty("result").GetProperty("id").GetString()!;
        }

        var hash12 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projDir))).ToLowerInvariant()[..12];
        var cpDir = Path.Combine(_paths.CheckpointsDir, hash12);
        Directory.CreateDirectory(cpDir);
        await File.WriteAllBytesAsync(Path.Combine(cpDir, "snap.bin"), new byte[1234]);

        using (var measDoc = await CallRpcAsync(rt, "project.measure", new JsonObject
        {
            ["ids"] = new JsonArray { (JsonNode)JsonValue.Create(projId)! },
        }))
        {
            var entry = measDoc.RootElement.GetProperty("result").GetProperty("projects")[0];
            Assert.Equal(1234, entry.GetProperty("checkpointBytes").GetInt64());
        }

        using (await CallRpcAsync(rt, "project.delete", new JsonObject { ["id"] = projId })) { }

        using (var purgeDoc = await CallRpcAsync(rt, "project.purgeData", new JsonObject { ["projectId"] = projId }))
        {
            var r = purgeDoc.RootElement.GetProperty("result");
            Assert.False(r.GetProperty("skipped").GetBoolean());
            Assert.Equal(1234, r.GetProperty("freedBytes").GetInt64());
        }

        Assert.False(Directory.Exists(cpDir));
        Assert.Null(rt.Database.GetProject(projId));
    }

    // ── 6. Real Node Process Stdio NDJSON + CredentialCipher Bidirectional Bridge ───────────────

    [Fact]
    public async Task AgentProcess_RealNodeStdioRoundTripAndCredentialCipherBridge()
    {
        var nodeExe = FindNodeExecutable();
        if (nodeExe is null)
            return; // Skip gracefully if node is absent

        var scriptPath = Path.Combine(_tempHome, "mock-agent.cjs");
        await File.WriteAllTextAsync(scriptPath, """
            const readline = require('readline');
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            const send = (obj) => process.stdout.write(JSON.stringify(obj) + '\n');
            const pending = new Map();
            let nextServerId = 9000;

            const callHost = (method, params) => new Promise((resolve, reject) => {
              const id = nextServerId++;
              pending.set(id, { resolve, reject });
              send({ id, method, params });
            });

            send({ method: 'startup/storageState', params: { phase: 'ready' } });

            rl.on('line', async (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.id && !msg.method) {
                const p = pending.get(msg.id);
                if (p) {
                  pending.delete(msg.id);
                  if (msg.error) p.reject(new Error(msg.error.message));
                  else p.resolve(msg.result);
                }
                return;
              }
              if (msg.method === 'runtime/capabilities') {
                send({ id: msg.id, result: { protocol: 'v4' } });
              } else if (msg.method === 'test/cipherRoundTrip') {
                const enc = await callHost('interaction/requestCredentialCipher', {
                  operation: 'encrypt',
                  value: msg.params.plain
                });
                const dec = await callHost('interaction/requestCredentialCipher', {
                  operation: 'decrypt',
                  value: enc.value
                });
                send({ id: msg.id, result: { ok: enc.ok && dec.ok, cipher: enc.value, plain: dec.value } });
              } else {
                send({ id: msg.id, result: { echo: msg.method } });
              }
            });
            """);

        var creds = CredentialStore.Resolve(_paths);
        var discovered = new DiscoveredAgent(scriptPath, AgentEntryKind.NodeBundle, NodeExecutable: nodeExe);

        await using var agent = await AgentProcess.SpawnAsync(
            _paths, creds, _tempWorkspace, discoveredOverride: discovered, skipBootstrapProbe: true);

        Assert.True(agent.IsAlive);
        int pid = agent.ProcessId!.Value;

        var res = await agent.RequestAsync("test/cipherRoundTrip", new JsonObject { ["plain"] = "phase3-secret-roundtrip" });
        Assert.True(res?["ok"]?.GetValue<bool>() ?? false);
        Assert.StartsWith("enc:v2:", res?["cipher"]?.GetValue<string>() ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("phase3-secret-roundtrip", res?["plain"]?.GetValue<string>());

        await agent.ShutdownAsync(TimeSpan.FromMilliseconds(500));
        Assert.False(agent.IsAlive);

        // Verify 0 orphan process
        await Task.Delay(100);
        bool stillRunning = false;
        try
        {
            using var p = Process.GetProcessById(pid);
            stillRunning = !p.HasExited;
        }
        catch
        {
            stillRunning = false;
        }
        Assert.False(stillRunning);
    }

    private static string? FindNodeExecutable()
    {
        var candidates = OperatingSystem.IsWindows()
            ? new[] { "node.exe", "node" }
            : new[] { "node", "/usr/bin/node", "/usr/local/bin/node" };

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in candidates)
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    // ── 7. P0 #1: Authoritative Session-to-Workspace Routing ────────────────────────────────────

    [Theory]
    [InlineData(AgentPoolMode.Shared)]
    [InlineData(AgentPoolMode.PerWorkspace)]
    public async Task SessionRouting_FollowsBoundWorkspaceAndSupportsInterleavingAndRestart(AgentPoolMode poolMode)
    {
        var wsA = Path.Combine(_tempHome, "ws-route-a");
        var wsB = Path.Combine(_tempHome, "ws-route-b");
        Directory.CreateDirectory(wsA);
        Directory.CreateDirectory(wsB);

        var spawnedByWs = new ConcurrentDictionary<string, FakeAgentClient>(StringComparer.OrdinalIgnoreCase);
        var factory = new FakeAgentFactory(ws =>
        {
            var agent = new FakeAgentClient
            {
                WorkspacePath = ws,
                OnRequest = (method, p) =>
                {
                    if (method == "v4/conversation/subscribe")
                        return Task.FromResult<JsonNode?>(new JsonObject { ["subscriptionId"] = $"sub-{Path.GetFileName(ws)}", ["mode"] = "snapshot", ["logEpoch"] = "e1" });
                    if (method == "v4/conversation/rowsRange")
                        return Task.FromResult<JsonNode?>(new JsonObject { ["rows"] = new JsonArray(), ["hasMoreBefore"] = false });
                    return Task.FromResult<JsonNode?>(new JsonObject());
                },
                OnCommand = env =>
                {
                    var cmdType = env["type"]?.GetValue<string>();
                    if (cmdType == "createSession")
                    {
                        var sid = env["payload"]?["sessionId"]?.GetValue<string>() ?? $"sess-{Guid.NewGuid():N}";
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["status"] = "accepted",
                            ["commandId"] = env["commandId"]?.DeepClone(),
                            ["result"] = new JsonObject { ["sessionId"] = sid },
                        });
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["status"] = "accepted",
                        ["commandId"] = env["commandId"]?.DeepClone(),
                    });
                },
            };
            spawnedByWs[ws] = agent;
            return agent;
        });

        await using (var rt = InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: wsA,
            agentFactory: factory,
            supervisorOptions: new AgentSupervisorOptions { Mode = poolMode, EnableReaper = false }))
        {
            // Create session A in wsA and session B in wsB
            using (var cA = await CallRpcAsync(rt, "session.create", new JsonObject { ["sessionId"] = "sess-a", ["workspacePath"] = wsA }))
                Assert.Equal(wsA, cA.RootElement.GetProperty("result").GetProperty("workspacePath").GetString());
            using (var cB = await CallRpcAsync(rt, "session.create", new JsonObject { ["sessionId"] = "sess-b", ["workspacePath"] = wsB }))
                Assert.Equal(wsB, cB.RootElement.GetProperty("result").GetProperty("workspacePath").GetString());

            // Clear logs to assert subsequent session-only calls (no workspacePath param)
            foreach (var a in spawnedByWs.Values)
            {
                a.Requests.Clear();
                a.Commands.Clear();
            }

            // Interleave A -> B -> A using only sessionId
            using (await CallRpcAsync(rt, "session.subscribe", new JsonObject { ["sessionId"] = "sess-b" })) { }
            using (await CallRpcAsync(rt, "session.rowsRange", new JsonObject { ["sessionId"] = "sess-b" })) { }
            using (await CallRpcAsync(rt, "session.send", new JsonObject { ["sessionId"] = "sess-b", ["text"] = "hello B" })) { }
            using (await CallRpcAsync(rt, "session.interrupt", new JsonObject { ["sessionId"] = "sess-b" })) { }

            using (await CallRpcAsync(rt, "session.send", new JsonObject { ["sessionId"] = "sess-a", ["text"] = "hello A" })) { }
            using (await CallRpcAsync(rt, "session.send", new JsonObject { ["sessionId"] = "sess-b", ["text"] = "hello B2" })) { }

            if (poolMode == AgentPoolMode.Shared)
            {
                var shared = factory.Spawned[0];
                var rowsReq = shared.Requests.Single(r => r.Method == "v4/conversation/rowsRange");
                Assert.Equal(wsB, rowsReq.Params?["workspace"]?["workspacePath"]?.GetValue<string>());

                var sendsB = shared.Commands.Where(c => c["sessionId"]?.GetValue<string>() == "sess-b" && c["type"]?.GetValue<string>() == "sendText").ToList();
                Assert.Equal(2, sendsB.Count);
                Assert.All(sendsB, c => Assert.Equal(wsB, c["workspace"]?["workspacePath"]?.GetValue<string>()));

                var sendsA = shared.Commands.Where(c => c["sessionId"]?.GetValue<string>() == "sess-a" && c["type"]?.GetValue<string>() == "sendText").ToList();
                Assert.Single(sendsA);
                Assert.Equal(wsA, sendsA[0]["workspace"]?["workspacePath"]?.GetValue<string>());

                var stopB = shared.Commands.Single(c => c["sessionId"]?.GetValue<string>() == "sess-b" && c["type"]?.GetValue<string>() == "stop");
                Assert.Equal(wsB, stopB["workspace"]?["workspacePath"]?.GetValue<string>());
            }
            else
            {
                // PerWorkspace: check the LATEST spawned agent for B and A received the exact workspacePath
                var agentsB = factory.Spawned.Where(a => a.WorkspacePath == wsB).ToList();
                Assert.Contains(agentsB.SelectMany(a => a.Requests), r => r.Method == "v4/conversation/subscribe");
                Assert.Contains(agentsB.SelectMany(a => a.Requests), r => r.Method == "v4/conversation/rowsRange" && r.Params?["workspace"]?["workspacePath"]?.GetValue<string>() == wsB);
                Assert.Contains(agentsB.SelectMany(a => a.Commands), c => c["type"]?.GetValue<string>() == "sendText" && c["sessionId"]?.GetValue<string>() == "sess-b" && c["workspace"]?["workspacePath"]?.GetValue<string>() == wsB);
                Assert.Contains(agentsB.SelectMany(a => a.Commands), c => c["type"]?.GetValue<string>() == "stop" && c["sessionId"]?.GetValue<string>() == "sess-b" && c["workspace"]?["workspacePath"]?.GetValue<string>() == wsB);

                var agentsA = factory.Spawned.Where(a => a.WorkspacePath == wsA).ToList();
                Assert.Contains(agentsA.SelectMany(a => a.Commands), c => c["type"]?.GetValue<string>() == "sendText" && c["sessionId"]?.GetValue<string>() == "sess-a" && c["workspace"]?["workspacePath"]?.GetValue<string>() == wsA);
            }

            // Explicit conflicting workspacePath must throw RPC error without hitting agent
            var beforeCount = factory.Spawned.Sum(a => a.Commands.Count);
            using (var conflictDoc = await CallRpcAsync(rt, "session.send", new JsonObject { ["sessionId"] = "sess-b", ["workspacePath"] = wsA, ["text"] = "wrong" }))
            {
                Assert.True(conflictDoc.RootElement.TryGetProperty("error", out var err));
                Assert.Equal(HostErrorCodes.InvalidParams, err.GetProperty("code").GetInt32());
                Assert.Contains("conflict", err.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
            }
            Assert.Equal(beforeCount, factory.Spawned.Sum(a => a.Commands.Count));

            // Unknown session without workspacePath must throw clear RPC error (never fall back to wsA)
            using (var unknownDoc = await CallRpcAsync(rt, "session.send", new JsonObject { ["sessionId"] = "sess-unknown", ["text"] = "oops" }))
            {
                Assert.True(unknownDoc.RootElement.TryGetProperty("error", out var err));
                Assert.Equal(HostErrorCodes.InvalidParams, err.GetProperty("code").GetInt32());
                Assert.Contains("unbound", err.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
            }
        }

        // Host restart recovery: fresh runtime launched in wsA against same HostDatabase must still route sess-b -> wsB
        spawnedByWs.Clear();
        factory.Spawned.Clear();
        await using (var rt2 = InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: wsA,
            agentFactory: factory,
            supervisorOptions: new AgentSupervisorOptions { Mode = poolMode, EnableReaper = false }))
        {
            using (await CallRpcAsync(rt2, "session.send", new JsonObject { ["sessionId"] = "sess-b", ["text"] = "after restart" })) { }

            var targetAgent = poolMode == AgentPoolMode.Shared ? factory.Spawned[0] : spawnedByWs[wsB];
            var cmd = Assert.Single(targetAgent.Commands, c => c["type"]?.GetValue<string>() == "sendText");
            Assert.Equal("sess-b", cmd["sessionId"]?.GetValue<string>());
            Assert.Equal(wsB, cmd["workspace"]?["workspacePath"]?.GetValue<string>());
            if (poolMode == AgentPoolMode.PerWorkspace)
                Assert.Equal(wsB, targetAgent.WorkspacePath);
        }
    }

    [Fact]
    public async Task SessionRouting_ProjectRenamePreservesBindingAndDeletedWorkspaceFailsClearly()
    {
        var projDirA = Path.Combine(_tempHome, "ws-proj-rename-a");
        var projDirB = Path.Combine(_tempHome, "ws-proj-rename-b");
        Directory.CreateDirectory(projDirA);
        Directory.CreateDirectory(projDirB);
        string projectId;
        var sentWorkspaces = new List<(string AgentWs, string? CmdWs)>();

        var factory = new FakeAgentFactory(ws => new FakeAgentClient
        {
            WorkspacePath = ws,
            OnCommand = env =>
            {
                var cmdType = env["type"]?.GetValue<string>();
                var cmdWs = env["workspace"]?["workspacePath"]?.GetValue<string>();
                if (cmdType == "sendText")
                {
                    sentWorkspaces.Add((ws, cmdWs));
                }
                if (cmdType == "createSession")
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["status"] = "accepted",
                        ["commandId"] = env["commandId"]?.DeepClone(),
                        ["result"] = new JsonObject { ["sessionId"] = "sess-proj-1" },
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["status"] = "accepted",
                    ["commandId"] = env["commandId"]?.DeepClone(),
                });
            },
        });

        await using var rt = InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: projDirA,
            agentFactory: factory,
            supervisorOptions: new AgentSupervisorOptions { Mode = AgentPoolMode.PerWorkspace, EnableReaper = false });

        // Multi-root project: primary=A, secondary=B; create session bound to B
        using (var pDoc = await CallRpcAsync(rt, "project.create", new JsonObject
        {
            ["name"] = "OldName",
            ["roots"] = new JsonArray { (JsonNode)JsonValue.Create(projDirA)!, (JsonNode)JsonValue.Create(projDirB)! },
            ["primaryRoot"] = projDirA,
        }))
        {
            Assert.False(pDoc.RootElement.TryGetProperty("error", out _));
            projectId = pDoc.RootElement.GetProperty("result").GetProperty("id").GetString()!;
        }

        using (var cDoc = await CallRpcAsync(rt, "session.create", new JsonObject
        {
            ["sessionId"] = "sess-proj-1",
            ["projectId"] = projectId,
            ["workspacePath"] = projDirB,
        }))
        {
            Assert.False(cDoc.RootElement.TryGetProperty("error", out _));
        }

        // Rename project display name (using canonical 'id') -> must succeed, keep same ID, keep binding on B
        using (var updDoc = await CallRpcAsync(rt, "project.update", new JsonObject { ["id"] = projectId, ["name"] = "RenamedProject" }))
        {
            Assert.False(updDoc.RootElement.TryGetProperty("error", out _));
            var res = updDoc.RootElement.GetProperty("result");
            Assert.Equal(projectId, res.GetProperty("id").GetString());
            Assert.Equal("RenamedProject", res.GetProperty("name").GetString());
        }

        using (var sendDoc = await CallRpcAsync(rt, "session.send", new JsonObject { ["sessionId"] = "sess-proj-1", ["text"] = "after rename" }))
        {
            Assert.False(sendDoc.RootElement.TryGetProperty("error", out _));
        }
        Assert.Single(sentWorkspaces);
        Assert.True(ZCodePaths.SamePath(projDirB, sentWorkspaces[0].AgentWs));
        Assert.True(ZCodePaths.SamePath(projDirB, sentWorkspaces[0].CmdWs!));
        Assert.True(ZCodePaths.SamePath(projDirB, new WorkspaceResolver(rt.Database, projDirA).ResolveForSession("sess-proj-1", null)));

        // Reopen existing session by draftSessionId without explicit workspacePath -> must stay on B (never fall back to A)
        using (var reopenDoc = await CallRpcAsync(rt, "session.create", new JsonObject { ["draftSessionId"] = "sess-proj-1" }))
        {
            Assert.False(reopenDoc.RootElement.TryGetProperty("error", out _));
        }
        using (var send2Doc = await CallRpcAsync(rt, "session.send", new JsonObject { ["sessionId"] = "sess-proj-1", ["text"] = "after reopen" }))
        {
            Assert.False(send2Doc.RootElement.TryGetProperty("error", out _));
        }
        Assert.Equal(2, sentWorkspaces.Count);
        Assert.True(ZCodePaths.SamePath(projDirB, sentWorkspaces[1].AgentWs));
        Assert.True(ZCodePaths.SamePath(projDirB, sentWorkspaces[1].CmdWs!));
        Assert.True(ZCodePaths.SamePath(projDirB, rt.Database.GetTaskMeta("sess-proj-1")!.WorkspacePath!));

        // Removing B from project roots must NOT silently redirect to A; prompts re-select
        using (var rmRootDoc = await CallRpcAsync(rt, "project.update", new JsonObject
        {
            ["id"] = projectId,
            ["name"] = "RenamedProject",
            ["roots"] = new JsonArray { (JsonNode)JsonValue.Create(projDirA)! },
            ["primaryRoot"] = projDirA,
        }))
        {
            Assert.False(rmRootDoc.RootElement.TryGetProperty("error", out _));
        }
        using (var removedDoc = await CallRpcAsync(rt, "session.send", new JsonObject { ["sessionId"] = "sess-proj-1", ["text"] = "root removed" }))
        {
            Assert.True(removedDoc.RootElement.TryGetProperty("error", out var err));
            Assert.Equal(HostErrorCodes.InvalidParams, err.GetProperty("code").GetInt32());
            Assert.Contains("removed", err.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        // Restore B to project roots, then delete workspace directory on disk -> must fail with workspace.missing
        using (await CallRpcAsync(rt, "project.update", new JsonObject
        {
            ["id"] = projectId,
            ["name"] = "RenamedProject",
            ["roots"] = new JsonArray { (JsonNode)JsonValue.Create(projDirA)!, (JsonNode)JsonValue.Create(projDirB)! },
            ["primaryRoot"] = projDirA,
        })) { }
        Directory.Delete(projDirB, recursive: true);
        using (var missDoc = await CallRpcAsync(rt, "session.send", new JsonObject { ["sessionId"] = "sess-proj-1", ["text"] = "missing dir" }))
        {
            Assert.True(missDoc.RootElement.TryGetProperty("error", out var err));
            Assert.Equal(HostErrorCodes.InvalidParams, err.GetProperty("code").GetInt32());
            Assert.Contains("missing", err.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Provider_save_refreshes_running_agent_registry_and_model_select_retries_on_stale_registry()
    {
        var refreshReasons = new List<string>();
        var switchAttempts = 0;

        var factory = new FakeAgentFactory(ws => new FakeAgentClient
        {
            WorkspacePath = ws,
            OnRequest = (method, p) =>
            {
                if (method == "provider/refreshRegistry")
                {
                    refreshReasons.Add(p?["reason"]?.GetValue<string>() ?? string.Empty);
                    return Task.FromResult<JsonNode?>(new JsonObject { ["refreshed"] = true });
                }
                return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
            },
            OnCommand = env =>
            {
                var type = env["type"]!.GetValue<string>();
                if (type == "createSession")
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["status"] = "accepted",
                        ["result"] = new JsonObject { ["sessionId"] = "sess-reg-1" },
                    });
                }
                if (type == "switchModelConfig")
                {
                    switchAttempts++;
                    if (switchAttempts == 1)
                    {
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["status"] = "rejected",
                            ["reasonCode"] = "provider.notInRegistry",
                            ["message"] = "provider \"provider-new\" is not in the workspace model registry",
                        });
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject { ["status"] = "accepted" });
                }
                return Task.FromResult<JsonNode?>(new JsonObject { ["status"] = "accepted" });
            },
        });

        await using var rt = InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: _tempWorkspace,
            agentFactory: factory,
            supervisorOptions: new AgentSupervisorOptions { EnableReaper = false });

        // Boot agent via session.create
        using (await CallRpcAsync(rt, "session.create", new JsonObject { ["workspacePath"] = _tempWorkspace })) { }
        Assert.Single(factory.Spawned);

        // Saving a custom provider must push provider/refreshRegistry to the alive agent immediately.
        string savedProviderId;
        using (var saveDoc = await CallRpcAsync(rt, "provider.save", new JsonObject
        {
            ["providerName"] = "Custom Gateway",
            ["baseUrl"] = "https://api.example.com/v1",
            ["apiType"] = "openai-chat-completions",
            ["apiKey"] = "dummy-test-key",
            ["models"] = new JsonArray
            {
                new JsonObject { ["modelId"] = "auto/deepseek-v4.1-flash", ["displayName"] = "DeepSeek V4.1 Flash", ["enabled"] = true },
            },
        }))
        {
            savedProviderId = saveDoc.RootElement.GetProperty("result").GetProperty("provider").GetProperty("providerId").GetString()!;
        }

        Assert.Contains("provider-save", refreshReasons);

        // Verify provider_config.json on disk contains NO illegal displayName key.
        var diskConfig = JsonNode.Parse(File.ReadAllText(_paths.ProviderConfigPath))!.AsObject();
        var modelRuleCfg = diskConfig["config"]!["modelConfigRules"]!["providerModelRules"]![0]!["config"]!.AsObject();
        Assert.Null(modelRuleCfg["displayName"]);

        // Switching to the newly saved model refreshes if stale and retries once on provider.notInRegistry.
        using (var selDoc = await CallRpcAsync(rt, "model.select", new JsonObject
        {
            ["sessionId"] = "sess-reg-1",
            ["providerId"] = savedProviderId,
            ["modelId"] = "auto/deepseek-v4.1-flash",
        }))
        {
            Assert.False(selDoc.RootElement.TryGetProperty("error", out _));
        }

        Assert.Equal(2, switchAttempts);
        Assert.Contains("switch-model-config-retry", refreshReasons);
    }

    [Fact]
    public async Task Session_fork_prefers_latest_row_with_canFork_true_over_non_forkable_trailing_row()
    {
        long? forkedRowId = null;
        var factory = new FakeAgentFactory(ws => new FakeAgentClient
        {
            WorkspacePath = ws,
            OnRequest = (method, _) =>
            {
                if (method == "v4/conversation/rowsRange")
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["atRevision"] = 5,
                        ["atLogEpoch"] = "epoch-1",
                        ["rows"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["rowId"] = 10,
                                ["entityId"] = "asst-complete",
                                ["kind"] = "assistantText",
                                ["actions"] = new JsonObject { ["canFork"] = true },
                            },
                            new JsonObject
                            {
                                ["rowId"] = 11,
                                ["entityId"] = "asst-interrupted",
                                ["kind"] = "assistantText",
                                ["actions"] = new JsonObject { ["canFork"] = false },
                            },
                        },
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
            },
            OnCommand = env =>
            {
                var type = env["type"]!.GetValue<string>();
                if (type == "createSession")
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["status"] = "accepted",
                        ["result"] = new JsonObject { ["sessionId"] = "sess-fork-parent" },
                    });
                }
                if (type == "forkAssistant")
                {
                    forkedRowId = env["payload"]!["target"]!["rowId"]!.GetValue<long>();
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["status"] = "accepted",
                        ["result"] = new JsonObject { ["sessionId"] = "sess-fork-child" },
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject { ["status"] = "accepted" });
            },
        });

        await using var rt = InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: _tempWorkspace,
            agentFactory: factory,
            supervisorOptions: new AgentSupervisorOptions { EnableReaper = false });

        using (await CallRpcAsync(rt, "session.create", new JsonObject { ["workspacePath"] = _tempWorkspace })) { }
        using (var forkDoc = await CallRpcAsync(rt, "session.fork", new JsonObject { ["sessionId"] = "sess-fork-parent" }))
        {
            Assert.False(forkDoc.RootElement.TryGetProperty("error", out _));
            Assert.Equal("sess-fork-child", forkDoc.RootElement.GetProperty("result").GetProperty("sessionId").GetString());
        }
        Assert.Equal(10, forkedRowId);
    }

    [Fact]
    public async Task SessionContextComposition_UnwrapsNestedCompositionEnvelopeFromAgent()
    {
        var factory = new FakeAgentFactory(ws => new FakeAgentClient
        {
            WorkspacePath = ws,
            OnRequest = (method, p) =>
            {
                if (method == "v4/conversation/contextComposition")
                {
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["composition"] = new JsonObject
                        {
                            ["sessionId"] = "sess-ctx",
                            ["phase"] = "request",
                            ["estimatedTokens"] = 4200,
                            ["categories"] = new JsonArray
                            {
                                new JsonObject { ["id"] = "messages", ["label"] = "对话消息", ["tokens"] = 4200 },
                            },
                        },
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
            },
            OnCommand = env => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["status"] = "accepted",
                ["result"] = new JsonObject { ["sessionId"] = "sess-ctx" },
            }),
        });

        await using var rt = InProcessHostFactory.CreateRuntime(
            paths: _paths,
            launchWorkspace: _tempWorkspace,
            agentFactory: factory,
            supervisorOptions: new AgentSupervisorOptions { EnableReaper = false });

        using (await CallRpcAsync(rt, "session.create", new JsonObject { ["workspacePath"] = _tempWorkspace })) { }
        using var ctxDoc = await CallRpcAsync(rt, "session.contextComposition", new JsonObject { ["sessionId"] = "sess-ctx" });
        Assert.False(ctxDoc.RootElement.TryGetProperty("error", out _));
        var composition = ctxDoc.RootElement.GetProperty("result").GetProperty("composition");
        Assert.Equal("request", composition.GetProperty("phase").GetString());
        Assert.Equal(4200, composition.GetProperty("estimatedTokens").GetInt64());
        Assert.Equal(1, composition.GetProperty("categories").GetArrayLength());
    }

    [Fact]
    public async Task TurnMetrics_ObservesRowAppendedAndRowDeltaAndEmitsFlattenedEvent()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(1_000_000));
        var tracker = new TurnMetricsTracker("sess-tm", "turn-1", "deepseek/v4.1", clock);

        // Real v4 wire shape: row.appended (empty streaming row) -> row.delta chunks -> toolCall -> state.updated(canStop=false)
        tracker.ObservePayload(new JsonObject
        {
            ["deltas"] = new JsonArray
            {
                new JsonObject
                {
                    ["op"] = "row.appended",
                    ["row"] = new JsonObject { ["rowId"] = 10, ["kind"] = "assistantText", ["entityId"] = "a-1", ["text"] = "", ["state"] = "streaming" },
                },
                new JsonObject
                {
                    ["op"] = "row.appended",
                    ["row"] = new JsonObject { ["rowId"] = 11, ["kind"] = "toolCall", ["toolCallId"] = "tc-1", ["toolName"] = "Bash", ["status"] = "running" },
                },
            },
        });

        clock.Advance(TimeSpan.FromMilliseconds(400));
        tracker.ObservePayload(new JsonObject
        {
            ["deltas"] = new JsonArray
            {
                new JsonObject { ["op"] = "row.delta", ["rowId"] = 10, ["path"] = "text", ["append"] = new string('a', 160) },
                new JsonObject
                {
                    ["op"] = "row.appended",
                    ["row"] = new JsonObject { ["rowId"] = 12, ["kind"] = "toolCall", ["toolCallId"] = "tc-2", ["toolName"] = "Read", ["status"] = "error" },
                },
            },
        });

        clock.Advance(TimeSpan.FromMilliseconds(600));
        var finalSnap = tracker.ObservePayload(new JsonObject
        {
            ["deltas"] = new JsonArray
            {
                new JsonObject { ["op"] = "row.delta", ["rowId"] = 10, ["path"] = "text", ["append"] = new string('b', 160) },
                new JsonObject
                {
                    ["op"] = "state.updated",
                    ["patch"] = new JsonObject
                    {
                        ["control"] = new JsonObject { ["canStop"] = false, ["stopState"] = "idle" },
                    },
                },
            },
        });

        Assert.NotNull(finalSnap);
        Assert.True(tracker.IsCompleted);
        Assert.Equal("completed", finalSnap!.Status);
        Assert.Equal(400, finalSnap.TtftMs);
        Assert.Equal(320, finalSnap.OutputChars);
        Assert.Equal(80, finalSnap.OutputTokens);
        Assert.True(finalSnap.TokPerSec > 50, $"Expected tok/s > 50, got {finalSnap.TokPerSec}");
        Assert.Equal(2, finalSnap.ToolCalls);
        Assert.Equal(1, finalSnap.ToolErrors);

        // Verify V4ProtocolTranslator emits flat TurnMetricsDto (not nested under "metrics")
        var eventBus = new HostEventBus("tm-flat");
        var emitted = new List<string>();
        using var sub = eventBus.Subscribe(bytes => emitted.Add(Encoding.UTF8.GetString(bytes)));
        var supervisor = new AgentSupervisor(new FakeAgentFactory(ws => new FakeAgentClient { WorkspacePath = ws }),
            eventBus, new AgentSupervisorOptions { EnableReaper = false });
        await using var life = supervisor;
        var translator = new V4ProtocolTranslator(supervisor, eventBus, new ZCode.Host.Handlers.NotificationHandlers(eventBus));
        translator.ArmTurnTracker("sess-flat", "turn-flat", "deepseek/v4.1");

        var agent = new FakeAgentClient { WorkspacePath = _tempWorkspace };
        translator.AttachAgent(agent);
        agent.EmitNotification("v4/conversation/frame", new JsonObject
        {
            ["topic"] = "conversation/sess-flat",
            ["frame"] = new JsonObject
            {
                ["payload"] = new JsonObject
                {
                    ["deltas"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["op"] = "row.appended",
                            ["row"] = new JsonObject { ["rowId"] = 1, ["kind"] = "toolCall", ["toolCallId"] = "tc-x", ["toolName"] = "Bash", ["status"] = "success" },
                        },
                        new JsonObject
                        {
                            ["op"] = "row.delta",
                            ["rowId"] = 2,
                            ["path"] = "text",
                            ["append"] = "Hello world streaming reply!",
                        },
                        new JsonObject
                        {
                            ["op"] = "state.updated",
                            ["patch"] = new JsonObject { ["control"] = new JsonObject { ["phase"] = "completedSuccess" } },
                        },
                    },
                },
            },
        });

        var metricsEvent = emitted.Single(raw => raw.Contains("\"evt.session.turnMetrics\"", StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(metricsEvent);
        var p = doc.RootElement.GetProperty("params");
        Assert.False(p.TryGetProperty("metrics", out _), "evt.session.turnMetrics must be flattened for TurnMetricsDto");
        Assert.Equal("sess-flat", p.GetProperty("sessionId").GetString());
        Assert.Equal(1, p.GetProperty("toolCalls").GetInt32());
        Assert.True(p.GetProperty("tokPerSec").GetDouble() > 0);
        Assert.True(p.TryGetProperty("ttftMs", out _));
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public void Advance(TimeSpan delta) => _now += delta;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
