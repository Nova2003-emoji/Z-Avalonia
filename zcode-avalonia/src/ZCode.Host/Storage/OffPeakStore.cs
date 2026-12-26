using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ZCode.Host.Agent;
using ZCode.Host.Host;

namespace ZCode.Host.Storage;

/// <summary>
/// Pure .NET 10 NativeAOT port of <c>zcode-core/src/offpeak.rs</c>.
/// Reads and mutates <c>off_peak_tasks</c> in <c>&lt;home&gt;/.zcode/v2/tasks-index.sqlite</c>.
/// </summary>
public sealed class OffPeakStore
{
    private readonly HostDatabase _db;

    public OffPeakStore(HostDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public static JsonObject BuildSupport() => new()
    {
        ["supported"] = false,
        ["reason"] = "coding-plan-remote-unsupported",
        ["ticketService"] = false,
        ["localCapabilities"] = new JsonArray
        {
            (JsonNode)JsonValue.Create("list")!,
            (JsonNode)JsonValue.Create("update")!,
            (JsonNode)JsonValue.Create("pause")!,
            (JsonNode)JsonValue.Create("resume")!,
            (JsonNode)JsonValue.Create("delete")!,
        },
    };

    public JsonArray List()
    {
        var arr = new JsonArray();
        using var conn = _db.Open();
        if (!HostDatabase.TableExists(conn, "off_peak_tasks"))
            return arr;

        var cols = HostDatabase.GetTableColumns(conn, "off_peak_tasks");
        bool hasTasks = HostDatabase.TableExists(conn, "tasks");

        using var cmd = conn.CreateCommand();
        cmd.CommandText = hasTasks
            ? "SELECT t.*, s.title AS _session_title FROM off_peak_tasks t LEFT JOIN tasks s ON s.workspace_key = t.workspace_key AND s.task_id = t.session_id ORDER BY t.created_at DESC;"
            : "SELECT t.*, NULL AS _session_title FROM off_peak_tasks t ORDER BY t.created_at DESC;";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            arr.Add((JsonNode)ReadTaskRow(reader, cols));
        }
        return arr;
    }

    public JsonObject? Get(string offPeakTaskId)
    {
        using var conn = _db.Open();
        if (!HostDatabase.TableExists(conn, "off_peak_tasks"))
            return null;

        var cols = HostDatabase.GetTableColumns(conn, "off_peak_tasks");
        bool hasTasks = HostDatabase.TableExists(conn, "tasks");

        using var cmd = conn.CreateCommand();
        cmd.CommandText = hasTasks
            ? "SELECT t.*, s.title AS _session_title FROM off_peak_tasks t LEFT JOIN tasks s ON s.workspace_key = t.workspace_key AND s.task_id = t.session_id WHERE t.off_peak_task_id=$id LIMIT 1;"
            : "SELECT t.*, NULL AS _session_title FROM off_peak_tasks t WHERE t.off_peak_task_id=$id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", offPeakTaskId);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadTaskRow(reader, cols) : null;
    }

    public JsonObject Update(
        string offPeakTaskId,
        string? title,
        string? prompt,
        string? permissionMode,
        JsonObject? modelSelection)
    {
        var existing = Get(offPeakTaskId)
            ?? throw OffPeakError("offpeak.not-found", $"off-peak task not found: {offPeakTaskId}");

        var status = existing["status"]?.GetValue<string>() ?? string.Empty;
        if (status is not ("queued" or "paused"))
            throw OffPeakError("offpeak.not-editable", $"off-peak task in status '{status}' cannot be edited");

        var effModelSel = modelSelection ?? existing["modelSelection"] as JsonObject;
        var pid = V4ProtocolTranslator.FindString(effModelSel, "providerId");
        var mid = V4ProtocolTranslator.FindString(effModelSel, "modelId");
        if (string.IsNullOrWhiteSpace(pid) || string.IsNullOrWhiteSpace(mid))
            throw OffPeakError("offpeak.invalid-model-selection", "modelSelection must include providerId and modelId");

        var thought = V4ProtocolTranslator.FindString(effModelSel?["options"] as JsonObject, "reasoningLevel");
        long now = HostDatabase.NowMs();

        using var conn = _db.Open();
        var cols = HostDatabase.GetTableColumns(conn, "off_peak_tasks");
        var sets = new List<string> { "updated_at=$now" };
        using var cmd = conn.CreateCommand();
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$id", offPeakTaskId);

        if (title is not null) { sets.Add("title=$title"); cmd.Parameters.AddWithValue("$title", title); }
        if (prompt is not null) { sets.Add("prompt=$prompt"); cmd.Parameters.AddWithValue("$prompt", prompt); }
        if (permissionMode is not null && cols.Contains("permission_mode"))
        {
            sets.Add("permission_mode=$pm");
            cmd.Parameters.AddWithValue("$pm", permissionMode);
        }
        if (cols.Contains("model_selection"))
        {
            sets.Add("model_selection=$ms");
            cmd.Parameters.AddWithValue("$ms", effModelSel!.ToJsonString());
        }
        if (cols.Contains("model"))
        {
            sets.Add("model=$model");
            cmd.Parameters.AddWithValue("$model", mid);
        }
        if (cols.Contains("thought_level"))
        {
            sets.Add("thought_level=$tl");
            cmd.Parameters.AddWithValue("$tl", (object?)thought ?? DBNull.Value);
        }

        cmd.CommandText = $"UPDATE off_peak_tasks SET {string.Join(", ", sets)} WHERE off_peak_task_id=$id;";
        cmd.ExecuteNonQuery();

        return Get(offPeakTaskId)
            ?? throw OffPeakError("offpeak.not-found", $"off-peak task not found: {offPeakTaskId}");
    }

    public JsonObject Pause(string offPeakTaskId)
    {
        var existing = Get(offPeakTaskId)
            ?? throw OffPeakError("offpeak.not-found", $"off-peak task not found: {offPeakTaskId}");
        var status = existing["status"]?.GetValue<string>() ?? string.Empty;
        if (status != "queued")
            throw OffPeakError("offpeak.invalid-state", $"cannot pause off-peak task in status '{status}'");

        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE off_peak_tasks SET status='paused', updated_at=$now WHERE off_peak_task_id=$id;";
        cmd.Parameters.AddWithValue("$now", HostDatabase.NowMs());
        cmd.Parameters.AddWithValue("$id", offPeakTaskId);
        cmd.ExecuteNonQuery();

        return Get(offPeakTaskId)!;
    }

    public JsonObject Resume(string offPeakTaskId)
    {
        var existing = Get(offPeakTaskId)
            ?? throw OffPeakError("offpeak.not-found", $"off-peak task not found: {offPeakTaskId}");
        var status = existing["status"]?.GetValue<string>() ?? string.Empty;
        if (status != "paused")
            throw OffPeakError("offpeak.invalid-state", $"cannot resume off-peak task in status '{status}'");

        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE off_peak_tasks SET status='queued', updated_at=$now WHERE off_peak_task_id=$id;";
        cmd.Parameters.AddWithValue("$now", HostDatabase.NowMs());
        cmd.Parameters.AddWithValue("$id", offPeakTaskId);
        cmd.ExecuteNonQuery();

        return Get(offPeakTaskId)!;
    }

    public void Delete(string offPeakTaskId)
    {
        var existing = Get(offPeakTaskId)
            ?? throw OffPeakError("offpeak.not-found", $"off-peak task not found: {offPeakTaskId}");
        var status = existing["status"]?.GetValue<string>() ?? string.Empty;

        using var conn = _db.Open();
        var cols = HostDatabase.GetTableColumns(conn, "off_peak_tasks");
        if (status is not ("completed" or "failed" or "cancelled"))
        {
            using var cancelCmd = conn.CreateCommand();
            cancelCmd.CommandText = cols.Contains("ended_at")
                ? "UPDATE off_peak_tasks SET status='cancelled', ended_at=$now, updated_at=$now WHERE off_peak_task_id=$id;"
                : "UPDATE off_peak_tasks SET status='cancelled', updated_at=$now WHERE off_peak_task_id=$id;";
            cancelCmd.Parameters.AddWithValue("$now", HostDatabase.NowMs());
            cancelCmd.Parameters.AddWithValue("$id", offPeakTaskId);
            cancelCmd.ExecuteNonQuery();
        }

        using var delCmd = conn.CreateCommand();
        delCmd.CommandText = "DELETE FROM off_peak_tasks WHERE off_peak_task_id=$id;";
        delCmd.Parameters.AddWithValue("$id", offPeakTaskId);
        delCmd.ExecuteNonQuery();
    }

    private static JsonObject ReadTaskRow(SqliteDataReader r, HashSet<string> cols)
    {
        string Str(string col) => TryGetString(r, col) ?? string.Empty;
        long Num(string col) => TryGetInt64(r, col) ?? 0;

        var obj = new JsonObject
        {
            ["offPeakTaskId"] = Str("off_peak_task_id"),
            ["title"] = Str("title"),
            ["prompt"] = Str("prompt"),
            ["permissionMode"] = Str("permission_mode"),
            ["workspaceKey"] = Str("workspace_key"),
            ["workspacePath"] = Str("workspace_path"),
            ["status"] = Str("status"),
            ["queuedAt"] = Num("queued_at"),
            ["schedulable"] = (TryGetInt64(r, "schedulable") ?? 0) != 0,
            ["createdAt"] = Num("created_at"),
            ["updatedAt"] = Num("updated_at"),
        };

        void OptStr(string col, string jsonKey)
        {
            var v = TryGetString(r, col);
            if (!string.IsNullOrEmpty(v)) obj[jsonKey] = v;
        }
        void OptNum(string col, string jsonKey)
        {
            var v = TryGetInt64(r, col);
            if (v.HasValue) obj[jsonKey] = v.Value;
        }

        OptStr("server_ticket_id", "serverTicketId");
        OptStr("conversation_id", "conversationId");
        OptStr("session_id", "sessionId");
        OptStr("_session_title", "sessionTitle");
        OptStr("workspace_identity", "workspaceIdentity");
        OptStr("project_id", "projectId");
        OptStr("host_id", "hostId");
        OptStr("failure_reason", "failureReason");
        OptStr("target_task_id", "targetTaskId");

        OptNum("started_at", "startedAt");
        OptNum("ended_at", "endedAt");
        OptNum("files_changed", "filesChanged");
        OptNum("settled_at", "settledAt");
        OptNum("history_deleted_at", "historyDeletedAt");
        OptNum("registered_at", "registeredAt");
        OptNum("queue_position", "queuePosition");
        OptNum("next_poll_at", "nextPollAt");

        var addDirsRaw = TryGetString(r, "additional_directories");
        if (!string.IsNullOrWhiteSpace(addDirsRaw))
        {
            try
            {
                if (JsonNode.Parse(addDirsRaw) is JsonArray arr)
                    obj["additionalDirectories"] = arr;
            }
            catch { }
        }

        JsonObject? modelSel = null;
        var msRaw = TryGetString(r, "model_selection");
        if (!string.IsNullOrWhiteSpace(msRaw))
        {
            try
            {
                if (JsonNode.Parse(msRaw) is JsonObject msObj &&
                    !string.IsNullOrWhiteSpace(V4ProtocolTranslator.FindString(msObj, "providerId")) &&
                    !string.IsNullOrWhiteSpace(V4ProtocolTranslator.FindString(msObj, "modelId")))
                {
                    modelSel = msObj;
                }
            }
            catch { }
        }

        if (modelSel is not null)
            obj["modelSelection"] = modelSel;
        else
            obj["modelSelectionIssue"] = new JsonObject { ["code"] = "repair-required" };

        return obj;
    }

    private static string? TryGetString(SqliteDataReader r, string col)
    {
        try
        {
            int ord = r.GetOrdinal(col);
            return r.IsDBNull(ord) ? null : r.GetString(ord);
        }
        catch { return null; }
    }

    private static long? TryGetInt64(SqliteDataReader r, string col)
    {
        try
        {
            int ord = r.GetOrdinal(col);
            return r.IsDBNull(ord) ? null : r.GetInt64(ord);
        }
        catch { return null; }
    }

    private static HostRpcException OffPeakError(string subCode, string message) =>
        new(HostErrorCodes.OffPeakError, message, subCode, retryable: false);
}
