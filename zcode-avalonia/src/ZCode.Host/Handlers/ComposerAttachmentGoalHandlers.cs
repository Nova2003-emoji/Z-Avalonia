using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers Phase 3 composer (<c>commands.query</c>, <c>mentions.query</c>),
/// attachment (<c>attachment.upload</c>, <c>attachment.read</c>, <c>attachment.stat</c>),
/// and goal/prediction (<c>session.goal</c>, <c>session.inputPrediction</c>) RPC handlers.
/// Mirrors <c>zcode-hostd/src/methods/{composer,attachment,goal}.rs</c>.
/// </summary>
public sealed class ComposerAttachmentGoalHandlers
{
    public const int MaxAttachmentBytes = 20 * 1024 * 1024;
    public const int AttachmentChunkBytes = 384 * 1024;
    public const int MaxReadBytes = 512 * 1024;
    public const int MaxDraftBytes = 64 * 1024;

    private readonly AgentSupervisor _supervisor;
    private readonly V4ProtocolTranslator _translator;
    private readonly WorkspaceResolver _workspace;

    public ComposerAttachmentGoalHandlers(
        AgentSupervisor supervisor,
        V4ProtocolTranslator translator,
        WorkspaceResolver workspace)
    {
        _supervisor = supervisor;
        _translator = translator;
        _workspace = workspace;
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.CommandsQuery, HandleCommandsQuery);
        dispatcher.Register(DomainProtocol.Methods.MentionsQuery, HandleMentionsQuery);
        dispatcher.Register(DomainProtocol.Methods.AttachmentUpload, HandleAttachmentUpload);
        dispatcher.Register(DomainProtocol.Methods.AttachmentRead, HandleAttachmentRead);
        dispatcher.Register(DomainProtocol.Methods.AttachmentStat, HandleAttachmentStat);
        dispatcher.Register(DomainProtocol.Methods.SessionGoal, HandleSessionGoal);
        dispatcher.Register(DomainProtocol.Methods.SessionInputPrediction, HandleSessionInputPrediction);
    }

    // --- commands.query ---

    private async ValueTask<byte[]> HandleCommandsQuery(JsonElement? p, CancellationToken ct)
    {
        // Status mode when params.commands is present and non-null
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("commands", out var cmdsProp) && cmdsProp.ValueKind != JsonValueKind.Null)
        {
            if (cmdsProp.ValueKind != JsonValueKind.Array)
                throw HostRpcException.InvalidParams("commands must be an array");

            var defaultSessionId = HostDatabase.GetTrimmedString(p, "sessionId");
            var normalized = new JsonArray();
            foreach (var item in cmdsProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var cid = item.GetString()?.Trim();
                    if (string.IsNullOrEmpty(cid)) continue;
                    var entry = new JsonObject { ["commandId"] = cid };
                    if (defaultSessionId is not null) entry["sessionId"] = defaultSessionId;
                    normalized.Add((JsonNode)entry);
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    var cid = HostDatabase.GetTrimmedString(item, "commandId");
                    if (string.IsNullOrEmpty(cid)) continue;
                    var sid = HostDatabase.GetTrimmedString(item, "sessionId") ?? defaultSessionId;
                    var entry = new JsonObject { ["commandId"] = cid };
                    if (sid is not null) entry["sessionId"] = sid;
                    normalized.Add((JsonNode)entry);
                }
            }

            if (normalized.Count is < 1 or > 64)
                throw HostRpcException.InvalidParams("commands must contain between 1 and 64 entries");

            var ws = _workspace.Resolve(p);
            var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
            var req = new JsonObject { ["commands"] = normalized };
            if (HostDatabase.GetBool(p, "clock") is { } clock) req["clock"] = clock;

            var res = await agent.RequestAsync("v4/commands/query", req, ct: ct).ConfigureAwait(false);
            return ModelHandlers.SerializeNode(new JsonObject
            {
                ["source"] = "agent",
                ["results"] = res?["results"]?.DeepClone() ?? new JsonArray(),
                ["clock"] = res?["clock"]?.DeepClone(),
            });
        }

        // Catalog mode
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId");
        var query = HostDatabase.GetTrimmedString(p, "query") ?? string.Empty;
        int limit = (int)Math.Clamp(HostDatabase.GetInt64(p, "limit") ?? 50, 1, 200);

        JsonArray commands = sessionId is not null
            ? (JsonArray)_translator.GetProjection(sessionId).SlashCommands.DeepClone()
            : new JsonArray();
        bool cached = commands.Count > 0;

        if (!cached && sessionId is not null && _supervisor.Current() is { } liveAgent)
        {
            try
            {
                var readRes = await liveAgent.RequestAsync("session/read", new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["messageLimit"] = 1,
                    ["contentProfile"] = "index",
                }, ct: ct).ConfigureAwait(false);
                var sc = readRes?["slashCommands"] ?? readRes?["snapshot"]?["slashCommands"];
                if (sc is JsonArray scArr && scArr.Count > 0)
                {
                    _translator.RecordSlashCommands(sessionId, scArr);
                    commands = (JsonArray)scArr.DeepClone();
                }
            }
            catch
            {
                // Best-effort catalog fetch.
            }
        }

        var filtered = new JsonArray();
        foreach (var node in commands)
        {
            if (filtered.Count >= limit) break;
            if (node is not JsonObject cObj) continue;
            if (string.IsNullOrEmpty(query) || MatchesAnyField(cObj, query, "name", "description", "inputHint"))
            {
                filtered.Add(cObj.DeepClone());
            }
        }

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["source"] = "snapshot",
            ["commands"] = filtered,
            ["results"] = new JsonArray(),
            ["cached"] = cached,
        });
    }

    // --- mentions.query ---

    private async ValueTask<byte[]> HandleMentionsQuery(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId");
        var ws = sessionId is not null ? _workspace.ResolveForSession(sessionId, p) : _workspace.Resolve(p);
        var query = HostDatabase.GetTrimmedString(p, "query") ?? string.Empty;
        int limit = (int)Math.Clamp(HostDatabase.GetInt64(p, "limit") ?? 50, 1, 200);
        var pluginId = HostDatabase.GetTrimmedString(p, "pluginId");
        var tool = HostDatabase.GetTrimmedString(p, "tool");

        var items = new List<(int Rank, string SortKey, JsonObject Item)>();
        var warnings = new JsonArray();
        int filesCount = 0, skillsCount = 0, pluginsCount = 0, pluginItemsCount = 0;

        // 1. Workspace file search when query non-empty
        if (!string.IsNullOrEmpty(query) && Directory.Exists(ws))
        {
            try
            {
                foreach (var rel in SearchWorkspaceFiles(ws, query, limit))
                {
                    var name = Path.GetFileName(rel);
                    var rank = ComputeRank(query, rel, name);
                    items.Add((rank, rel.ToLowerInvariant(), new JsonObject
                    {
                        ["kind"] = "file",
                        ["id"] = rel,
                        ["label"] = rel,
                        ["description"] = name,
                        ["insertText"] = $"@{rel}",
                        ["source"] = "workspace",
                    }));
                    filesCount++;
                }
            }
            catch (Exception ex)
            {
                warnings.Add((JsonNode)JsonValue.Create($"workspace search: {ex.Message}")!);
            }
        }

        // 2. Plugin mention items when pluginId & tool both set
        if (pluginId is not null && tool is not null)
        {
            if (sessionId is null)
                throw HostRpcException.InvalidParams("sessionId is required when querying plugin mention items");

            try
            {
                var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);
                var res = await agent.RequestAsync("plugins/mentionItems", new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["pluginId"] = pluginId,
                    ["tool"] = tool,
                    ["query"] = query,
                }, ct: ct).ConfigureAwait(false);

                if (res?["items"] is JsonArray arr)
                {
                    foreach (var n in arr)
                    {
                        if (n is not JsonObject o) continue;
                        var label = V4ProtocolTranslator.FindString(o, "label") ?? V4ProtocolTranslator.FindString(o, "id") ?? string.Empty;
                        var desc = V4ProtocolTranslator.FindString(o, "description") ?? string.Empty;
                        var id = V4ProtocolTranslator.FindString(o, "id") ?? label;
                        var insertText = V4ProtocolTranslator.FindString(o, "insertText") ?? $"@{label}";
                        items.Add((ComputeRank(query, label, desc), label.ToLowerInvariant(), new JsonObject
                        {
                            ["kind"] = "pluginItem",
                            ["id"] = id,
                            ["label"] = label,
                            ["description"] = desc,
                            ["insertText"] = insertText,
                            ["source"] = "plugins",
                        }));
                        pluginItemsCount++;
                    }
                }
            }
            catch (Exception ex) when (ex is not HostRpcException)
            {
                warnings.Add((JsonNode)JsonValue.Create($"plugins/mentionItems: {ex.Message}")!);
            }
        }

        var liveAgent = _supervisor.Current(ws);
        if (liveAgent is not null)
        {
            // 3. Skills catalog
            try
            {
                var req = new JsonObject { ["workspace"] = CasCommandRunner.WorkspaceShape(ws) };
                if (sessionId is not null) req["sessionId"] = sessionId;
                var res = await liveAgent.RequestAsync("skills/referenceCatalog", req, ct: ct).ConfigureAwait(false);
                if (res?["skills"] is JsonArray arr)
                {
                    foreach (var n in arr)
                    {
                        if (n is not JsonObject o) continue;
                        if (!string.IsNullOrEmpty(query) && !MatchesAnyField(o, query, "name", "description", "path"))
                            continue;
                        var name = V4ProtocolTranslator.FindString(o, "name") ?? string.Empty;
                        if (string.IsNullOrEmpty(name)) continue;
                        var desc = V4ProtocolTranslator.FindString(o, "description") ?? string.Empty;
                        items.Add((ComputeRank(query, name, desc), name.ToLowerInvariant(), new JsonObject
                        {
                            ["kind"] = "skill",
                            ["id"] = name,
                            ["label"] = name,
                            ["description"] = desc,
                            ["insertText"] = $"@{name}",
                            ["source"] = "skills",
                        }));
                        skillsCount++;
                    }
                }
            }
            catch (Exception ex)
            {
                warnings.Add((JsonNode)JsonValue.Create($"skills/referenceCatalog: {ex.Message}")!);
            }

            // 4. Plugins catalog
            try
            {
                var req = new JsonObject { ["workspace"] = CasCommandRunner.WorkspaceShape(ws) };
                if (sessionId is not null) req["sessionId"] = sessionId;
                var res = await liveAgent.RequestAsync("plugins/referenceCatalog", req, ct: ct).ConfigureAwait(false);
                if (res?["plugins"] is JsonArray arr)
                {
                    foreach (var n in arr)
                    {
                        if (n is not JsonObject o) continue;
                        if (!string.IsNullOrEmpty(query) && !MatchesAnyField(o, query, "name", "displayName", "description"))
                            continue;
                        var pid = V4ProtocolTranslator.FindString(o, "pluginId") ?? V4ProtocolTranslator.FindString(o, "id") ?? string.Empty;
                        var label = V4ProtocolTranslator.FindString(o, "displayName") ?? V4ProtocolTranslator.FindString(o, "name") ?? pid;
                        if (string.IsNullOrEmpty(label)) continue;
                        var desc = V4ProtocolTranslator.FindString(o, "description") ?? string.Empty;
                        items.Add((ComputeRank(query, label, desc), label.ToLowerInvariant(), new JsonObject
                        {
                            ["kind"] = "plugin",
                            ["id"] = pid,
                            ["label"] = label,
                            ["description"] = desc,
                            ["insertText"] = $"@{label}",
                            ["source"] = "plugins",
                        }));
                        pluginsCount++;
                    }
                }
            }
            catch (Exception ex)
            {
                warnings.Add((JsonNode)JsonValue.Create($"plugins/referenceCatalog: {ex.Message}")!);
            }
        }

        items.Sort((a, b) =>
        {
            int cmp = a.Rank.CompareTo(b.Rank);
            return cmp != 0 ? cmp : string.Compare(a.SortKey, b.SortKey, StringComparison.Ordinal);
        });

        var outItems = new JsonArray();
        foreach (var entry in items.Take(limit))
            outItems.Add((JsonNode)entry.Item);

        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["items"] = outItems,
            ["sources"] = new JsonObject
            {
                ["files"] = filesCount,
                ["skills"] = skillsCount,
                ["plugins"] = pluginsCount,
                ["pluginItems"] = pluginItemsCount,
            },
            ["warnings"] = warnings,
        });
    }

    // --- attachment.upload / read / stat ---

    private async ValueTask<byte[]> HandleAttachmentUpload(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var filePath = HostDatabase.GetTrimmedString(p, "filePath");
        var contentBase64 = HostDatabase.GetTrimmedString(p, "contentBase64")
            ?? HostDatabase.GetTrimmedString(p, "dataBase64");

        if ((filePath is null) == (contentBase64 is null))
            throw HostRpcException.AttachmentError("validate", "exactly one of filePath or contentBase64 must be provided");

        byte[] bytes;
        string? inferredName = null;
        if (filePath is not null)
        {
            if (!File.Exists(filePath))
                throw HostRpcException.AttachmentError("read", $"file not found: {filePath}");
            var fi = new FileInfo(filePath);
            if (fi.Length > MaxAttachmentBytes)
                throw HostRpcException.AttachmentError("validate", $"attachment exceeds {MaxAttachmentBytes} bytes");
            bytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
            inferredName = Path.GetFileName(filePath);
        }
        else
        {
            try
            {
                bytes = Convert.FromBase64String(contentBase64!);
            }
            catch (FormatException)
            {
                throw HostRpcException.AttachmentError("validate", "invalid base64 payload");
            }
            if (bytes.Length > MaxAttachmentBytes)
                throw HostRpcException.AttachmentError("validate", $"attachment exceeds {MaxAttachmentBytes} bytes");
        }

        var fileName = HostDatabase.GetTrimmedString(p, "fileName") ?? inferredName ?? "attachment.bin";
        ValidateFileName(fileName);

        var mime = HostDatabase.GetTrimmedString(p, "mime");
        if (string.IsNullOrWhiteSpace(mime) || !mime.Contains('/'))
            mime = InferMimeFromExtension(fileName);

        var checksum = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        int totalChunks = Math.Max(1, (bytes.Length + AttachmentChunkBytes - 1) / AttachmentChunkBytes);
        var uploadId = $"upload-{Guid.NewGuid():N}";
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        JsonNode? beginRes;
        try
        {
            beginRes = await agent.RequestAsync("v4/attachment/begin", new JsonObject
            {
                ["connectionId"] = agent.ConnectionId,
                ["uploadId"] = uploadId,
                ["sessionId"] = sessionId,
                ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
                ["fileName"] = fileName,
                ["mime"] = mime,
                ["totalBytes"] = bytes.Length,
                ["totalChunks"] = totalChunks,
                ["checksum"] = checksum,
            }, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not HostRpcException)
        {
            throw HostRpcException.AttachmentError("begin", ex.Message);
        }

        if (string.Equals(V4ProtocolTranslator.FindString(beginRes as JsonObject, "state"), "committed", StringComparison.Ordinal) &&
            beginRes?["ref"] is { } committedRef)
        {
            return ModelHandlers.SerializeNode(new JsonObject
            {
                ["ref"] = committedRef.DeepClone(),
                ["uploadId"] = uploadId,
                ["fileName"] = fileName,
                ["mime"] = mime,
                ["totalBytes"] = bytes.Length,
                ["chunks"] = totalChunks,
                ["checksum"] = checksum,
                ["alreadyCommitted"] = true,
            });
        }

        int startChunk = CasCommandRunner.TryGetInt64(beginRes?["nextChunkIndex"], out var nc) ? (int)Math.Max(0, nc) : 0;

        try
        {
            for (int idx = startChunk; idx < totalChunks; idx++)
            {
                int offset = idx * AttachmentChunkBytes;
                int len = Math.Min(AttachmentChunkBytes, bytes.Length - offset);
                var slice = len > 0 ? bytes.AsSpan(offset, len) : ReadOnlySpan<byte>.Empty;

                var chunkAck = await agent.RequestAsync("v4/attachment/chunk", new JsonObject
                {
                    ["connectionId"] = agent.ConnectionId,
                    ["uploadId"] = uploadId,
                    ["sessionId"] = sessionId,
                    ["chunkIndex"] = idx,
                    ["dataBase64"] = Convert.ToBase64String(slice),
                }, ct: ct).ConfigureAwait(false);

                if (!CasCommandRunner.TryGetInt64(chunkAck?["nextChunkIndex"], out var nextIdx) || nextIdx != idx + 1)
                {
                    throw HostRpcException.AttachmentError("chunk", $"unexpected nextChunkIndex at chunk {idx}");
                }
            }

            var commitRes = await agent.RequestAsync("v4/attachment/commit", new JsonObject
            {
                ["connectionId"] = agent.ConnectionId,
                ["uploadId"] = uploadId,
                ["sessionId"] = sessionId,
            }, ct: ct).ConfigureAwait(false);

            return ModelHandlers.SerializeNode(new JsonObject
            {
                ["ref"] = commitRes?["ref"]?.DeepClone(),
                ["uploadId"] = uploadId,
                ["fileName"] = fileName,
                ["mime"] = mime,
                ["totalBytes"] = bytes.Length,
                ["chunks"] = totalChunks,
                ["checksum"] = checksum,
                ["alreadyCommitted"] = false,
            });
        }
        catch (Exception ex)
        {
            try
            {
                await agent.RequestAsync("v4/attachment/abort", new JsonObject
                {
                    ["connectionId"] = agent.ConnectionId,
                    ["uploadId"] = uploadId,
                    ["sessionId"] = sessionId,
                }, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort abort.
            }

            if (ex is HostRpcException) throw;
            throw HostRpcException.AttachmentError("upload", ex.Message);
        }
    }

    private async ValueTask<byte[]> HandleAttachmentRead(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var attachRef = HostDatabase.GetTrimmedString(p, "ref")
            ?? throw HostRpcException.InvalidParams("ref is required");
        long offset = Math.Max(0, HostDatabase.GetInt64(p, "offset") ?? 0);
        long limit = Math.Clamp(HostDatabase.GetInt64(p, "limit") ?? 65536, 1, MaxReadBytes);
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["sessionId"] = sessionId,
            ["ref"] = attachRef,
            ["offset"] = offset,
            ["limit"] = limit,
        };
        AppendOptionalTarget(p, req);

        var res = await agent.RequestAsync("v4/attachment/read", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(new JsonObject
        {
            ["sessionId"] = sessionId,
            ["ref"] = attachRef,
            ["dataBase64"] = res?["dataBase64"]?.DeepClone() ?? JsonValue.Create(string.Empty),
            ["mediaType"] = res?["mediaType"]?.DeepClone(),
            ["totalBytes"] = res?["totalBytes"]?.DeepClone() ?? JsonValue.Create(0L),
            ["nextOffset"] = res?["nextOffset"]?.DeepClone() ?? JsonValue.Create(offset),
        });
    }

    private async ValueTask<byte[]> HandleAttachmentStat(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var attachRef = HostDatabase.GetTrimmedString(p, "ref")
            ?? throw HostRpcException.InvalidParams("ref is required");
        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var req = new JsonObject
        {
            ["workspace"] = CasCommandRunner.WorkspaceShape(ws),
            ["sessionId"] = sessionId,
            ["ref"] = attachRef,
            ["offset"] = 0,
            ["limit"] = 1,
        };
        bool hasTarget = AppendOptionalTarget(p, req);

        if (hasTarget)
        {
            var res = await agent.RequestAsync("v4/conversation/attachmentStat", req, ct: ct).ConfigureAwait(false);
            return ModelHandlers.SerializeNode(new JsonObject
            {
                ["sessionId"] = sessionId,
                ["ref"] = attachRef,
                ["mediaType"] = res?["mediaType"]?.DeepClone(),
                ["totalBytes"] = res?["totalBytes"]?.DeepClone() ?? JsonValue.Create(0L),
                ["mtimeMs"] = res?["mtimeMs"]?.DeepClone(),
            });
        }
        else
        {
            var res = await agent.RequestAsync("v4/attachment/read", req, ct: ct).ConfigureAwait(false);
            return ModelHandlers.SerializeNode(new JsonObject
            {
                ["sessionId"] = sessionId,
                ["ref"] = attachRef,
                ["mediaType"] = res?["mediaType"]?.DeepClone(),
                ["totalBytes"] = res?["totalBytes"]?.DeepClone() ?? JsonValue.Create(0L),
                ["mtimeMs"] = null,
            });
        }
    }

    // --- session.goal / session.inputPrediction ---

    private async ValueTask<byte[]> HandleSessionGoal(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var action = HostDatabase.GetTrimmedString(p, "action") ?? "show";
        if (action is not ("show" or "set" or "replace" or "pause" or "resume" or "clear"))
            throw HostRpcException.InvalidParams($"invalid session.goal action: {action}");

        var objective = HostDatabase.GetTrimmedString(p, "objective");
        if (action is "set" or "replace" && string.IsNullOrWhiteSpace(objective))
            throw HostRpcException.InvalidParams($"objective is required for action '{action}'");

        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var req = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["action"] = action,
        };
        if (action is "set" or "replace" && objective is not null)
            req["objective"] = objective;
        if (HostDatabase.GetTrimmedString(p, "inputId") is { } inputId)
            req["inputId"] = inputId;
        if (HostDatabase.GetInt64(p, "expectedRevision") is { } expRev)
            req["expectedRevision"] = expRev;

        var res = await agent.RequestAsync("session/goal", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    private async ValueTask<byte[]> HandleSessionInputPrediction(JsonElement? p, CancellationToken ct)
    {
        var sessionId = HostDatabase.GetTrimmedString(p, "sessionId")
            ?? throw HostRpcException.InvalidParams("sessionId is required");
        var revision = HostDatabase.GetInt64(p, "revision")
            ?? throw HostRpcException.InvalidParams("revision is required");

        string? draft = null;
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("draft", out var dProp) && dProp.ValueKind == JsonValueKind.String)
        {
            draft = dProp.GetString()!;
            if (System.Text.Encoding.UTF8.GetByteCount(draft) > MaxDraftBytes)
                throw HostRpcException.InvalidParams($"draft exceeds {MaxDraftBytes} bytes");
        }

        var ws = _workspace.ResolveForSession(sessionId, p);
        var agent = await _supervisor.EnsureAsync(ws, ct).ConfigureAwait(false);

        var req = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["revision"] = revision,
        };
        if (draft is not null) req["draft"] = draft;
        if (HostDatabase.GetTrimmedString(p, "requestId") is { } reqId) req["requestId"] = reqId;

        var res = await agent.RequestAsync("v4/conversation/inputPrediction", req, ct: ct).ConfigureAwait(false);
        return ModelHandlers.SerializeNode(res ?? new JsonObject());
    }

    // --- Helpers ---

    private static void ValidateFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 255 ||
            fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..", StringComparison.Ordinal))
        {
            throw HostRpcException.AttachmentError("validate", $"invalid fileName: {fileName}");
        }
    }

    private static string InferMimeFromExtension(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".pdf" => "application/pdf",
            ".json" => "application/json",
            ".md" => "text/markdown",
            ".txt" or ".log" or ".cs" or ".ts" or ".js" or ".py" or ".rs" or ".go" => "text/plain",
            _ => "application/octet-stream",
        };
    }

    private static bool AppendOptionalTarget(JsonElement? p, JsonObject req)
    {
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("target", out var targetProp) && targetProp.ValueKind == JsonValueKind.Object)
        {
            req["target"] = JsonNode.Parse(targetProp.GetRawText());
            if (HostDatabase.GetInt64(p, "attachmentIndex") is { } idx)
                req["attachmentIndex"] = idx;
            return true;
        }
        return false;
    }

    private static bool MatchesAnyField(JsonObject obj, string needle, params string[] keys)
    {
        foreach (var k in keys)
        {
            var val = V4ProtocolTranslator.FindString(obj, k);
            if (val is not null && val.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static int ComputeRank(string needle, string label, string description)
    {
        if (string.IsNullOrEmpty(needle)) return 0;
        if (label.StartsWith(needle, StringComparison.OrdinalIgnoreCase)) return 0;
        if (label.Contains(needle, StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    private static IEnumerable<string> SearchWorkspaceFiles(string root, string query, int limit)
    {
        int yielded = 0;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0 && yielded < limit)
        {
            var dir = stack.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir);
            }
            catch
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (yielded >= limit) break;
                var name = Path.GetFileName(entry);
                if (name is ".git" or "node_modules" or "bin" or "obj" or "target")
                    continue;

                if (Directory.Exists(entry))
                {
                    stack.Push(entry);
                }
                else
                {
                    var rel = Path.GetRelativePath(root, entry).Replace('\\', '/');
                    if (rel.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        yielded++;
                        yield return rel;
                    }
                }
            }
        }
    }
}
