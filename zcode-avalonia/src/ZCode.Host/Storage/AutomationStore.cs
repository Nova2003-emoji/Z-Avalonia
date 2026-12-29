using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ZCode.Host.Agent;
using ZCode.Host.Host;

namespace ZCode.Host.Storage;

public sealed record ClaimedAutomationRun(
    string RunId,
    string AutomationId,
    string Title,
    string Prompt,
    string WorkspaceKey,
    string WorkspacePath,
    string? Mode,
    JsonObject? ModelSelection,
    string Trigger,
    int Attempts);

/// <summary>
/// Pure .NET 10 NativeAOT port of <c>zcode-core/src/automation.rs</c>.
/// Stores <c>automations</c> and <c>automation_runs</c> in <c>&lt;home&gt;/.zcode/v2/tasks-index.sqlite</c>
/// with local-time 5-field cron &amp; <c>scheduleRule</c> evaluation, atomic claim/retry, and stale recovery.
/// </summary>
public sealed class AutomationStore
{
    public const int AutomationLimit = 20;

    /// <summary>Upper bound on how long a single dispatched run may occupy its claim.</summary>
    public const long MaxRunDurationMinutes = 120;

    /// <summary>
    /// Slack added on top of <see cref="MaxRunDurationMs"/> before a claim is considered abandoned.
    /// It must strictly exceed the maximum run duration, otherwise a legitimate long run would be
    /// "recovered" (released) while still executing and a duplicate run would start alongside it.
    /// </summary>
    public const long StaleClaimSlackMinutes = 5;

    public const long MaxRunDurationMs = MaxRunDurationMinutes * 60 * 1000L;
    public const long StaleClaimMs = MaxRunDurationMs + StaleClaimSlackMinutes * 60 * 1000L;

    /// <summary>How many of the newest <c>automation_runs</c> rows are retained per automation.</summary>
    public const int MaxRetainedRuns = 200;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS automations (
          automation_id TEXT PRIMARY KEY,
          title TEXT NOT NULL DEFAULT '',
          cron_expr TEXT NOT NULL,
          prompt TEXT NOT NULL,
          model TEXT,
          provider TEXT,
          mode TEXT,
          thought_level TEXT,
          model_selection TEXT,
          workspace_key TEXT NOT NULL,
          workspace_path TEXT NOT NULL,
          workspace_identity TEXT,
          project_id TEXT,
          host_id TEXT,
          additional_directories TEXT,
          target_task_id TEXT,
          bot_delivery_target TEXT,
          location_kind TEXT NOT NULL DEFAULT 'local',
          recurring INTEGER NOT NULL DEFAULT 1,
          max_runs INTEGER,
          end_at INTEGER,
          schedule_rule TEXT,
          schedule_edited_by_user INTEGER NOT NULL DEFAULT 0,
          run_count INTEGER NOT NULL DEFAULT 0,
          scheduled_run_count INTEGER NOT NULL DEFAULT 0,
          enabled INTEGER NOT NULL DEFAULT 1,
          lifecycle_status TEXT NOT NULL DEFAULT 'active',
          next_run_at INTEGER,
          last_run_at INTEGER,
          running INTEGER NOT NULL DEFAULT 0,
          claimed_at INTEGER,
          dispatch_status TEXT NOT NULL DEFAULT 'idle',
          dispatch_attempts INTEGER NOT NULL DEFAULT 0,
          retry_at INTEGER,
          last_error TEXT,
          created_at INTEGER NOT NULL,
          updated_at INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_automations_due ON automations(enabled, next_run_at);
        CREATE INDEX IF NOT EXISTS idx_automations_retry ON automations(enabled, retry_at);
        CREATE INDEX IF NOT EXISTS idx_automations_workspace ON automations(workspace_key);

        CREATE TABLE IF NOT EXISTS automation_runs (
          run_id TEXT PRIMARY KEY,
          automation_id TEXT NOT NULL,
          workspace_key TEXT NOT NULL,
          scheduled_at INTEGER,
          trigger TEXT NOT NULL DEFAULT 'schedule',
          model_selection TEXT,
          dispatch_status TEXT NOT NULL DEFAULT 'claimed',
          outcome TEXT,
          session_id TEXT,
          error TEXT,
          attempts INTEGER NOT NULL DEFAULT 0,
          created_at INTEGER NOT NULL,
          updated_at INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_automation_runs_by_automation ON automation_runs(automation_id, created_at DESC);
        """;

    private readonly HostDatabase _db;

    public AutomationStore(HostDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    private SqliteConnection Open()
    {
        var conn = _db.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = SchemaSql;
            cmd.ExecuteNonQuery();
        }
        var cols = HostDatabase.GetTableColumns(conn, "automations");
        if (!cols.Contains("project_id")) Exec(conn, "ALTER TABLE automations ADD COLUMN project_id TEXT;");
        if (!cols.Contains("host_id")) Exec(conn, "ALTER TABLE automations ADD COLUMN host_id TEXT;");
        if (!cols.Contains("additional_directories")) Exec(conn, "ALTER TABLE automations ADD COLUMN additional_directories TEXT;");
        return conn;
    }

    public JsonArray List(string? workspacePath = null)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            cmd.CommandText = "SELECT * FROM automations WHERE workspace_key=$wk ORDER BY created_at DESC;";
            cmd.Parameters.AddWithValue("$wk", ZCodePaths.Normalize(workspacePath));
        }
        else
        {
            cmd.CommandText = "SELECT * FROM automations ORDER BY created_at DESC;";
        }

        var arr = new JsonArray();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            arr.Add((JsonNode)ReadAutomation(r));
        return arr;
    }

    public JsonObject? Get(string automationId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM automations WHERE automation_id=$id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", automationId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadAutomation(r) : null;
    }

    public JsonObject Create(JsonElement? p, string defaultWorkspacePath)
    {
        var title = HostDatabase.GetTrimmedString(p, "title")
            ?? throw HostRpcException.InvalidParams("title is required");
        var prompt = HostDatabase.GetTrimmedString(p, "prompt")
            ?? throw HostRpcException.InvalidParams("prompt is required");

        using var conn = Open();
        using (var cntCmd = conn.CreateCommand())
        {
            cntCmd.CommandText = "SELECT COUNT(1) FROM automations;";
            long count = Convert.ToInt64(cntCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (count >= AutomationLimit)
                throw AutomationError("automation.limit", $"[automation-limit] maximum {AutomationLimit} automations reached");
        }

        long now = HostDatabase.NowMs();
        var wsPath = HostDatabase.GetTrimmedString(p, "workspacePath") ?? defaultWorkspacePath;
        var wsKey = ZCodePaths.Normalize(wsPath);
        var wsIdentity = HostDatabase.GetTrimmedString(p, "workspaceIdentity");
        var projectId = HostDatabase.GetTrimmedString(p, "projectId");
        var hostId = HostDatabase.GetTrimmedString(p, "hostId") ?? "local";
        var mode = HostDatabase.GetTrimmedString(p, "mode");
        var modelSel = ParseObject(p, "modelSelection");
        var addDirs = ParseArray(p, "additionalDirectories");
        bool recurring = HostDatabase.GetBool(p, "recurring") ?? true;
        long? maxRuns = HostDatabase.GetInt64(p, "maxRuns");
        long? endAt = HostDatabase.GetInt64(p, "endAt");
        bool editedByUser = HostDatabase.GetBool(p, "scheduleEditedByUser") ?? false;
        long? relativeDelay = HostDatabase.GetInt64(p, "relativeDelayMinutes");
        var scheduleRule = ParseObject(p, "scheduleRule");
        var cronExpr = HostDatabase.GetTrimmedString(p, "cronExpr");

        long? nextRunAt;
        string lifecycleStatus;

        if (relativeDelay.HasValue)
        {
            if (relativeDelay.Value is < 1 or > 525_600)
                throw AutomationError("automation.invalid-delay", "Relative-delay delayMinutes must be 1..525600");
            if (recurring)
                throw AutomationError("automation.invalid-delay", "Relative-delay requires recurring=false");
            if (maxRuns.HasValue || scheduleRule is not null)
                throw AutomationError("automation.invalid-delay", "Relative-delay forbids maxRuns and scheduleRule");

            var targetDt = DateTimeOffset.FromUnixTimeMilliseconds(now + relativeDelay.Value * 60_000L).ToLocalTime();
            cronExpr = $"{targetDt.Minute} {targetDt.Hour} * * *";
            scheduleRule = new JsonObject
            {
                ["unit"] = "minute",
                ["interval"] = relativeDelay.Value,
                ["hour"] = targetDt.Hour,
                ["minute"] = targetDt.Minute,
                ["anchorAt"] = now,
            };
            nextRunAt = now + relativeDelay.Value * 60_000L;
            lifecycleStatus = endAt.HasValue && nextRunAt > endAt.Value ? "completed" : "active";
            if (lifecycleStatus == "completed") nextRunAt = null;
        }
        else
        {
            cronExpr ??= "* * * * *";
            if (scheduleRule is not null && scheduleRule["anchorAt"] is null)
                scheduleRule["anchorAt"] = now;
            (nextRunAt, lifecycleStatus) = ComputeNextRunPlan(cronExpr, scheduleRule, recurring, 0, maxRuns, endAt, now);
        }

        var id = $"auto_{Guid.NewGuid():N}";
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO automations (
              automation_id, title, cron_expr, prompt, model, provider, mode, thought_level, model_selection,
              workspace_key, workspace_path, workspace_identity, project_id, host_id, additional_directories,
              recurring, max_runs, end_at, schedule_rule, schedule_edited_by_user,
              enabled, lifecycle_status, next_run_at, created_at, updated_at
            ) VALUES (
              $id, $title, $cron, $prompt, $model, $provider, $mode, $thought, $ms,
              $wk, $wp, $wi, $pid, $hid, $ad,
              $rec, $mr, $ea, $sr, $seu,
              1, $ls, $nra, $now, $now
            );
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$cron", cronExpr);
        cmd.Parameters.AddWithValue("$prompt", prompt);
        cmd.Parameters.AddWithValue("$model", (object?)V4ProtocolTranslator.FindString(modelSel, "modelId") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$provider", (object?)V4ProtocolTranslator.FindString(modelSel, "providerId") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mode", (object?)mode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$thought", (object?)V4ProtocolTranslator.FindString(modelSel?["options"] as JsonObject, "reasoningLevel") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ms", (object?)modelSel?.ToJsonString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$wk", wsKey);
        cmd.Parameters.AddWithValue("$wp", wsPath);
        cmd.Parameters.AddWithValue("$wi", (object?)wsIdentity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pid", (object?)projectId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hid", hostId);
        cmd.Parameters.AddWithValue("$ad", (object?)addDirs?.ToJsonString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rec", recurring ? 1 : 0);
        cmd.Parameters.AddWithValue("$mr", (object?)maxRuns ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ea", (object?)endAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sr", (object?)scheduleRule?.ToJsonString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$seu", editedByUser ? 1 : 0);
        cmd.Parameters.AddWithValue("$ls", lifecycleStatus);
        cmd.Parameters.AddWithValue("$nra", (object?)nextRunAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();

        return Get(id)!;
    }

    public JsonObject Update(JsonElement? p)
    {
        var id = HostDatabase.GetTrimmedString(p, "automationId")
            ?? throw HostRpcException.InvalidParams("automationId is required");
        var existing = Get(id)
            ?? throw AutomationError("automation.not-found", $"automation not found: {id}");

        long now = HostDatabase.NowMs();
        var title = HostDatabase.GetTrimmedString(p, "title") ?? existing["title"]!.GetValue<string>();
        var prompt = HostDatabase.GetTrimmedString(p, "prompt") ?? existing["prompt"]!.GetValue<string>();
        var cronExpr = HostDatabase.GetTrimmedString(p, "cronExpr") ?? existing["cronExpr"]!.GetValue<string>();
        var wsPath = HostDatabase.GetTrimmedString(p, "workspacePath") ?? existing["workspacePath"]!.GetValue<string>();
        var wsIdentity = HostDatabase.GetTrimmedString(p, "workspaceIdentity") ?? V4ProtocolTranslator.FindString(existing, "workspaceIdentity");
        var mode = HostDatabase.GetTrimmedString(p, "mode") ?? V4ProtocolTranslator.FindString(existing, "mode");
        var modelSel = ParseObject(p, "modelSelection") ?? existing["modelSelection"] as JsonObject;
        bool recurring = HostDatabase.GetBool(p, "recurring") ?? (existing["recurring"]?.GetValue<bool>() ?? true);
        long? maxRuns = HostDatabase.GetInt64(p, "maxRuns") ?? (CasCommandRunner.TryGetInt64(existing["maxRuns"], out var mr) ? mr : null);
        long? endAt = HostDatabase.GetInt64(p, "endAt") ?? (CasCommandRunner.TryGetInt64(existing["endAt"], out var ea) ? ea : null);
        var scheduleRule = ParseObject(p, "scheduleRule") ?? existing["scheduleRule"] as JsonObject;
        if (scheduleRule is not null && scheduleRule["anchorAt"] is null)
            scheduleRule["anchorAt"] = now;
        bool editedByUser = HostDatabase.GetBool(p, "scheduleEditedByUser") ?? (existing["scheduleEditedByUser"]?.GetValue<bool>() ?? false);
        long runCount = CasCommandRunner.TryGetInt64(existing["runCount"], out var rc) ? rc : 0;
        bool enabled = existing["enabled"]?.GetValue<bool>() ?? true;

        var (nextRunAt, computedStatus) = ComputeNextRunPlan(cronExpr, scheduleRule, recurring, runCount, maxRuns, endAt, now);
        var lifecycleStatus = enabled ? computedStatus : "paused";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE automations SET
              title=$title, prompt=$prompt, cron_expr=$cron,
              workspace_key=$wk, workspace_path=$wp, workspace_identity=$wi,
              mode=$mode, model=$model, provider=$provider, thought_level=$thought, model_selection=$ms,
              recurring=$rec, max_runs=$mr, end_at=$ea, schedule_rule=$sr, schedule_edited_by_user=$seu,
              next_run_at=$nra, lifecycle_status=$ls, updated_at=$now
            WHERE automation_id=$id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$prompt", prompt);
        cmd.Parameters.AddWithValue("$cron", cronExpr);
        cmd.Parameters.AddWithValue("$wk", ZCodePaths.Normalize(wsPath));
        cmd.Parameters.AddWithValue("$wp", wsPath);
        cmd.Parameters.AddWithValue("$wi", (object?)wsIdentity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mode", (object?)mode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$model", (object?)V4ProtocolTranslator.FindString(modelSel, "modelId") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$provider", (object?)V4ProtocolTranslator.FindString(modelSel, "providerId") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$thought", (object?)V4ProtocolTranslator.FindString(modelSel?["options"] as JsonObject, "reasoningLevel") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ms", (object?)modelSel?.ToJsonString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rec", recurring ? 1 : 0);
        cmd.Parameters.AddWithValue("$mr", (object?)maxRuns ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ea", (object?)endAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sr", (object?)scheduleRule?.ToJsonString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$seu", editedByUser ? 1 : 0);
        cmd.Parameters.AddWithValue("$nra", (object?)nextRunAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ls", lifecycleStatus);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();

        return Get(id)!;
    }

    public bool Delete(string automationId)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var delRuns = conn.CreateCommand())
        {
            delRuns.Transaction = tx;
            delRuns.CommandText = "DELETE FROM automation_runs WHERE automation_id=$id;";
            delRuns.Parameters.AddWithValue("$id", automationId);
            delRuns.ExecuteNonQuery();
        }
        int affected;
        using (var delAuto = conn.CreateCommand())
        {
            delAuto.Transaction = tx;
            delAuto.CommandText = "DELETE FROM automations WHERE automation_id=$id;";
            delAuto.Parameters.AddWithValue("$id", automationId);
            affected = delAuto.ExecuteNonQuery();
        }
        tx.Commit();
        return affected > 0;
    }

    public JsonObject Pause(string automationId)
    {
        _ = Get(automationId) ?? throw AutomationError("automation.not-found", $"automation not found: {automationId}");
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE automations SET enabled=0, lifecycle_status='paused', retry_at=NULL, updated_at=$now WHERE automation_id=$id;";
        cmd.Parameters.AddWithValue("$now", HostDatabase.NowMs());
        cmd.Parameters.AddWithValue("$id", automationId);
        cmd.ExecuteNonQuery();
        return Get(automationId)!;
    }

    public JsonObject Resume(string automationId)
    {
        var existing = Get(automationId) ?? throw AutomationError("automation.not-found", $"automation not found: {automationId}");
        long now = HostDatabase.NowMs();
        var cronExpr = existing["cronExpr"]!.GetValue<string>();
        var scheduleRule = existing["scheduleRule"] as JsonObject;
        bool recurring = existing["recurring"]?.GetValue<bool>() ?? true;
        long runCount = CasCommandRunner.TryGetInt64(existing["runCount"], out var rc) ? rc : 0;
        long? maxRuns = CasCommandRunner.TryGetInt64(existing["maxRuns"], out var mr) ? mr : null;
        long? endAt = CasCommandRunner.TryGetInt64(existing["endAt"], out var ea) ? ea : null;

        var (nextRunAt, status) = ComputeNextRunPlan(cronExpr, scheduleRule, recurring, runCount, maxRuns, endAt, now);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE automations SET enabled=1, lifecycle_status=$ls, next_run_at=$nra, retry_at=NULL, updated_at=$now WHERE automation_id=$id;";
        cmd.Parameters.AddWithValue("$ls", status);
        cmd.Parameters.AddWithValue("$nra", (object?)nextRunAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$id", automationId);
        cmd.ExecuteNonQuery();
        return Get(automationId)!;
    }

    public JsonObject Restart(string automationId)
    {
        var existing = Get(automationId) ?? throw AutomationError("automation.not-found", $"automation not found: {automationId}");
        long now = HostDatabase.NowMs();
        var cronExpr = existing["cronExpr"]!.GetValue<string>();
        var scheduleRule = existing["scheduleRule"] as JsonObject;
        bool recurring = existing["recurring"]?.GetValue<bool>() ?? true;
        long? maxRuns = CasCommandRunner.TryGetInt64(existing["maxRuns"], out var mr) ? mr : null;
        long? endAt = CasCommandRunner.TryGetInt64(existing["endAt"], out var ea) ? ea : null;

        var (nextRunAt, _) = ComputeNextRunPlan(cronExpr, scheduleRule, recurring, 0, maxRuns, endAt, now);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE automations SET
              run_count=0, scheduled_run_count=0, dispatch_attempts=0,
              running=0, claimed_at=NULL, retry_at=NULL, last_error=NULL,
              dispatch_status='idle', lifecycle_status='active', enabled=1,
              next_run_at=$nra, updated_at=$now
            WHERE automation_id=$id;
            """;
        cmd.Parameters.AddWithValue("$nra", (object?)nextRunAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$id", automationId);
        cmd.ExecuteNonQuery();
        return Get(automationId)!;
    }

    public JsonArray ListRuns(string automationId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM automation_runs WHERE automation_id=$id ORDER BY created_at DESC LIMIT 100;";
        cmd.Parameters.AddWithValue("$id", automationId);
        var arr = new JsonArray();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            arr.Add((JsonNode)ReadRun(r));
        return arr;
    }

    public bool DeleteRun(string runId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM automation_runs WHERE run_id=$id;";
        cmd.Parameters.AddWithValue("$id", runId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public void RecoverStaleRuns()
    {
        long now = HostDatabase.NowMs();
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var c1 = conn.CreateCommand())
        {
            c1.Transaction = tx;
            c1.CommandText = "UPDATE automations SET running=0, claimed_at=NULL, dispatch_status='interrupted', updated_at=$now WHERE running=1;";
            c1.Parameters.AddWithValue("$now", now);
            c1.ExecuteNonQuery();
        }
        using (var c2 = conn.CreateCommand())
        {
            c2.Transaction = tx;
            c2.CommandText = "UPDATE automation_runs SET dispatch_status='interrupted', outcome='interrupted', updated_at=$now WHERE dispatch_status IN ('claimed','dispatched') AND (outcome IS NULL OR outcome='running');";
            c2.Parameters.AddWithValue("$now", now);
            c2.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public ClaimedAutomationRun? ClaimManualRun(string automationId)
    {
        long now = HostDatabase.NowMs();
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        string? title = null, prompt = null, wk = null, wp = null, mode = null, msRaw = null;
        int attempts = 0;
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT title, prompt, workspace_key, workspace_path, mode, model_selection, running, dispatch_attempts FROM automations WHERE automation_id=$id LIMIT 1;";
            sel.Parameters.AddWithValue("$id", automationId);
            using var r = sel.ExecuteReader();
            if (!r.Read())
                throw AutomationError("automation.not-found", $"automation not found: {automationId}");
            if (r.GetInt64(6) != 0)
                return null; // Already running -> duplicate
            title = r.GetString(0);
            prompt = r.GetString(1);
            wk = r.GetString(2);
            wp = r.GetString(3);
            mode = r.IsDBNull(4) ? null : r.GetString(4);
            msRaw = r.IsDBNull(5) ? null : r.GetString(5);
            attempts = (int)r.GetInt64(7) + 1;
        }

        using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "UPDATE automations SET running=1, claimed_at=$now, dispatch_status='claimed', dispatch_attempts=$att, updated_at=$now WHERE automation_id=$id AND running=0;";
            upd.Parameters.AddWithValue("$now", now);
            upd.Parameters.AddWithValue("$att", attempts);
            upd.Parameters.AddWithValue("$id", automationId);
            if (upd.ExecuteNonQuery() == 0)
                return null;
        }

        var runId = NewRunId();
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO automation_runs(run_id, automation_id, workspace_key, scheduled_at, trigger, model_selection, dispatch_status, attempts, created_at, updated_at)
                VALUES($rid, $aid, $wk, $now, 'manual', $ms, 'claimed', $att, $now, $now);
                """;
            ins.Parameters.AddWithValue("$rid", runId);
            ins.Parameters.AddWithValue("$aid", automationId);
            ins.Parameters.AddWithValue("$wk", wk!);
            ins.Parameters.AddWithValue("$now", now);
            ins.Parameters.AddWithValue("$ms", (object?)msRaw ?? DBNull.Value);
            ins.Parameters.AddWithValue("$att", attempts);
            ins.ExecuteNonQuery();
        }

        tx.Commit();
        JsonObject? modelSel = null;
        if (!string.IsNullOrWhiteSpace(msRaw))
        {
            try { modelSel = JsonNode.Parse(msRaw) as JsonObject; } catch { }
        }
        return new ClaimedAutomationRun(runId, automationId, title!, prompt!, wk!, wp!, mode, modelSel, "manual", attempts);
    }

    public List<ClaimedAutomationRun> ClaimDueRuns()
    {
        long now = HostDatabase.NowMs();
        var claimed = new List<ClaimedAutomationRun>();
        using var conn = Open();

        // Release abandoned claims only once they outlive the longest possible run (see StaleClaimMs).
        using (var stale = conn.CreateCommand())
        {
            stale.CommandText = "UPDATE automations SET running=0, claimed_at=NULL WHERE running=1 AND claimed_at < $cutoff;";
            stale.Parameters.AddWithValue("$cutoff", now - StaleClaimMs);
            stale.ExecuteNonQuery();
        }

        // Expire automations past end_at
        using (var exp = conn.CreateCommand())
        {
            exp.CommandText = "UPDATE automations SET enabled=0, lifecycle_status='completed', next_run_at=NULL, updated_at=$now WHERE enabled=1 AND end_at IS NOT NULL AND end_at < $now;";
            exp.Parameters.AddWithValue("$now", now);
            exp.ExecuteNonQuery();
        }

        var dueIds = new List<string>();
        using (var sel = conn.CreateCommand())
        {
            sel.CommandText = "SELECT automation_id FROM automations WHERE enabled=1 AND running=0 AND ((retry_at IS NOT NULL AND retry_at <= $now) OR (retry_at IS NULL AND next_run_at IS NOT NULL AND next_run_at <= $now));";
            sel.Parameters.AddWithValue("$now", now);
            using var r = sel.ExecuteReader();
            while (r.Read()) dueIds.Add(r.GetString(0));
        }

        foreach (var aid in dueIds)
        {
            using var tx = conn.BeginTransaction();
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE automations SET running=1, claimed_at=$now, dispatch_status='claimed', dispatch_attempts=dispatch_attempts+1, updated_at=$now WHERE automation_id=$id AND running=0;";
            upd.Parameters.AddWithValue("$now", now);
            upd.Parameters.AddWithValue("$id", aid);
            if (upd.ExecuteNonQuery() == 0) { tx.Rollback(); continue; }

            string title = "", prompt = "", wk = "", wp = "";
            string? mode = null, msRaw = null;
            int attempts = 1;
            using (var rd = conn.CreateCommand())
            {
                rd.Transaction = tx;
                rd.CommandText = "SELECT title, prompt, workspace_key, workspace_path, mode, model_selection, dispatch_attempts FROM automations WHERE automation_id=$id;";
                rd.Parameters.AddWithValue("$id", aid);
                using var r = rd.ExecuteReader();
                if (r.Read())
                {
                    title = r.GetString(0);
                    prompt = r.GetString(1);
                    wk = r.GetString(2);
                    wp = r.GetString(3);
                    mode = r.IsDBNull(4) ? null : r.GetString(4);
                    msRaw = r.IsDBNull(5) ? null : r.GetString(5);
                    attempts = (int)r.GetInt64(6);
                }
            }

            var runId = NewRunId();
            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO automation_runs(run_id, automation_id, workspace_key, scheduled_at, trigger, model_selection, dispatch_status, attempts, created_at, updated_at)
                    VALUES($rid, $aid, $wk, $now, 'schedule', $ms, 'claimed', $att, $now, $now);
                    """;
                ins.Parameters.AddWithValue("$rid", runId);
                ins.Parameters.AddWithValue("$aid", aid);
                ins.Parameters.AddWithValue("$wk", wk);
                ins.Parameters.AddWithValue("$now", now);
                ins.Parameters.AddWithValue("$ms", (object?)msRaw ?? DBNull.Value);
                ins.Parameters.AddWithValue("$att", attempts);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
            JsonObject? modelSel = null;
            if (!string.IsNullOrWhiteSpace(msRaw))
            {
                try { modelSel = JsonNode.Parse(msRaw) as JsonObject; } catch { }
            }
            claimed.Add(new ClaimedAutomationRun(runId, aid, title, prompt, wk, wp, mode, modelSel, "schedule", attempts));
        }

        return claimed;
    }

    public void MarkRunDispatched(ClaimedAutomationRun run, string sessionId)
    {
        long now = HostDatabase.NowMs();
        var existing = Get(run.AutomationId);
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        using (var rCmd = conn.CreateCommand())
        {
            rCmd.Transaction = tx;
            rCmd.CommandText = "UPDATE automation_runs SET dispatch_status='dispatched', outcome='running', session_id=$sid, updated_at=$now WHERE run_id=$rid;";
            rCmd.Parameters.AddWithValue("$sid", sessionId);
            rCmd.Parameters.AddWithValue("$now", now);
            rCmd.Parameters.AddWithValue("$rid", run.RunId);
            rCmd.ExecuteNonQuery();
        }

        if (existing is not null)
        {
            long runCount = (CasCommandRunner.TryGetInt64(existing["runCount"], out var rc) ? rc : 0) + 1;
            long? nextRunAt = CasCommandRunner.TryGetInt64(existing["nextRunAt"], out var nra) ? nra : null;
            string lifecycleStatus = existing["lifecycleStatus"]?.GetValue<string>() ?? "active";
            bool enabled = existing["enabled"]?.GetValue<bool>() ?? true;

            if (run.Trigger == "schedule")
            {
                var cronExpr = existing["cronExpr"]!.GetValue<string>();
                var sr = existing["scheduleRule"] as JsonObject;
                bool rec = existing["recurring"]?.GetValue<bool>() ?? true;
                long? maxRuns = CasCommandRunner.TryGetInt64(existing["maxRuns"], out var mr) ? mr : null;
                long? endAt = CasCommandRunner.TryGetInt64(existing["endAt"], out var ea) ? ea : null;
                (nextRunAt, lifecycleStatus) = ComputeNextRunPlan(cronExpr, sr, rec, runCount, maxRuns, endAt, now);
                if (lifecycleStatus == "completed") enabled = false;
            }

            using var aCmd = conn.CreateCommand();
            aCmd.Transaction = tx;
            aCmd.CommandText = """
                UPDATE automations SET
                  run_count=$rc, last_run_at=$now, dispatch_status='dispatched',
                  dispatch_attempts=0, retry_at=NULL, last_error=NULL,
                  next_run_at=$nra, lifecycle_status=$ls, enabled=$en, updated_at=$now
                WHERE automation_id=$id;
                """;
            aCmd.Parameters.AddWithValue("$rc", runCount);
            aCmd.Parameters.AddWithValue("$now", now);
            aCmd.Parameters.AddWithValue("$nra", (object?)nextRunAt ?? DBNull.Value);
            aCmd.Parameters.AddWithValue("$ls", lifecycleStatus);
            aCmd.Parameters.AddWithValue("$en", enabled ? 1 : 0);
            aCmd.Parameters.AddWithValue("$id", run.AutomationId);
            aCmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public void CompleteRun(string automationId, string runId, string outcome, string? error = null)
    {
        long now = HostDatabase.NowMs();
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var rCmd = conn.CreateCommand())
        {
            rCmd.Transaction = tx;
            rCmd.CommandText = "UPDATE automation_runs SET outcome=$out, error=$err, updated_at=$now WHERE run_id=$rid;";
            rCmd.Parameters.AddWithValue("$out", outcome);
            rCmd.Parameters.AddWithValue("$err", (object?)error ?? DBNull.Value);
            rCmd.Parameters.AddWithValue("$now", now);
            rCmd.Parameters.AddWithValue("$rid", runId);
            rCmd.ExecuteNonQuery();
        }
        PruneRunHistory(conn, tx, automationId);
        using (var aCmd = conn.CreateCommand())
        {
            aCmd.Transaction = tx;
            aCmd.CommandText = "UPDATE automations SET running=0, claimed_at=NULL, dispatch_status='idle', last_error=$err, updated_at=$now WHERE automation_id=$id;";
            aCmd.Parameters.AddWithValue("$err", (object?)error ?? DBNull.Value);
            aCmd.Parameters.AddWithValue("$now", now);
            aCmd.Parameters.AddWithValue("$id", automationId);
            aCmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void AbandonRun(ClaimedAutomationRun run, string error)
    {
        long now = HostDatabase.NowMs();
        long? retryAt = null;
        if (run.Trigger == "schedule")
        {
            int shift = Math.Clamp(run.Attempts - 1, 0, 5);
            long backoffMs = Math.Min(15 * 60 * 1000L, 30_000L << shift);
            retryAt = now + backoffMs;
        }

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var rCmd = conn.CreateCommand())
        {
            rCmd.Transaction = tx;
            rCmd.CommandText = "UPDATE automation_runs SET dispatch_status='failed_to_dispatch', outcome='failed', error=$err, updated_at=$now WHERE run_id=$rid;";
            rCmd.Parameters.AddWithValue("$err", error);
            rCmd.Parameters.AddWithValue("$now", now);
            rCmd.Parameters.AddWithValue("$rid", run.RunId);
            rCmd.ExecuteNonQuery();
        }
        using (var aCmd = conn.CreateCommand())
        {
            aCmd.Transaction = tx;
            aCmd.CommandText = "UPDATE automations SET running=0, claimed_at=NULL, dispatch_status='failed_to_dispatch', retry_at=$ra, last_error=$err, updated_at=$now WHERE automation_id=$id;";
            aCmd.Parameters.AddWithValue("$ra", (object?)retryAt ?? DBNull.Value);
            aCmd.Parameters.AddWithValue("$err", error);
            aCmd.Parameters.AddWithValue("$now", now);
            aCmd.Parameters.AddWithValue("$id", run.AutomationId);
            aCmd.ExecuteNonQuery();
        }
        PruneRunHistory(conn, tx, run.AutomationId);
        tx.Commit();
    }

    /// <summary>
    /// Marks a run failed and releases the claim. Called when an unattended run cannot proceed
    /// (e.g. it hit an interactive prompt no human can answer).
    /// </summary>
    public void FailRun(string automationId, string runId, string error) =>
        CompleteRun(automationId, runId, "failed", error);

    /// <summary>
    /// Deletes everything but the newest <see cref="MaxRetainedRuns"/> history rows for one
    /// automation, so <c>tasks-index.sqlite</c> cannot grow without bound under a frequent schedule.
    /// </summary>
    private static void PruneRunHistory(SqliteConnection conn, SqliteTransaction tx, string automationId)
    {
        using var prune = conn.CreateCommand();
        prune.Transaction = tx;
        prune.CommandText = """
            DELETE FROM automation_runs
            WHERE automation_id = $id
              AND run_id NOT IN (
                SELECT run_id FROM automation_runs
                WHERE automation_id = $id
                ORDER BY created_at DESC, run_id DESC
                LIMIT $keep
              );
            """;
        prune.Parameters.AddWithValue("$id", automationId);
        prune.Parameters.AddWithValue("$keep", MaxRetainedRuns);
        prune.ExecuteNonQuery();
    }

    // ── Schedule & Cron Evaluation ──────────────────────────────────────────────────────────────

    public static (long? NextRunAt, string LifecycleStatus) ComputeNextRunPlan(
        string cronExpr,
        JsonObject? scheduleRule,
        bool recurring,
        long currentRunCount,
        long? maxRuns,
        long? endAt,
        long afterMs)
    {
        if (!recurring && currentRunCount >= 1)
            return (null, "completed");
        if (maxRuns.HasValue && currentRunCount >= maxRuns.Value)
            return (null, "completed");

        long? next = scheduleRule is not null
            ? EvaluateScheduleRule(scheduleRule, afterMs)
            : EvaluateCron(cronExpr, afterMs);

        if (!next.HasValue)
            return (null, "completed");
        if (endAt.HasValue && next.Value > endAt.Value)
            return (null, "completed");

        return (next.Value, "active");
    }

    public static long? EvaluateScheduleRule(JsonObject rule, long afterMs)
    {
        var unit = V4ProtocolTranslator.FindString(rule, "unit")?.ToLowerInvariant()
            ?? throw AutomationError("automation.invalid-schedule", "Invalid schedule rule: unit is required");
        long rawInterval = CasCommandRunner.TryGetInt64(rule["interval"], out var iv) ? iv : 1;
        long anchorMs = CasCommandRunner.TryGetInt64(rule["anchorAt"], out var a) ? a : afterMs;
        int hour = (int)Math.Clamp(CasCommandRunner.TryGetInt64(rule["hour"], out var h) ? h : 9, 0, 23);
        int minute = (int)Math.Clamp(CasCommandRunner.TryGetInt64(rule["minute"], out var m) ? m : 0, 0, 59);

        var afterLocal = DateTimeOffset.FromUnixTimeMilliseconds(afterMs).ToLocalTime();

        switch (unit)
        {
            case "minute":
            {
                long interval = Math.Clamp(rawInterval, 1, 525_600);
                long stepMs = interval * 60_000L;
                long baseMs = anchorMs > afterMs ? anchorMs : anchorMs + (((afterMs - anchorMs) / stepMs) + 1) * stepMs;
                return baseMs;
            }
            case "hourly":
            {
                long interval = Math.Clamp(rawInterval, 1, 10_000);
                var cand = SafeLocalDateTimeOffset(afterLocal.Year, afterLocal.Month, afterLocal.Day, afterLocal.Hour, minute);
                if (cand <= afterLocal) cand = cand.AddHours(interval);
                return cand.ToUnixTimeMilliseconds();
            }
            case "daily":
            {
                long interval = Math.Clamp(rawInterval, 1, 10_000);
                var cand = SafeLocalDateTimeOffset(afterLocal.Year, afterLocal.Month, afterLocal.Day, hour, minute);
                if (cand <= afterLocal) cand = cand.AddDays(interval);
                return cand.ToUnixTimeMilliseconds();
            }
            case "weekly":
            {
                var weekdays = new HashSet<int>();
                if (rule["weekdays"] is JsonArray wArr)
                {
                    foreach (var n in wArr)
                        if (CasCommandRunner.TryGetInt64(n, out var wd) && wd is >= 0 and <= 6)
                            weekdays.Add((int)wd);
                }
                if (weekdays.Count == 0) weekdays.Add(1);

                for (int d = 0; d <= 14; d++)
                {
                    var day = afterLocal.Date.AddDays(d);
                    if (!weekdays.Contains((int)day.DayOfWeek)) continue;
                    var cand = SafeLocalDateTimeOffset(day.Year, day.Month, day.Day, hour, minute);
                    if (cand > afterLocal) return cand.ToUnixTimeMilliseconds();
                }
                return null;
            }
            case "monthly":
            {
                long interval = Math.Clamp(rawInterval, 1, 10_000);
                int dayOfMonth = (int)Math.Clamp(CasCommandRunner.TryGetInt64(rule["dayOfMonth"], out var dom) ? dom : afterLocal.Day, 1, 31);
                var cur = new DateTime(afterLocal.Year, afterLocal.Month, 1);
                for (int i = 0; i < 24; i++)
                {
                    int actualDay = Math.Min(dayOfMonth, DateTime.DaysInMonth(cur.Year, cur.Month));
                    var cand = SafeLocalDateTimeOffset(cur.Year, cur.Month, actualDay, hour, minute);
                    if (cand > afterLocal) return cand.ToUnixTimeMilliseconds();
                    cur = cur.AddMonths((int)Math.Min(interval, 12));
                }
                return null;
            }
            case "yearly":
            {
                long interval = Math.Clamp(rawInterval, 1, 10_000);
                int month = (int)Math.Clamp(CasCommandRunner.TryGetInt64(rule["month"], out var mo) ? mo : afterLocal.Month, 1, 12);
                int day = (int)Math.Clamp(CasCommandRunner.TryGetInt64(rule["dayOfMonth"], out var d) ? d : afterLocal.Day, 1, 31);
                int year = afterLocal.Year;
                for (int i = 0; i < 5; i++)
                {
                    int actualDay = Math.Min(day, DateTime.DaysInMonth(year, month));
                    var cand = SafeLocalDateTimeOffset(year, month, actualDay, hour, minute);
                    if (cand > afterLocal) return cand.ToUnixTimeMilliseconds();
                    year += (int)Math.Min(interval, 10);
                }
                return null;
            }
            default:
                throw AutomationError("automation.invalid-schedule", $"Invalid schedule rule unit: {unit}");
        }
    }

    public static long? EvaluateCron(string cronExpr, long afterMs)
    {
        var fields = cronExpr.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5)
            throw AutomationError("automation.invalid-schedule", $"Invalid cron expression (expected 5 fields): {cronExpr}");

        var minutes = ParseCronField(fields[0], 0, 59, isDow: false, out _);
        var hours = ParseCronField(fields[1], 0, 23, isDow: false, out _);
        var doms = ParseCronField(fields[2], 1, 31, isDow: false, out bool domWild);
        var months = ParseCronField(fields[3], 1, 12, isDow: false, out _);
        var dows = ParseCronField(fields[4], 0, 7, isDow: true, out bool dowWild);

        var start = DateTimeOffset.FromUnixTimeMilliseconds(afterMs).ToLocalTime();
        var cursor = new DateTime(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0, DateTimeKind.Local).AddMinutes(1);
        var limit = cursor.AddDays(366);
        var zone = TimeZoneInfo.Local;

        while (cursor <= limit)
        {
            // Local wall-clock time that does not exist (DST spring-forward gap): advance minute by
            // minute and skip it. Converting such a DateTime to DateTimeOffset would throw.
            if (zone.IsInvalidTime(cursor))
            {
                cursor = cursor.AddMinutes(1);
                continue;
            }

            if (!months.Contains(cursor.Month))
            {
                cursor = new DateTime(cursor.Year, cursor.Month, 1, 0, 0, 0, DateTimeKind.Local).AddMonths(1);
                continue;
            }

            bool domMatch = doms.Contains(cursor.Day);
            bool dowMatch = dows.Contains((int)cursor.DayOfWeek);
            bool dayMatch = (!domWild && !dowWild) ? (domMatch || dowMatch) : (domMatch && dowMatch);
            if (!dayMatch)
            {
                cursor = new DateTime(cursor.Year, cursor.Month, cursor.Day, 0, 0, 0, DateTimeKind.Local).AddDays(1);
                continue;
            }

            if (!hours.Contains(cursor.Hour))
            {
                cursor = new DateTime(cursor.Year, cursor.Month, cursor.Day, cursor.Hour, 0, 0, DateTimeKind.Local).AddHours(1);
                continue;
            }

            if (minutes.Contains(cursor.Minute))
                return ToLocalUnixMs(cursor);

            cursor = cursor.AddMinutes(1);
        }

        return null;
    }

    /// <summary>
    /// Converts an unambiguous local wall-clock time to epoch milliseconds. Ambiguous times (DST
    /// fall-back) take the standard offset as .NET does; invalid times are never passed in.
    /// </summary>
    private static long ToLocalUnixMs(DateTime local) => new DateTimeOffset(local).ToUnixTimeMilliseconds();

    /// <summary>
    /// Builds a <see cref="DateTimeOffset"/> from local wall-clock components without ever throwing.
    /// A time inside the DST spring-forward gap does not exist locally; it is mapped to the first
    /// instant after the transition instead of raising <see cref="ArgumentException"/>.
    /// </summary>
    internal static DateTimeOffset SafeLocalDateTimeOffset(int year, int month, int day, int hour, int minute)
    {
        var local = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Local);
        var zone = TimeZoneInfo.Local;
        if (zone.IsInvalidTime(local))
        {
            // Walk forward one minute at a time until wall time exists again (gaps are ≤ 2h; we
            // bound the walk so a pathological zone can never spin).
            for (int i = 0; i < 240; i++)
            {
                local = local.AddMinutes(1);
                if (!zone.IsInvalidTime(local))
                    return new DateTimeOffset(local);
            }
            return new DateTimeOffset(local);
        }
        return new DateTimeOffset(local);
    }

    private static HashSet<int> ParseCronField(string field, int min, int max, bool isDow, out bool isWildcard)
    {
        isWildcard = field is "*" or "?";
        var set = new HashSet<int>();
        foreach (var rawPart in field.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var slashParts = rawPart.Split('/');
            if (slashParts.Length > 2)
                throw AutomationError("automation.invalid-schedule", $"Invalid cron field: {field}");

            int step = 1;
            if (slashParts.Length == 2)
            {
                if (!int.TryParse(slashParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out step) || step <= 0)
                    throw AutomationError("automation.invalid-schedule", $"Invalid cron step: {field}");
            }

            int lo, hi;
            var rangeExpr = slashParts[0];
            if (rangeExpr is "*" or "?")
            {
                lo = min;
                hi = isDow ? 6 : max;
            }
            else if (rangeExpr.Contains('-'))
            {
                var bounds = rangeExpr.Split('-');
                if (bounds.Length != 2 ||
                    !int.TryParse(bounds[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out lo) ||
                    !int.TryParse(bounds[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out hi))
                    throw AutomationError("automation.invalid-schedule", $"Invalid cron range: {field}");
            }
            else
            {
                if (!int.TryParse(rangeExpr, NumberStyles.Integer, CultureInfo.InvariantCulture, out lo))
                    throw AutomationError("automation.invalid-schedule", $"Invalid cron value: {field}");
                hi = slashParts.Length == 2 ? (isDow ? 6 : max) : lo;
            }

            if (lo < min || hi > max || lo > hi)
                throw AutomationError("automation.invalid-schedule", $"Cron value out of range [{min}..{max}]: {field}");

            for (int v = lo; v <= hi; v += step)
            {
                set.Add(isDow && v == 7 ? 0 : v);
            }
        }

        if (set.Count == 0)
            throw AutomationError("automation.invalid-schedule", $"Empty cron field: {field}");
        return set;
    }

    private static JsonObject ReadAutomation(SqliteDataReader r)
    {
        var obj = new JsonObject
        {
            ["automationId"] = Str(r, "automation_id"),
            ["title"] = Str(r, "title"),
            ["cronExpr"] = Str(r, "cron_expr"),
            ["prompt"] = Str(r, "prompt"),
            ["workspaceKey"] = Str(r, "workspace_key"),
            ["workspacePath"] = Str(r, "workspace_path"),
            ["locationKind"] = OptStr(r, "location_kind") ?? "local",
            ["recurring"] = (OptNum(r, "recurring") ?? 1) != 0,
            ["runCount"] = OptNum(r, "run_count") ?? 0,
            ["enabled"] = (OptNum(r, "enabled") ?? 1) != 0,
            ["lifecycleStatus"] = OptStr(r, "lifecycle_status") ?? "active",
            ["dispatchStatus"] = OptStr(r, "dispatch_status") ?? "idle",
            ["dispatchAttempts"] = OptNum(r, "dispatch_attempts") ?? 0,
            ["createdAt"] = OptNum(r, "created_at") ?? 0,
            ["updatedAt"] = OptNum(r, "updated_at") ?? 0,
        };

        if (OptStr(r, "workspace_identity") is { } wi) obj["workspaceIdentity"] = wi;
        if (OptStr(r, "project_id") is { } pid) obj["projectId"] = pid;
        if (OptStr(r, "host_id") is { } hid) obj["hostId"] = hid;
        if (OptStr(r, "target_task_id") is { } tti) obj["targetTaskId"] = tti;
        if (OptStr(r, "mode") is { } mode) obj["mode"] = mode;
        if (OptStr(r, "last_error") is { } err) obj["lastError"] = err;
        if (OptNum(r, "max_runs") is { } mr) obj["maxRuns"] = mr;
        if (OptNum(r, "end_at") is { } ea) obj["endAt"] = ea;
        if (OptNum(r, "next_run_at") is { } nra) obj["nextRunAt"] = nra;
        if (OptNum(r, "last_run_at") is { } lra) obj["lastRunAt"] = lra;
        if (OptNum(r, "retry_at") is { } ra) obj["retryAt"] = ra;
        if ((OptNum(r, "schedule_edited_by_user") ?? 0) != 0) obj["scheduleEditedByUser"] = true;

        if (OptStr(r, "model_selection") is { } msRaw)
        {
            try { if (JsonNode.Parse(msRaw) is JsonObject ms) obj["modelSelection"] = ms; } catch { }
        }
        if (OptStr(r, "schedule_rule") is { } srRaw)
        {
            try { if (JsonNode.Parse(srRaw) is JsonObject sr) obj["scheduleRule"] = sr; } catch { }
        }
        if (OptStr(r, "additional_directories") is { } adRaw)
        {
            try { if (JsonNode.Parse(adRaw) is JsonArray ad) obj["additionalDirectories"] = ad; } catch { }
        }

        return obj;
    }

    private static JsonObject ReadRun(SqliteDataReader r)
    {
        var obj = new JsonObject
        {
            ["runId"] = Str(r, "run_id"),
            ["automationId"] = Str(r, "automation_id"),
            ["workspaceKey"] = Str(r, "workspace_key"),
            ["trigger"] = OptStr(r, "trigger") ?? "schedule",
            ["dispatchStatus"] = OptStr(r, "dispatch_status") ?? "claimed",
            ["attempts"] = OptNum(r, "attempts") ?? 0,
            ["createdAt"] = OptNum(r, "created_at") ?? 0,
            ["updatedAt"] = OptNum(r, "updated_at") ?? 0,
        };
        if (OptNum(r, "scheduled_at") is { } sa) obj["scheduledAt"] = sa;
        if (OptStr(r, "outcome") is { } o) obj["outcome"] = o;
        if (OptStr(r, "session_id") is { } sid) obj["sessionId"] = sid;
        if (OptStr(r, "error") is { } err) obj["error"] = err;
        if (OptStr(r, "model_selection") is { } msRaw)
        {
            try { if (JsonNode.Parse(msRaw) is JsonObject ms) obj["modelSelection"] = ms; } catch { }
        }
        return obj;
    }

    private static string Str(SqliteDataReader r, string col) => OptStr(r, col) ?? string.Empty;

    private static string? OptStr(SqliteDataReader r, string col)
    {
        try
        {
            int ord = r.GetOrdinal(col);
            if (r.IsDBNull(ord)) return null;
            var s = r.GetString(ord);
            return string.IsNullOrEmpty(s) ? null : s;
        }
        catch { return null; }
    }

    private static long? OptNum(SqliteDataReader r, string col)
    {
        try
        {
            int ord = r.GetOrdinal(col);
            return r.IsDBNull(ord) ? null : r.GetInt64(ord);
        }
        catch { return null; }
    }

    private static JsonObject? ParseObject(JsonElement? p, string key) =>
        p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
        p.Value.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(prop.GetRawText()) as JsonObject
            : null;

    private static JsonArray? ParseArray(JsonElement? p, string key) =>
        p.HasValue && p.Value.ValueKind == JsonValueKind.Object &&
        p.Value.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Array
            ? JsonNode.Parse(prop.GetRawText()) as JsonArray
            : null;

    /// <summary>Monotonic, unique run id: a hex tick prefix makes same-millisecond ordering stable.</summary>
    private static string NewRunId() =>
        $"run_{DateTime.UtcNow.Ticks:x16}_{Guid.NewGuid():N}";

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static HostRpcException AutomationError(string subCode, string message) =>
        new(HostErrorCodes.AutomationError, message, subCode, retryable: false);
}
