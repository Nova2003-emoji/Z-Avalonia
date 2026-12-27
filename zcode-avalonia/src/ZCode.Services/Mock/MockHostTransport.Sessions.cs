using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services.Mock;

public sealed partial class MockHostTransport : IHostTransport
{
    private void HandleTurnMetrics(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId");
        var turnId = ReadString(request, "turnId");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        IEnumerable<TurnMetricsDto> history = _turnHistory
            .Where(entry => string.IsNullOrEmpty(sessionId) || entry.Key == sessionId)
            .SelectMany(entry => entry.Value);
        if (_options.Rich && !string.IsNullOrEmpty(sessionId) &&
            !_turnHistory.ContainsKey(sessionId))
        {
            // The rich transcript embeds turn ids turn_mock_rich_1..3 regardless of the session id
            // assigned by session.create; synthesize matching history so every assistant answer
            // shows its ZCodeBox rate footer in screenshots and demos.
            history = history.Concat(
            [
                BuildMockMetrics(sessionId, "turn_mock_rich_3", "deepseek-v4.1-flash",
                    "completed", "状态栏已接入实时 tok/s、TTFT 与预估费用。", now - 18_200, 18_200,
                    outputTokens: 1_240, tokPerSecOverride: 68.4, ttftOverride: 800, costOverride: 0.0037),
                BuildMockMetrics(sessionId, "turn_mock_rich_2", "glm-5", "completed",
                    "统计中心按模型、会话、项目与每日趋势汇总。", now - 48_000, 15_400,
                    outputTokens: 860, tokPerSecOverride: 54.2, ttftOverride: 700, costOverride: 0.0026),
                BuildMockMetrics(sessionId, "turn_mock_rich_1", "claude-sonnet-4", "completed",
                    "CSV 与 JSON 导出不含任何对话正文或凭据。", now - 92_000, 38_900,
                    outputTokens: 2_150, tokPerSecOverride: 73.9, ttftOverride: 1_200, costOverride: 0.0064),
            ]);
        }

        var turns = history
            .Where(turn => string.IsNullOrEmpty(turnId) || turn.TurnId == turnId)
            .OrderByDescending(turn => turn.StartedAt)
            .Take(50)
            .ToArray();
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionTurnMetricsResult
        {
            SessionId = sessionId,
            Active = null,
            Latest = turns.FirstOrDefault(),
            Turns = turns,
        }));
    }

    private void HandleSessionCreate(RpcRequestEnvelope request)
    {
        string? projectId = null;
        string? title = null;
        string? workspace = null;
        string? draftSessionId = null;

        if (request.Params is { } parameters)
        {
            if (parameters.TryGetProperty("projectId", out var projectElement) && projectElement.ValueKind == JsonValueKind.String)
            {
                projectId = projectElement.GetString();
            }

            if (parameters.TryGetProperty("draftSessionId", out var draftElement) &&
                draftElement.ValueKind == JsonValueKind.String)
            {
                draftSessionId = draftElement.GetString();
            }

            if (parameters.TryGetProperty("title", out var titleElement) && titleElement.ValueKind == JsonValueKind.String)
            {
                title = titleElement.GetString();
            }

            if (parameters.TryGetProperty("workspacePath", out var workspaceElement) &&
                workspaceElement.ValueKind == JsonValueKind.String)
            {
                workspace = workspaceElement.GetString();
            }
        }

        projectId ??= _projects[0].Id;
        var project = _projects.FirstOrDefault(p => p.Id == projectId) ?? _projects[0];
        workspace ??= project.PrimaryRoot;

        var index = Interlocked.Increment(ref _sessionCounter);
        var sessionId = string.IsNullOrWhiteSpace(draftSessionId)
            ? $"sess_mock_{index}"
            : draftSessionId;
        var session = new MockSession(sessionId, project.Id, workspace, "zcode/default", "default",
            title ?? $"会话 {index} · {DateTimeOffset.Now:HH:mm}");

        lock (_stateGate)
        {
            _sessions[sessionId] = session;
            _transcripts[sessionId] = _options.Rich
                ? BuildRichTranscript()
                : BuildSeedTranscript(_options.SeedMessages);
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionCreateResult
        {
            SessionId = sessionId,
            WorkspacePath = workspace,
            Model = session.Model,
            Mode = session.Mode,
            Title = session.Title,
        }));

        EnqueueEvent(DomainProtocol.Events.SessionIndex, new SessionIndexParams
        {
            Revision = index,
            Upserted =
            [
                new SessionIndexEntryDto
                {
                    SessionId = sessionId,
                    ProjectId = project.Id,
                    Title = session.Title,
                    UpdatedAt = DateTimeOffset.UtcNow,
                },
            ],
        });
        EnqueueEvent(DomainProtocol.Events.TaskIndex, new TaskIndexParams
        {
            Revision = index,
            ChangedTaskIds = [sessionId],
        });
    }

    private void HandleSessionRowsRange(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        var limit = Math.Clamp(ReadInt(request, "limit") ?? 200, 1, 300);
        var beforeRowId = ReadInt(request, "beforeRowId");

        List<TranscriptPartDto> all;
        lock (_stateGate)
        {
            if (!_transcripts.TryGetValue(sessionId, out var transcript))
            {
                EnqueueError(request.Id, RpcErrorCodes.SessionNotFound,
                    $"session '{sessionId}' not found", DomainErrorCodes.SessionNotFound);
                return;
            }

            all = [.. transcript];
        }

        int total = all.Count;
        int end = Math.Clamp(beforeRowId ?? total, 0, total);
        int start = Math.Max(0, end - limit);
        var page = all.Skip(start).Take(end - start).ToArray();

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionRowsRangeResult
        {
            SessionId = sessionId,
            Items = page,
            RowsRange = new RowsRangeDto(start, page.Length),
            TotalRows = total,
            HasMoreBefore = start > 0,
            AtLogEpoch = LogEpoch,
        }));
    }

    private void HandleSessionSend(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        var text = ReadString(request, "text") ?? string.Empty;

        MockSession? session;
        lock (_stateGate) _sessions.TryGetValue(sessionId, out session);
        if (session is null)
        {
            EnqueueError(request.Id, RpcErrorCodes.SessionNotFound, $"session '{sessionId}' not found",
                DomainErrorCodes.SessionNotFound);
            return;
        }

        var turnId = "turn_" + Guid.NewGuid().ToString("N")[..8];
        var assistantPartId = "msg_" + Guid.NewGuid().ToString("N")[..12];
        var userPartId = "msg_" + Guid.NewGuid().ToString("N")[..12];
        long userRow;
        lock (_stateGate)
        {
            var transcript = _transcripts[sessionId];
            transcript.Add(new TranscriptPartDto
            {
                PartId = userPartId,
                Role = "user",
                Text = text,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Status = "complete",
            });
            userRow = transcript.Count - 1;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionSendResult
        {
            SessionId = sessionId,
            TurnId = turnId,
            Accepted = true,
            UserPartId = userPartId,
        }));

        _ = Task.Run(() => StreamReplyAsync(sessionId, userRow, userPartId, assistantPartId,
            turnId, session.Model, text), CancellationToken.None);
    }

    private static long EstimateTokens(string text)
    {
        long ascii = 0;
        long other = 0;
        foreach (var ch in text)
        {
            if (ch < 128) ascii++;
            else other++;
        }

        return (long)Math.Round(ascii / 4.0) + other;
    }

    private TurnMetricsDto BuildMockMetrics(string sessionId, string turnId, string model,
        string status, string text, long startedAt, long durationMs,
        long? outputTokens = null, double? tokPerSecOverride = null, long? ttftOverride = null,
        double? costOverride = null)
    {
        var output = outputTokens ?? EstimateTokens(text);
        var ttft = ttftOverride ?? (_options.Realtime ? Math.Max(120, _options.LatencyMs * 2) : 180L);
        var tokPerSec = tokPerSecOverride ?? (durationMs > 0 ? output * 1000.0 / durationMs : 0.0);
        var costUsd = costOverride ?? Math.Round(output * 1.1 / 1_000_000.0, 6);
        var toolStats = _options.Rich
            ? new Dictionary<string, ToolStatDto>
            {
                ["Bash"] = new() { Calls = 2, Errors = 0 },
                ["Edit"] = new() { Calls = 1, Errors = 1 },
                ["Read"] = new() { Calls = 1, Errors = 0 },
                ["Search"] = new() { Calls = 0, Errors = 0 },
                ["Agent"] = new() { Calls = 0, Errors = 0 },
                ["Other"] = new() { Calls = 0, Errors = 0 },
            }
            : new Dictionary<string, ToolStatDto>();
        return new TurnMetricsDto
        {
            SessionId = sessionId,
            TurnId = turnId,
            Status = status,
            ModelId = string.IsNullOrEmpty(model) ? "mock-model" : model,
            StartedAt = startedAt,
            UpdatedAt = startedAt + durationMs,
            DurationMs = durationMs,
            TtftMs = ttft,
            ThinkingMs = _options.Rich ? 900 : 0,
            ToolMs = _options.Rich ? 1_240 : 0,
            OutputChars = text.Length,
            OutputTokens = output,
            TokPerSec = Math.Round(tokPerSec, 1),
            PeakTokPerSec = Math.Round(tokPerSec * 1.25, 1),
            AvgTokPerSec = Math.Round(tokPerSec, 1),
            ToolCalls = _options.Rich ? 4 : 0,
            ToolErrors = _options.Rich ? 1 : 0,
            ToolStats = toolStats,
            InputTokens = _options.Rich ? output * 3 : 0,
            CacheReadTokens = _options.Rich ? output : 0,
            CostUsd = costUsd,
            CostCny = Math.Round(costUsd * 7.25, 6),
            Currency = "USD",
            RateSummary =
                $"{(string.IsNullOrEmpty(model) ? "mock-model" : model)} · {tokPerSec:0.0} tok/s · " +
                $"TTFT {ttft / 1000.0:0.0}s · {output:N0} tok · {durationMs / 1000.0:0.0}s · ~${costUsd:0.000}",
        };
    }

    private async Task StreamReplyAsync(string sessionId, long userRow, string userPartId,
        string partId, string turnId, string model, string userText)
    {
        try
        {
            var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var reply = BuildReply(userText);
            EnqueueEvent(DomainProtocol.Events.SessionTurnMetrics,
                BuildMockMetrics(sessionId, turnId, model, "running", string.Empty, startedAt, 0));

            var chunks = SplitIntoChunks(reply, Math.Max(1, _options.StreamChunks));
            long assistantRow = userRow + 2;

            EnqueueEvent(DomainProtocol.Events.AgentStatus, new AgentStatusParams
            {
                State = "ready",
                Pid = Environment.ProcessId,
                RssMb = 152.0 + Random.Shared.Next(0, 8),
                Workspaces = 1,
            });

            // Same op vocabulary the real agent emits (row.appended / row.delta / row.upserted /
            // state.updated), so the client delta adapter is exercised by the mock too.
            EnqueueDelta(sessionId,
                new SessionDeltaDto { Op = "row.appended", Row = Row(userRow + 1, "turnHeader", turnState: "running") },
                new SessionDeltaDto { Op = "row.appended", Row = Row(userRow, "userInput", text: userText, entityId: userPartId) },
                new SessionDeltaDto { Op = "state.updated", Patch = Running("running", "stoppable") },
                new SessionDeltaDto
                {
                    Op = "row.appended",
                    Row = Row(assistantRow, "assistantText", text: string.Empty, entityId: partId, state: "streaming"),
                });

            var builder = new StringBuilder(reply.Length);
            for (int i = 0; i < chunks.Count; i++)
            {
                if (_options.Realtime && _options.LatencyMs > 0)
                {
                    await Task.Delay(_options.LatencyMs).ConfigureAwait(false);
                }

                builder.Append(chunks[i]);
                EnqueueDelta(sessionId, new SessionDeltaDto
                {
                    Op = "row.delta",
                    RowId = assistantRow,
                    Path = "text",
                    Append = chunks[i],
                });
            }

            EnqueueDelta(sessionId,
                new SessionDeltaDto
                {
                    Op = "row.upserted",
                    Row = Row(assistantRow, "assistantText", text: builder.ToString(), entityId: partId, state: "complete"),
                },
                new SessionDeltaDto { Op = "row.upserted", Row = Row(userRow + 1, "turnHeader", turnState: "completedSuccess") },
                new SessionDeltaDto { Op = "state.updated", Patch = Running("ready", "idle") });

            lock (_stateGate)
            {
                if (_transcripts.TryGetValue(sessionId, out var transcript))
                {
                    transcript.Add(new TranscriptPartDto
                    {
                        PartId = partId,
                        Role = "assistant",
                        Text = builder.ToString(),
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Status = "complete",
                    });
                }
            }

            var finishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var duration = Math.Max(1, finishedAt - startedAt);
            var final = BuildMockMetrics(sessionId, turnId, model, "completed",
                builder.ToString(), startedAt, duration);
            lock (_stateGate)
            {
                if (!_turnHistory.TryGetValue(sessionId, out var history))
                {
                    history = [];
                    _turnHistory[sessionId] = history;
                }

                history.Insert(0, final);
                if (history.Count > 20) history.RemoveRange(20, history.Count - 20);
            }

            EnqueueEvent(DomainProtocol.Events.SessionTurnMetrics, final);

            if (_options.PromptPermissionOnFirstSend && Interlocked.CompareExchange(ref _prompted, 1, 0) == 0)
            {
                PromptPermission(sessionId);
            }
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Error, "mock stream failed", ex);
        }
    }

    private static SessionRowDto Row(long rowId, string kind, string? text = null, string? entityId = null,
        string? state = null, string? turnState = null, string? toolName = null, string? status = null,
        string? toolCallId = null)
    {
        return new SessionRowDto
        {
            RowId = rowId,
            Kind = kind,
            Text = text,
            EntityId = entityId,
            State = state,
            Status = status ?? turnState,
            ToolName = toolName,
            ToolCallId = toolCallId,
            TurnId = "turn_mock",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
    }

    private static SessionStatePatchDto Running(string phase, string stopState) =>
        new() { Control = new SessionControlDto { Phase = phase, StopState = stopState } };

    private void PromptPermission(string sessionId)
    {
        var requestId = "perm_" + Interlocked.Increment(ref _interactionCounter);
        lock (_stateGate) _pendingInteractions.Add(requestId);

        EnqueueEvent(DomainProtocol.Events.InteractionRequested, new InteractionRequestedParams
        {
            InteractionId = requestId,
            RequestId = requestId,
            Kind = "permission",
            SessionId = sessionId,
            ToolName = "shell",
            RiskLevel = "medium",
            Question = "Mock 模式：允许在当前工作区执行 `git status` 吗？",
            Options =
            [
                new InteractionOptionDto { OptionId = "allow_once", Name = "允许一次", Kind = "allow_once" },
                new InteractionOptionDto { OptionId = "allow_session", Name = "本会话允许", Kind = "allow_session" },
                new InteractionOptionDto { OptionId = "deny", Name = "拒绝", Kind = "deny" },
            ],
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        });
    }

    private void HandleInteractionResolve(RpcRequestEnvelope request)
    {
        var interactionId = ReadString(request, "interactionId") ?? string.Empty;
        string? optionId = null;
        if (request.Params is { } parameters &&
            parameters.TryGetProperty("answer", out var answer) &&
            answer.ValueKind == JsonValueKind.Object &&
            answer.TryGetProperty("optionId", out var option) &&
            option.ValueKind == JsonValueKind.String)
        {
            optionId = option.GetString();
        }

        bool known;
        lock (_stateGate) known = _pendingInteractions.Remove(interactionId);
        if (!known)
        {
            EnqueueError(request.Id, RpcErrorCodes.InteractionExpired,
                $"interaction '{interactionId}' is not pending", DomainErrorCodes.InteractionExpired);
            return;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AckResult()));
        EnqueueEvent(DomainProtocol.Events.InteractionResolved, new InteractionResolvedParams
        {
            InteractionId = interactionId,
            RequestId = interactionId,
            Decision = optionId,
            OptionId = optionId,
            By = "ui-1",
        });
    }

    private void HandleInteractionCancel(RpcRequestEnvelope request)
    {
        var interactionId = ReadString(request, "interactionId") ?? string.Empty;
        lock (_stateGate) _pendingInteractions.Remove(interactionId);
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AckResult()));
        EnqueueEvent(DomainProtocol.Events.InteractionResolved, new InteractionResolvedParams
        {
            InteractionId = interactionId,
            RequestId = interactionId,
            Decision = "cancel",
            By = "ui-1",
        });
    }

    private void HandleSessionSet(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        var title = ReadString(request, "title");

        if (title is not null)
        {
            lock (_stateGate)
            {
                if (_sessions.TryGetValue(sessionId, out var session))
                {
                    _sessions[sessionId] = session with { Title = title };
                }

                for (int i = 0; i < _tasks.Count; i++)
                {
                    if (string.Equals(_tasks[i].TaskId, sessionId, StringComparison.Ordinal))
                    {
                        _tasks[i] = _tasks[i] with { Title = title };
                    }
                }
            }

            EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionSetResult
            {
                SessionId = sessionId,
                Title = title,
            }));
            EnqueueEvent(DomainProtocol.Events.SessionTitle, new SessionTitleParams
            {
                SessionId = sessionId,
                Title = title,
            });
            EnqueueEvent(DomainProtocol.Events.TaskIndex, new TaskIndexParams
            {
                Revision = Interlocked.Increment(ref _sessionCounter),
                ChangedTaskIds = [sessionId],
            });
            return;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionSetResult { SessionId = sessionId }));
    }

    private void HandleSessionSubscribe(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId")
            ?? (ReadString(request, "topic") is { } topic && topic.StartsWith("conversation/", StringComparison.Ordinal)
                ? topic["conversation/".Length..]
                : string.Empty);

        MockSession? session;
        List<TranscriptPartDto> page;
        lock (_stateGate)
        {
            _sessions.TryGetValue(sessionId, out session);
            _transcripts.TryGetValue(sessionId, out var transcript);
            page = transcript is null ? [] : [.. transcript];
        }

        var window = page.Skip(Math.Max(0, page.Count - 200)).ToArray();
        var firstRow = page.Count > window.Length ? page.Count - window.Length : 0;

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionSubscribeResult
        {
            SubscriptionId = "sub_mock_1",
            Mode = "snapshot",
            LogEpoch = LogEpoch,
            Seq = 0,
            Topic = "conversation/" + sessionId,
        }));

        // Snapshot first, exactly like the real agent: first open and post-recycle resubscribe
        // both land on this path.
        EnqueueEvent(DomainProtocol.Events.SessionFrame, new SessionFrameParams
        {
            Epoch = HostEpoch,
            Seq = Interlocked.Increment(ref _frameSeq),
            Topic = "conversation/" + sessionId,
            SubscriptionId = "sub_mock_1",
            FromSeq = _frameSeq,
            ToSeq = _frameSeq,
            Payload = new SessionFramePayloadDto
            {
                Kind = "snapshot",
                Snapshot = new SessionSnapshotDto
                {
                    SessionId = sessionId,
                    LogEpoch = LogEpoch,
                    Seq = _frameSeq,
                    Revision = 1,
                    Rows = new SessionRowWindowDto
                    {
                        FirstRowId = firstRow,
                        TotalCount = page.Count,
                        Window = window.Select((part, index) => new SessionRowDto
                        {
                            RowId = firstRow + index,
                            Kind = part.Role switch
                            {
                                "user" => "userInput",
                                "tool" => "toolCall",
                                "system" => "systemNote",
                                _ => "assistantText",
                            },
                            EntityId = part.PartId,
                            Text = part.Text,
                            InputText = part.Role == "tool" ? part.Text : null,
                            State = "complete",
                            CreatedAt = part.CreatedAt,
                            ToolName = part.ToolName,
                            TurnId = part.TurnId,
                        }).ToArray(),
                    },
                    Meta = new SessionMetaDto { Title = session?.Title },
                    Config = new SessionConfigDto
                    {
                        Provider = session?.Model.Split('/')[0],
                        Model = session?.Model.Split('/').LastOrDefault(),
                        Mode = session?.Mode,
                    },
                    Control = new SessionControlDto { Phase = "ready", StopState = "idle" },
                },
            },
        });

        _log.Log(RpcLogLevel.Debug, $"mock subscribe topic=conversation/{sessionId} rows={page.Count}");
    }

    private void HandleRichContextComposition(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionContextCompositionResult
        {
            SessionId = sessionId,
            Composition = new ContextCompositionDto
            {
                SessionId = sessionId,
                Revision = 12,
                Phase = "request",
                MeasuredAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                TokenMethod = "estimated",
                EstimatedTokens = 48_213,
                ProviderInputTokens = 46_020,
                ProviderContextTokens = 47_100,
                FreeTokens = 151_787,
                Model = new ContextCompositionModelDto
                {
                    ProviderId = "zcode",
                    ModelId = "claude-sonnet",
                    ContextWindow = 200_000,
                },
                Categories =
                [
                    new ContextCompositionCategoryDto
                    {
                        Id = "system_prompt", Tokens = 5_200, Chars = 20_800,
                        Items = [new ContextCompositionItemDto { Name = "ZCode system", Tokens = 5_200 }],
                    },
                    new ContextCompositionCategoryDto
                    {
                        Id = "meta_user_context", Tokens = 1_200, Chars = 4_800,
                        Items = [new ContextCompositionItemDto { Name = "AGENTS.md", Tokens = 1_200 }],
                    },
                    new ContextCompositionCategoryDto
                    {
                        Id = "skills", Tokens = 3_400, Chars = 13_600,
                        Items =
                        [
                            new ContextCompositionItemDto { Name = "ui-review", Tokens = 1_800 },
                            new ContextCompositionItemDto { Name = "rpc-trace", Tokens = 1_600 },
                        ],
                    },
                    new ContextCompositionCategoryDto
                    {
                        Id = "tool_prompt", Tokens = 7_800, Chars = 31_200,
                        Items = [new ContextCompositionItemDto { Name = "tool definitions", Tokens = 7_800 }],
                    },
                    new ContextCompositionCategoryDto
                    {
                        Id = "messages", Tokens = 30_613, Chars = 122_452,
                        Items = [new ContextCompositionItemDto { Name = "conversation", Tokens = 30_613 }],
                    },
                ],
            },
        }));
    }

    private void HandleRichPlans(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionPlansResult
        {
            SessionId = sessionId,
            AtSeq = 48,
            AtLogEpoch = LogEpoch,
            Plan = new PlanStateDto
            {
                UpdatedAt = Epoch(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                Items =
                [
                    new PlanItemDto { Id = "p1", Content = "开启 compiled bindings 并补齐 x:DataType", Status = "completed" },
                    new PlanItemDto { Id = "p2", Content = "Neutral + Sky 双主题 Token", Status = "completed" },
                    new PlanItemDto { Id = "p3", Content = "WorkbenchLayout 原子持久化", Status = "inProgress" },
                    new PlanItemDto { Id = "p4", Content = "7 个 Shell UserControl 拆分", Status = "inProgress" },
                    new PlanItemDto { Id = "p5", Content = "富 Mock 数据 + 无头截图", Status = "pending" },
                ],
            },
            Plans =
            [
                new PlanProposalDto
                {
                    RowId = 42,
                    EntityId = "plan_mock_1",
                    ToolCallId = "tool_plan_1",
                    ToolName = "ExitPlanMode",
                    State = "complete",
                    Status = "success",
                    CreatedAt = Epoch(DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeMilliseconds()),
                    InputText = "先完成 M7.0 脚手架，再进入 M7.1 视觉精雕。",
                },
            ],
        }));
    }

    private void HandleRichBackground(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        var workId = ReadString(request, "workId");
        if (string.IsNullOrEmpty(workId))
        {
            EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionBackgroundBashOutputResult
            {
                SessionId = sessionId,
                Works = RichBackgroundWorks(),
            }));
            return;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionBackgroundBashOutputResult
        {
            SessionId = sessionId,
            Kind = "output",
            WorkId = workId,
            Status = "running",
            Truncated = false,
            OutputPath = "/mock/workspace/.zcode/background/" + workId + ".log",
            Output = """
                     [12:04:01] cargo build --release
                     [12:04:03] Compiling zcode-agent v0.1.0
                     [12:04:11] Finished `release` profile [optimized] target(s)
                     [12:04:11] running 156 tests
                     [12:04:12] test result: ok. 156 passed; 0 failed
                     """,
            Work = RichBackgroundWorks()[0],
        }));
    }

    private static BackgroundWorkDto[] RichBackgroundWorks() =>
    [
        new BackgroundWorkDto
        {
            WorkId = "bg-build-1",
            Kind = "bash",
            Title = "cargo build --release",
            Status = "running",
            Cancellable = true,
            StartedAt = Epoch(DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeMilliseconds()),
            EndedAt = Epoch(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
        },
        new BackgroundWorkDto
        {
            WorkId = "bg-test-2",
            Kind = "bash",
            Title = "dotnet test ZCode.sln",
            Status = "resultPending",
            Cancellable = true,
            ResultSummary = "156 passed",
            StartedAt = Epoch(DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeMilliseconds()),
            EndedAt = Epoch(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
        },
        new BackgroundWorkDto
        {
            WorkId = "bg-agent-3",
            Kind = "subagent",
            Title = "review: shell split",
            Status = "running",
            Cancellable = true,
            StartedAt = Epoch(DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeMilliseconds()),
            EndedAt = Epoch(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
        },
    ];

    /// <summary>Test hook: emit a <c>evt.session.index</c> with upserted entries.</summary>
    public void EmitSessionIndex(params SessionIndexEntryDto[] entries) =>
        EnqueueEvent(DomainProtocol.Events.SessionIndex, new SessionIndexParams
        {
            Revision = _sessionCounter,
            Upserted = entries,
        });

    private void EnqueueDelta(string sessionId, params SessionDeltaDto[] deltas)
    {
        EnqueueEvent(DomainProtocol.Events.SessionFrame, new SessionFrameParams
        {
            Epoch = HostEpoch,
            Seq = Interlocked.Increment(ref _frameSeq),
            Topic = "conversation/" + sessionId,
            SubscriptionId = "sub_mock_1",
            FromSeq = _frameSeq,
            ToSeq = _frameSeq,
            Payload = new SessionFramePayloadDto
            {
                Kind = "deltas",
                WireVersion = 3,
                Deltas = deltas,
            },
        });
    }

    private static List<string> SplitIntoChunks(string text, int target)
    {
        var chunks = new List<string>(target);
        int size = Math.Max(1, (int)Math.Ceiling(text.Length / (double)target));
        for (int i = 0; i < text.Length; i += size)
        {
            chunks.Add(text.Substring(i, Math.Min(size, text.Length - i)));
        }

        return chunks;
    }

    private static string BuildReply(string userText)
    {
        var snippet = userText.Length > 48 ? userText[..48] + "…" : userText;
        return $"""
                ## Mock 回复

                已收到：「{snippet}」

                这是 **离线 Mock 传输** 生成的流式片段，用来验证：

                - NDJSON 帧合并（约 {DateTimeOffset.UtcNow:HH:mm:ss} 起）
                - Markdown 渲染与划词复制
                - `rowsRange` 分页窗口（常驻 ≤300 条）

                ```csharp
                var receipt = await session.SendAsync(sessionId, "你好");
                Console.WriteLine(receipt.Accepted);
                ```

                | 指标 | 值 |
                |---|---|
                | transport | mock:offline |
                | frames | deltas → part.end |

                """;
    }

    private static List<TranscriptPartDto> BuildRichTranscript()
    {
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-42);
        var parts = new List<TranscriptPartDto>();
        var index = 0;

        void Add(string role, string text, string? toolName = null, string? turnId = null)
        {
            parts.Add(new TranscriptPartDto
            {
                PartId = $"rich_{index:D3}",
                Role = role,
                Text = text,
                CreatedAt = baseTime.AddMinutes(index * 2).ToUnixTimeMilliseconds(),
                ToolName = toolName,
                Status = "complete",
                TurnId = turnId,
            });
            index++;
        }

        Add("user", "把 MainWindow 拆成 7 个区域，并把主题换成 ZCode v4.0.0 的 Neutral + Sky。");

        Add("assistant", """
                         > 🧠 Thinking · 7s
                         > 先读现有的 `MainWindow.axaml`，找出所有 Click 事件胶水和硬编码色值；把纯 VM
                         > 逻辑回流成 RelayCommand，再按区域拆成 UserControl，最后接入主题 Token。

                         ## 计划

                         1. **脚手架**：开启 compiled bindings，补齐 `x:DataType`。
                         2. **Token**：`ThemeTokens.axaml` 提供 Light/Dark 两套 Neutral + Sky。
                         3. **持久化**：`WorkbenchLayoutViewModel` 原子写入 `avalonia-layout.json`。
                         4. **拆分**：标题栏 / 侧栏 / Transcript / Composer / 抽屉 / 终端 / 状态栏。
                         5. **闭环**：Mock 富数据 + 无头截图。
                         """, turnId: "turn_mock_rich_1");

        Add("tool", """
                     src/ZCode.App/Views/MainWindow.axaml.cs
                     src/ZCode.App/Views/MainWindow.axaml
                     src/ZCode.Controls/Themes/ThemeTokens.axaml
                     — 3 files, 1,284 lines read
                     """, "Read");

        Add("assistant", """
                         ## 1. 编译绑定与图标路径

                         ```csharp
                         <AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>
                         <ApplicationIcon Condition="Exists('Assets/icon.ico')">Assets/icon.ico</ApplicationIcon>
                         <AvaloniaResource Include="Assets\**" />
                         ```

                         `Assets/icon.ico` 已经存在，之前的 `Assets/zcode.ico` 是失效路径。
                         """);

        Add("user", "顺手把 Mock 做成能演示多项目、多轮对话和 Diff 的富数据。");

        Add("assistant", """
                         > 🧠 Thinking · 4s
                         > 通过 `ZCODE_MOCK_RICH=1` 触发，默认路径保持完全不变，现有单测不会受影响。

                         ```diff
                         - Background="#FFF7F7F8"
                         + Background="{DynamicResource BgCanvas}"
                         - Foreground="#FF0068B4"
                         + Foreground="{DynamicResource AccentPrimary}"
                         ```

                         侧栏现在有项目分组、固定任务与未读模式；右抽屉支持 Git / 文件 / 计划 / 后台 / 工作流。
                         """, turnId: "turn_mock_rich_2");

        Add("tool", """
                     $ node tools/ui-snapshot.mjs
                     [snapshot] main-light-1280x800.png  214 KB
                     [snapshot] main-dark-1280x800.png   208 KB
                     [snapshot] main-dark-drawer-1600x960.png  331 KB
                     [snapshot] settings-dark-1280x800.png 176 KB
                     ok: 4/4 PNG > 10 KB
                     """, "Shell");

        Add("user", """
                     把 Composer 底栏、上下文圆环和回答末尾速率行一起收口，并确保 1280×800 下代码块不被静默裁切。
                     顺便检查：
                     1. Thinking 胶囊默认折叠；
                     2. 连续只读工具聚合成一行；
                     3. 用户消息超过 120px 可一键折叠；
                     4. 压缩节点显示前后水位与耗时。
                     """);

        Add("tool", """
                     src/ZCode.App/Views/Shell/ComposerView.axaml
                     src/ZCode.App/Views/Shell/TranscriptView.axaml
                     src/ZCode.Controls/ArcTranscriptRenderer.cs
                     — 3 files, 412 lines read
                     """, "Read");

        Add("tool", """
                     composer|ring|rate -> 12 matches in 4 files
                     """, "Grep");

        Add("system", "上下文压缩完成：128.4k → 41.7k tok · 3.2s");

        Add("assistant", """
                         > 🧠 Thinking · 3.8s
                         > 代码块在 1280×800 会被右侧裁切，改成卡片内软换行后再验证一次。

                         ## 2. 语言与主题

                         ```rust
                         pub struct WorkbenchLayout {
                             pub theme: ThemeMode,
                             pub sidebar_width: f64,
                             pub drawer: DrawerTab,
                         }

                         fn default_layout() -> WorkbenchLayout {
                             Self { theme: ThemeMode::System, sidebar_width: 264.0, drawer: DrawerTab::Git }
                         }
                         ```

                         圆环、速率行与折叠卡片都已在 1280×800 验证，没有重叠。
                         """, turnId: "turn_mock_rich_3");

        return parts;
    }

    private static List<TranscriptPartDto> BuildSeedTranscript(int rows)
    {
        var list = new List<TranscriptPartDto>(rows);
        var baseTime = DateTimeOffset.UtcNow.AddHours(-6);
        for (int i = 0; i < rows; i++)
        {
            bool user = i % 2 == 0;
            var text = user
                ? $"第 {i / 2 + 1} 轮：请检查 `module-{i:D4}` 的边界条件，并给出最小修复。"
                : i % 10 == 8
                    ? $"""
                       ### 第 {i / 2 + 1} 轮结论

                       `module-{i:D4}` 的问题在窗口边界，建议：

                       ```rust
                       let end = start.saturating_add(count.min(MAX_ROWS));
                       ```

                       - 常驻上限 **300** 条
                       - 向上翻页按需拉取
                       """
                    : $"""
                       第 {i / 2 + 1} 轮分析：`module-{i:D4}` 在空输入下返回空窗口，
                       翻页时应带上 `rowsRange` 与 `hasMoreBefore`，避免一次性拉全量。

                       > 这是第 {i} 行种子数据，用于校验分页与虚拟化。
                       """;

            list.Add(new TranscriptPartDto
            {
                PartId = $"seed_{i:D5}",
                Role = user ? "user" : "assistant",
                Text = text,
                CreatedAt = baseTime.AddMinutes(i).ToUnixTimeMilliseconds(),
                Status = "complete",
            });
        }

        return list;
    }
}
