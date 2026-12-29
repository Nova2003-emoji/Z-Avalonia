using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ZCode.Host.Host;

namespace ZCode.Host.Storage;

public sealed record ProjectRootRecord(string RootPath, long Position, bool IsPrimary);

public sealed record ProjectRecord(
    string Id,
    string HostId,
    string Name,
    bool NameOverridden,
    long Position,
    bool Pinned,
    bool Deleted,
    long CreatedAt,
    long UpdatedAt,
    IReadOnlyList<ProjectRootRecord> Roots,
    string PrimaryRootStatus,
    string? Icon = null);

public sealed record TaskMetaRecord(
    string TaskId,
    string Title,
    string WorkspacePath,
    string? WorkspaceIdentity,
    string Status,
    string? Provider,
    string Mode,
    long CreatedAt,
    long UpdatedAt,
    bool Pinned,
    bool Archived,
    bool Deleted,
    string? ProjectId,
    string HostId,
    bool TitleOverridden);

public sealed record TaskRefRecord(string TaskId, string WorkspaceKey, string Cwd);

/// <summary>
/// Pure .NET SQLite host database matching <c>zcode-core/src/hostdb.rs</c> 1:1.
/// Opens <c>&lt;home&gt;/.zcode/v2/tasks-index.sqlite</c> with the exact schema, triggers,
/// column migrations, and query semantics so Rust and C# can read/write the same DB seamlessly.
/// </summary>
public sealed class HostDatabase
{
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS hosts (
          host_id TEXT PRIMARY KEY,
          kind TEXT NOT NULL,
          target_json TEXT,
          membership_id TEXT,
          position INTEGER NOT NULL DEFAULT 0,
          last_connection_status TEXT,
          last_connection_error TEXT,
          last_opened_at INTEGER
        );
        CREATE TABLE IF NOT EXISTS projects (
          project_id TEXT PRIMARY KEY,
          host_id TEXT NOT NULL REFERENCES hosts(host_id),
          name TEXT NOT NULL,
          name_overridden INTEGER NOT NULL DEFAULT 0,
          position INTEGER NOT NULL,
          pinned INTEGER NOT NULL DEFAULT 0,
          pinned_at INTEGER,
          deleted INTEGER NOT NULL DEFAULT 0,
          deleted_at INTEGER,
          created_at INTEGER NOT NULL,
          updated_at INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_projects_host_name
          ON projects(host_id, name) WHERE deleted=0;
        CREATE TABLE IF NOT EXISTS project_roots (
          project_id TEXT NOT NULL REFERENCES projects(project_id) ON DELETE CASCADE,
          root_path TEXT NOT NULL,
          position INTEGER NOT NULL,
          is_primary INTEGER NOT NULL DEFAULT 0,
          PRIMARY KEY(project_id, root_path)
        );
        CREATE TABLE IF NOT EXISTS tasks (
          workspace_key TEXT NOT NULL,
          workspace_path TEXT NOT NULL,
          workspace_identity TEXT,
          task_id TEXT NOT NULL,
          title TEXT NOT NULL DEFAULT '',
          task_status TEXT,
          provider TEXT,
          mode TEXT NOT NULL DEFAULT 'build',
          model TEXT,
          migration_source TEXT,
          forked_from_task_id TEXT,
          created_at INTEGER NOT NULL,
          updated_at INTEGER NOT NULL,
          unread_at INTEGER,
          last_unread_at INTEGER NOT NULL DEFAULT 0,
          pinned INTEGER NOT NULL DEFAULT 0,
          archived INTEGER NOT NULL DEFAULT 0,
          deleted INTEGER NOT NULL DEFAULT 0,
          title_overridden INTEGER NOT NULL DEFAULT 0,
          meta_json TEXT NOT NULL DEFAULT '{}',
          worktree_root TEXT,
          PRIMARY KEY (workspace_key, task_id)
        );
        CREATE INDEX IF NOT EXISTS idx_tasks_workspace_archived_updated
          ON tasks(workspace_key, archived, updated_at DESC) WHERE deleted=0;
        CREATE INDEX IF NOT EXISTS idx_tasks_workspace_pinned_updated
          ON tasks(workspace_key, pinned, updated_at DESC) WHERE deleted=0;
        CREATE TABLE IF NOT EXISTS task_groups (
          group_id TEXT PRIMARY KEY,
          title TEXT NOT NULL,
          color TEXT NOT NULL DEFAULT 'gray',
          created_at INTEGER NOT NULL,
          updated_at INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS task_group_members (
          group_id TEXT NOT NULL,
          workspace_key TEXT NOT NULL,
          workspace_path TEXT NOT NULL,
          workspace_identity TEXT,
          task_id TEXT NOT NULL,
          sort_order INTEGER,
          added_at INTEGER NOT NULL,
          created_at INTEGER NOT NULL,
          updated_at INTEGER NOT NULL,
          PRIMARY KEY (workspace_key, task_id),
          FOREIGN KEY (group_id) REFERENCES task_groups(group_id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS task_group_view_node_orders (
          node_type TEXT NOT NULL,
          node_key TEXT NOT NULL,
          sort_order INTEGER NOT NULL,
          created_at INTEGER NOT NULL,
          updated_at INTEGER NOT NULL,
          PRIMARY KEY (node_type, node_key)
        );
        CREATE TABLE IF NOT EXISTS task_group_admissions (
          workspace_key TEXT NOT NULL,
          task_id TEXT NOT NULL,
          system_kind TEXT,
          user_organized INTEGER NOT NULL DEFAULT 0,
          creation_id TEXT,
          PRIMARY KEY (workspace_key, task_id)
        );
        CREATE TABLE IF NOT EXISTS task_purge (
          workspace_key TEXT NOT NULL,
          task_id TEXT NOT NULL,
          state TEXT NOT NULL CHECK(state IN ('pending','deleted')),
          PRIMARY KEY (workspace_key, task_id)
        );
        CREATE TRIGGER IF NOT EXISTS task_purge_restore_guard BEFORE UPDATE OF archived ON tasks
          WHEN new.archived=0 AND EXISTS(
            SELECT 1 FROM task_purge WHERE workspace_key=new.workspace_key AND task_id=new.task_id
          )
        BEGIN SELECT RAISE(ABORT, 'task.permanent-deletion-pending'); END;
        CREATE TRIGGER IF NOT EXISTS task_purge_insert_guard BEFORE INSERT ON tasks
          WHEN EXISTS(
            SELECT 1 FROM task_purge
            WHERE workspace_key=new.workspace_key AND task_id=new.task_id AND state='deleted'
          )
        BEGIN SELECT RAISE(ABORT, 'task.permanently-deleted'); END;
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
        CREATE INDEX IF NOT EXISTS idx_automations_due
          ON automations (enabled, next_run_at);
        CREATE INDEX IF NOT EXISTS idx_automations_retry
          ON automations (enabled, retry_at);
        CREATE INDEX IF NOT EXISTS idx_automations_workspace
          ON automations (workspace_key);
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
        CREATE INDEX IF NOT EXISTS idx_automation_runs_by_automation
          ON automation_runs (automation_id, created_at DESC);
        """;

    private static readonly (string Table, string Column, string TypeSql)[] ExtraColumns =
    [
        ("tasks", "root_path", "TEXT"),
        ("tasks", "host_id", "TEXT"),
        ("tasks", "project_id", "TEXT"),
        ("tasks", "additional_directories", "TEXT"),
        ("tasks", "searchable_text", "TEXT"),
        ("tasks", "worktree_root", "TEXT"),
        ("projects", "pinned_at", "INTEGER"),
        ("projects", "deleted_at", "INTEGER"),
    ];

    private readonly ZCodePaths _paths;
    private readonly string _connectionString;
    private readonly string? _parentDir;
    private readonly Lock _initGate = new();
    private volatile bool _initialized;

    public HostDatabase(ZCodePaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));

        var dbPath = _paths.TasksIndexDbPath;
        _parentDir = Path.GetDirectoryName(dbPath);
        // Pooling stays off: the desktop host and the tests open/close per operation, and a pool
        // would keep the sqlite file open on Windows (blocking move/delete of the profile dir).
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString();
    }

    public string DbPath => _paths.TasksIndexDbPath;

    public SqliteConnection Open()
    {
        var dbPath = _paths.TasksIndexDbPath;
        EnsureInitialized(dbPath);

        var conn = new SqliteConnection(_connectionString);
        try
        {
            conn.Open();
            // busy_timeout is a per-connection pragma, so it must run on every opened connection.
            ExecuteNonQuery(conn, "PRAGMA busy_timeout = 5000;");
            return conn;
        }
        catch (HostRpcException)
        {
            conn.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            conn.Dispose();
            throw HostRpcException.StorageError($"db.open {dbPath}: {ex.Message}");
        }
    }

    /// <summary>
    /// Create the profile dir, the schema, the column migrations and the local host row exactly once
    /// per process/database file. Re-runs when the file disappeared from disk so a test (or a user
    /// cleaning the profile) that deletes the DB transparently gets a fresh schema.
    /// </summary>
    private void EnsureInitialized(string dbPath)
    {
        if (_initialized && HasUsableFile(dbPath)) return;

        lock (_initGate)
        {
            if (_initialized && HasUsableFile(dbPath)) return;

            if (!string.IsNullOrEmpty(_parentDir))
            {
                try
                {
                    Directory.CreateDirectory(_parentDir);
                }
                catch (Exception ex)
                {
                    throw HostRpcException.StorageError($"db.mkdir: {ex.Message}");
                }
            }

            using var conn = new SqliteConnection(_connectionString);
            try
            {
                conn.Open();
                ExecuteNonQuery(conn, "PRAGMA busy_timeout = 5000;");
                ExecuteNonQuery(conn, SchemaSql);
                EnsureColumns(conn);
                ExecuteNonQuery(conn, "INSERT OR IGNORE INTO hosts(host_id,kind,position) VALUES('local','local',0);");
            }
            catch (HostRpcException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw HostRpcException.StorageError($"db.open {dbPath}: {ex.Message}");
            }

            _initialized = true;
        }
    }

    /// <summary>
    /// A zero-byte file is a truncated/crashed DB, not an initialised one: SQLite would open it as
    /// an empty database with no schema, so the DDL must run again.
    /// </summary>
    private static bool HasUsableFile(string dbPath)
    {
        try
        {
            return File.Exists(dbPath) && new FileInfo(dbPath).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureColumns(SqliteConnection conn)
    {
        var cache = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (table, col, typeSql) in ExtraColumns)
        {
            if (!cache.TryGetValue(table, out var existing))
            {
                existing = GetTableColumns(conn, table);
                cache[table] = existing;
            }

            if (existing.Contains(col)) continue;

            try
            {
                ExecuteNonQuery(conn, $"ALTER TABLE {table} ADD COLUMN {col} {typeSql};");
                existing.Add(col);
            }
            catch
            {
                // Ignore if column was added concurrently.
            }
        }
    }

    internal static HashSet<string> GetTableColumns(SqliteConnection conn, string table)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            cols.Add(reader.GetString(1));
        }
        return cols;
    }

    internal static bool TableExists(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", table);
        return cmd.ExecuteScalar() is not null;
    }

    // ── Projects ────────────────────────────────────────────────────────────────────────────────

    public List<ProjectRecord> ReadProjects(bool includeDeleted)
    {
        using var conn = Open();
        var ids = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = includeDeleted
                ? "SELECT project_id FROM projects ORDER BY position, created_at;"
                : "SELECT project_id FROM projects WHERE deleted=0 ORDER BY position, created_at;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                ids.Add(reader.GetString(0));
        }

        var result = new List<ProjectRecord>(ids.Count);
        foreach (var id in ids)
        {
            var proj = ReadProject(conn, id);
            if (proj is not null)
                result.Add(proj);
        }
        return result;
    }

    public ProjectRecord? GetProject(string projectId)
    {
        using var conn = Open();
        return ReadProject(conn, projectId);
    }

    public string? GetProjectPrimaryRoot(string projectId)
    {
        using var conn = Open();
        var roots = ReadProjectRoots(conn, projectId);
        foreach (var r in roots)
        {
            if (r.IsPrimary) return r.RootPath;
        }
        return roots.Count > 0 ? roots[0].RootPath : null;
    }

    public ProjectRecord SaveProject(JsonElement? req)
    {
        using var conn = Open();
        var now = NowMs();

        string? reqId = GetTrimmedString(req, "id") ?? GetTrimmedString(req, "projectId");
        string? restoreProjectId = GetTrimmedString(req, "restoreProjectId");
        string? existingId = reqId ?? restoreProjectId;

        ProjectRecord? existing = null;
        if (existingId is not null)
        {
            existing = ReadProject(conn, existingId);
            if (existing is null && restoreProjectId is not null && reqId is null)
            {
                throw HostRpcException.InvalidParams($"project.not-found: {restoreProjectId}");
            }
        }

        bool hasRootsKey = req is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("roots", out _);
        List<string> roots = [];
        if (hasRootsKey)
        {
            var rootsElem = req!.Value.GetProperty("roots");
            if (rootsElem.ValueKind == JsonValueKind.Array)
            {
                var seen = new HashSet<string>(
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (var item in rootsElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var normalized = NormalizeRootInput(item.GetString());
                    if (string.IsNullOrEmpty(normalized)) continue;
                    if (seen.Add(normalized))
                        roots.Add(normalized);
                }
            }

            if (roots.Count == 0)
                throw HostRpcException.InvalidParams("project.directory-required");
        }
        else if (existing is not null)
        {
            roots = existing.Roots.Select(r => r.RootPath).ToList();
        }

        if (roots.Count == 0)
            throw HostRpcException.InvalidParams("project.directory-required");

        foreach (var r in roots)
        {
            if (!Directory.Exists(r))
                throw HostRpcException.InvalidParams($"project.directory-required: {r}");
        }

        bool reuseExistingRoot = GetBool(req, "reuseExistingRoot") ?? false;
        if (reuseExistingRoot)
        {
            using var reuseCmd = conn.CreateCommand();
            reuseCmd.CommandText = """
                SELECT p.project_id
                FROM projects p
                JOIN project_roots r USING(project_id)
                WHERE p.host_id='local' AND p.deleted=0 AND r.root_path=$root
                ORDER BY r.is_primary DESC, p.position
                LIMIT 1;
                """;
            reuseCmd.Parameters.AddWithValue("$root", roots[0]);
            if (reuseCmd.ExecuteScalar() is string matchedId)
            {
                var matched = ReadProject(conn, matchedId);
                if (matched is not null) return matched;
            }
        }

        string projectId = existing?.Id ?? existingId ?? $"local-{now}-{Environment.ProcessId}";
        string? reqName = GetTrimmedString(req, "name");
        string? defaultName = GetTrimmedString(req, "defaultName");
        bool nameOverridden = reqName is not null || (existing?.NameOverridden ?? false);

        string wantedName = reqName
            ?? existing?.Name
            ?? defaultName
            ?? Path.GetFileName(roots[0].TrimEnd('/', '\\'))
            ?? roots[0];
        if (string.IsNullOrWhiteSpace(wantedName))
            wantedName = roots[0];

        string finalName = ResolveUniqueProjectName(conn, projectId, wantedName, now);

        string? reqPrimary = NormalizeRootInput(GetTrimmedString(req, "primaryRoot"));
        string? existingPrimary = existing?.Roots.FirstOrDefault(r => r.IsPrimary)?.RootPath;
        string primaryRoot = (reqPrimary is not null && roots.Contains(reqPrimary, StringComparer.Ordinal))
            ? reqPrimary
            : (existingPrimary is not null && roots.Contains(existingPrimary, StringComparer.Ordinal))
                ? existingPrimary
                : roots[0];

        bool? reqPinned = GetBool(req, "pinned");

        using var tx = conn.BeginTransaction();
        if (existing is not null)
        {
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE projects
                SET name=$name, name_overridden=$overridden,
                    pinned=COALESCE($pinned, pinned),
                    deleted=0, deleted_at=NULL, updated_at=$now
                WHERE project_id=$id;
                """;
            upd.Parameters.AddWithValue("$name", finalName);
            upd.Parameters.AddWithValue("$overridden", nameOverridden ? 1 : 0);
            upd.Parameters.AddWithValue("$pinned", reqPinned.HasValue ? (reqPinned.Value ? 1 : 0) : DBNull.Value);
            upd.Parameters.AddWithValue("$now", now);
            upd.Parameters.AddWithValue("$id", projectId);
            upd.ExecuteNonQuery();

            using var delRoots = conn.CreateCommand();
            delRoots.Transaction = tx;
            delRoots.CommandText = "DELETE FROM project_roots WHERE project_id=$id;";
            delRoots.Parameters.AddWithValue("$id", projectId);
            delRoots.ExecuteNonQuery();
        }
        else
        {
            long nextPos;
            using (var posCmd = conn.CreateCommand())
            {
                posCmd.Transaction = tx;
                posCmd.CommandText = "SELECT COALESCE(MAX(position), -1) + 1 FROM projects WHERE host_id='local';";
                nextPos = Convert.ToInt64(posCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO projects(project_id, host_id, name, name_overridden, position, pinned, deleted, created_at, updated_at)
                VALUES($id, 'local', $name, $overridden, $pos, $pinned, 0, $now, $now);
                """;
            ins.Parameters.AddWithValue("$id", projectId);
            ins.Parameters.AddWithValue("$name", finalName);
            ins.Parameters.AddWithValue("$overridden", nameOverridden ? 1 : 0);
            ins.Parameters.AddWithValue("$pos", nextPos);
            ins.Parameters.AddWithValue("$pinned", (reqPinned ?? false) ? 1 : 0);
            ins.Parameters.AddWithValue("$now", now);
            ins.ExecuteNonQuery();
        }

        for (int i = 0; i < roots.Count; i++)
        {
            using var insRoot = conn.CreateCommand();
            insRoot.Transaction = tx;
            insRoot.CommandText = """
                INSERT OR REPLACE INTO project_roots(project_id, root_path, position, is_primary)
                VALUES($id, $root, $pos, $primary);
                """;
            insRoot.Parameters.AddWithValue("$id", projectId);
            insRoot.Parameters.AddWithValue("$root", roots[i]);
            insRoot.Parameters.AddWithValue("$pos", i);
            insRoot.Parameters.AddWithValue("$primary", string.Equals(roots[i], primaryRoot, StringComparison.Ordinal) ? 1 : 0);
            insRoot.ExecuteNonQuery();
        }

        tx.Commit();
        return ReadProject(conn, projectId)
            ?? throw HostRpcException.StorageError($"project.not-found: {projectId}");
    }

    public void DeleteProject(string projectId)
    {
        using var conn = Open();
        var now = NowMs();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE projects SET deleted=1, deleted_at=$now, updated_at=$now WHERE project_id=$id;";
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$id", projectId);
        int affected = cmd.ExecuteNonQuery();
        if (affected == 0 && !projectId.StartsWith("host-local-", StringComparison.Ordinal))
        {
            throw HostRpcException.StorageError($"project.not-found: {projectId}");
        }
    }

    public ProjectRecord RestoreProject(string projectId)
    {
        using var conn = Open();
        var now = NowMs();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE projects SET deleted=0, deleted_at=NULL, updated_at=$now WHERE project_id=$id;";
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$id", projectId);
        int affected = cmd.ExecuteNonQuery();
        if (affected == 0)
        {
            throw HostRpcException.StorageError($"project.not-found: {projectId}");
        }
        return ReadProject(conn, projectId)
            ?? throw HostRpcException.StorageError($"project.not-found: {projectId}");
    }

    public List<ProjectRecord> ReorderProjects(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0)
            return ReadProjects(includeDeleted: false);

        using var conn = Open();
        var now = NowMs();
        using var tx = conn.BeginTransaction();
        for (int i = 0; i < ids.Count; i++)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE projects SET position=$pos, updated_at=$now WHERE project_id=$id;";
            cmd.Parameters.AddWithValue("$pos", i);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$id", ids[i]);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return ReadProjects(includeDeleted: false);
    }

    // ── Tasks ───────────────────────────────────────────────────────────────────────────────────

    public List<TaskMetaRecord> ReadTasks(bool includeDeleted)
    {
        using var conn = Open();
        var tasks = new List<TaskMetaRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = includeDeleted
            ? """
              SELECT task_id, title, workspace_path, workspace_identity, task_status, provider,
                     mode, created_at, updated_at, pinned, archived, deleted, project_id, host_id,
                     title_overridden
              FROM tasks
              ORDER BY updated_at DESC;
              """
            : """
              SELECT task_id, title, workspace_path, workspace_identity, task_status, provider,
                     mode, created_at, updated_at, pinned, archived, deleted, project_id, host_id,
                     title_overridden
              FROM tasks
              WHERE deleted=0
              ORDER BY updated_at DESC;
              """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            tasks.Add(ReadTaskRow(reader));
        }
        return tasks;
    }

    public TaskMetaRecord? GetTaskMeta(string taskId)
    {
        using var conn = Open();
        return ReadTaskMeta(conn, taskId);
    }

    public TaskMetaRecord UpsertTask(JsonElement? req)
    {
        using var conn = Open();
        var taskId = EnsureTaskRow(conn, req);
        return ReadTaskMeta(conn, taskId)
            ?? throw HostRpcException.InvalidParams($"task.not-found: {taskId}");
    }

    public TaskMetaRecord MoveTask(JsonElement? req)
    {
        using var conn = Open();
        JsonElement? taskObj = req;
        if (req is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty("task", out var nested)
            && nested.ValueKind == JsonValueKind.Object)
        {
            taskObj = nested;
        }

        var taskId = EnsureTaskRow(conn, taskObj);
        var projectId = GetTrimmedString(req, "projectId");
        if (projectId is not null)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE tasks SET project_id=$pid, updated_at=$now WHERE task_id=$id;";
            cmd.Parameters.AddWithValue("$pid", projectId);
            cmd.Parameters.AddWithValue("$now", NowMs());
            cmd.Parameters.AddWithValue("$id", taskId);
            cmd.ExecuteNonQuery();
        }

        return ReadTaskMeta(conn, taskId)
            ?? throw HostRpcException.InvalidParams($"task.not-found: {taskId}");
    }

    public TaskMetaRecord MutateTask(string mutation, JsonElement? req)
    {
        using var conn = Open();
        var taskId = EnsureTaskRow(conn, req);
        var now = NowMs();

        // Opportunistically adopt title when row has placeholder title.
        var reqTitle = GetTrimmedString(req, "title");
        if (reqTitle is not null && !string.Equals(mutation, "renameTask", StringComparison.Ordinal))
        {
            using var adopt = conn.CreateCommand();
            adopt.CommandText = """
                UPDATE tasks
                SET title=$title
                WHERE task_id=$id AND title_overridden=0 AND (title='' OR title=task_id);
                """;
            adopt.Parameters.AddWithValue("$title", reqTitle);
            adopt.Parameters.AddWithValue("$id", taskId);
            adopt.ExecuteNonQuery();
        }

        using var cmd = conn.CreateCommand();
        cmd.Parameters.AddWithValue("$id", taskId);
        cmd.Parameters.AddWithValue("$now", now);

        switch (mutation)
        {
            case "renameTask":
                if (reqTitle is null)
                    throw HostRpcException.InvalidParams("title is required");
                cmd.CommandText = "UPDATE tasks SET title=$title, title_overridden=1, updated_at=$now WHERE task_id=$id;";
                cmd.Parameters.AddWithValue("$title", reqTitle);
                break;

            case "setTaskPinned":
                bool pinned = GetBool(req, "pinned") ?? false;
                cmd.CommandText = "UPDATE tasks SET pinned=$pinned, updated_at=$now WHERE task_id=$id;";
                cmd.Parameters.AddWithValue("$pinned", pinned ? 1 : 0);
                break;

            case "archiveTask":
                cmd.CommandText = "UPDATE tasks SET archived=1, updated_at=$now WHERE task_id=$id;";
                break;

            case "unarchiveTask":
                cmd.CommandText = "UPDATE tasks SET archived=0, updated_at=$now WHERE task_id=$id;";
                break;

            case "deleteTask":
                cmd.CommandText = "UPDATE tasks SET deleted=1, updated_at=$now WHERE task_id=$id;";
                break;

            case "setTaskUnread":
                bool unread = GetBool(req, "unread") ?? false;
                cmd.CommandText = "UPDATE tasks SET unread_at=$unreadAt, last_unread_at=$lastUnreadAt, updated_at=$now WHERE task_id=$id;";
                cmd.Parameters.AddWithValue("$unreadAt", unread ? now : DBNull.Value);
                cmd.Parameters.AddWithValue("$lastUnreadAt", unread ? now : 0L);
                break;

            default:
                throw HostRpcException.InvalidParams($"task.unsupported-mutation: {mutation}");
        }

        cmd.ExecuteNonQuery();
        return ReadTaskMeta(conn, taskId)
            ?? throw HostRpcException.InvalidParams($"task.not-found: {taskId}");
    }

    public List<TaskRefRecord> ProjectTaskRefs(string projectId)
    {
        using var conn = Open();
        var list = new List<TaskRefRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT task_id, workspace_key, coalesce(root_path, workspace_path)
            FROM tasks
            WHERE project_id=$pid AND coalesce(host_id,'local')='local'
            ORDER BY task_id;
            """;
        cmd.Parameters.AddWithValue("$pid", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new TaskRefRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        return list;
    }

    public void PurgeTasks(IReadOnlyList<TaskRefRecord> refs)
    {
        if (refs.Count == 0) return;
        using var conn = Open();
        bool hasMembers = TableExists(conn, "task_group_members");
        bool hasAdmissions = TableExists(conn, "task_group_admissions");
        using var tx = conn.BeginTransaction();
        foreach (var r in refs)
        {
            using (var p = conn.CreateCommand())
            {
                p.Transaction = tx;
                p.CommandText = "INSERT OR REPLACE INTO task_purge(workspace_key, task_id, state) VALUES($wk, $tid, 'deleted');";
                p.Parameters.AddWithValue("$wk", r.WorkspaceKey);
                p.Parameters.AddWithValue("$tid", r.TaskId);
                p.ExecuteNonQuery();
            }
            using (var d = conn.CreateCommand())
            {
                d.Transaction = tx;
                d.CommandText = "DELETE FROM tasks WHERE workspace_key=$wk AND task_id=$tid;";
                d.Parameters.AddWithValue("$wk", r.WorkspaceKey);
                d.Parameters.AddWithValue("$tid", r.TaskId);
                d.ExecuteNonQuery();
            }
            if (hasMembers)
            {
                using var dm = conn.CreateCommand();
                dm.Transaction = tx;
                dm.CommandText = "DELETE FROM task_group_members WHERE workspace_key=$wk AND task_id=$tid;";
                dm.Parameters.AddWithValue("$wk", r.WorkspaceKey);
                dm.Parameters.AddWithValue("$tid", r.TaskId);
                dm.ExecuteNonQuery();
            }
            if (hasAdmissions)
            {
                using var da = conn.CreateCommand();
                da.Transaction = tx;
                da.CommandText = "DELETE FROM task_group_admissions WHERE workspace_key=$wk AND task_id=$tid;";
                da.Parameters.AddWithValue("$wk", r.WorkspaceKey);
                da.Parameters.AddWithValue("$tid", r.TaskId);
                da.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    public void MarkTasksDeleted(IReadOnlyList<TaskRefRecord> refs)
    {
        if (refs.Count == 0) return;
        using var conn = Open();
        var cols = GetTableColumns(conn, "tasks");
        bool hasCliDeleted = cols.Contains("cli_deleted");
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var tx = conn.BeginTransaction();
        foreach (var r in refs)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = hasCliDeleted
                ? "UPDATE tasks SET deleted=1, cli_deleted=1, updated_at=$now WHERE workspace_key=$wk AND task_id=$tid;"
                : "UPDATE tasks SET deleted=1, updated_at=$now WHERE workspace_key=$wk AND task_id=$tid;";
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$wk", r.WorkspaceKey);
            cmd.Parameters.AddWithValue("$tid", r.TaskId);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public bool PurgeProjectIfUnreferenced(string projectId)
    {
        using var conn = Open();
        long refs = 0;
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT COUNT(1) FROM tasks WHERE project_id=$pid;";
            c.Parameters.AddWithValue("$pid", projectId);
            refs += Convert.ToInt64(c.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        if (TableExists(conn, "automations"))
        {
            using var c = conn.CreateCommand();
            c.CommandText = "SELECT COUNT(1) FROM automations WHERE project_id=$pid;";
            c.Parameters.AddWithValue("$pid", projectId);
            refs += Convert.ToInt64(c.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        if (TableExists(conn, "off_peak_tasks"))
        {
            using var c = conn.CreateCommand();
            c.CommandText = "SELECT COUNT(1) FROM off_peak_tasks WHERE project_id=$pid;";
            c.Parameters.AddWithValue("$pid", projectId);
            refs += Convert.ToInt64(c.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        if (refs > 0)
            return false;

        using var tx = conn.BeginTransaction();
        using (var dRoots = conn.CreateCommand())
        {
            dRoots.Transaction = tx;
            dRoots.CommandText = "DELETE FROM project_roots WHERE project_id=$pid;";
            dRoots.Parameters.AddWithValue("$pid", projectId);
            dRoots.ExecuteNonQuery();
        }
        int deleted;
        using (var dProj = conn.CreateCommand())
        {
            dProj.Transaction = tx;
            dProj.CommandText = "DELETE FROM projects WHERE project_id=$pid AND deleted=1;";
            dProj.Parameters.AddWithValue("$pid", projectId);
            deleted = dProj.ExecuteNonQuery();
        }
        tx.Commit();
        return deleted > 0;
    }

    // ── JSON Serialization Helpers (AOT-safe, zero reflection) ──────────────────────────────────

    public static void WriteProjectJson(Utf8JsonWriter w, ProjectRecord p)
    {
        w.WriteStartObject();
        w.WriteString("id", p.Id);
        w.WriteString("hostId", p.HostId);
        w.WriteString("name", p.Name);
        w.WriteBoolean("nameOverridden", p.NameOverridden);
        w.WriteNumber("position", p.Position);
        w.WriteBoolean("pinned", p.Pinned);
        w.WriteBoolean("deleted", p.Deleted);
        w.WriteNumber("createdAt", p.CreatedAt);
        w.WriteNumber("updatedAt", p.UpdatedAt);
        w.WritePropertyName("roots");
        w.WriteStartArray();
        string primaryRoot = string.Empty;
        foreach (var r in p.Roots)
        {
            if (r.IsPrimary || primaryRoot.Length == 0)
                primaryRoot = r.RootPath;
            w.WriteStartObject();
            w.WriteString("rootPath", r.RootPath);
            w.WriteNumber("position", r.Position);
            w.WriteBoolean("isPrimary", r.IsPrimary);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteString("primaryRoot", primaryRoot);
        w.WriteString("primaryRootStatus", p.PrimaryRootStatus);
        if (p.Icon is not null)
            w.WriteString("icon", p.Icon);
        w.WriteEndObject();
    }

    public static void WriteTaskMetaJson(Utf8JsonWriter w, TaskMetaRecord t)
    {
        w.WriteStartObject();
        w.WriteString("taskId", t.TaskId);
        w.WriteString("title", t.Title);
        w.WriteString("workspacePath", t.WorkspacePath);
        if (t.WorkspaceIdentity is not null)
            w.WriteString("workspaceIdentity", t.WorkspaceIdentity);
        else
            w.WriteNull("workspaceIdentity");
        w.WriteString("status", t.Status);
        w.WriteString("phase", t.Status);
        if (t.Provider is not null)
            w.WriteString("provider", t.Provider);
        else
            w.WriteNull("provider");
        w.WriteString("mode", t.Mode);
        w.WriteNumber("createdAt", t.CreatedAt);
        w.WriteNumber("updatedAt", t.UpdatedAt);
        w.WriteBoolean("pinned", t.Pinned);
        w.WriteBoolean("archived", t.Archived);
        w.WriteBoolean("deleted", t.Deleted);
        if (t.ProjectId is not null)
            w.WriteString("projectId", t.ProjectId);
        else
            w.WriteNull("projectId");
        w.WriteString("hostId", t.HostId);
        w.WriteString("traceId", t.TaskId);
        w.WriteBoolean("titleOverridden", false);
        w.WriteEndObject();
    }

    // ── Internal SQL helpers ────────────────────────────────────────────────────────────────────

    private static ProjectRecord? ReadProject(SqliteConnection conn, string projectId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT project_id, host_id, name, name_overridden, position, pinned, deleted, created_at, updated_at
            FROM projects
            WHERE project_id=$id;
            """;
        cmd.Parameters.AddWithValue("$id", projectId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        var id = reader.GetString(0);
        var hostId = reader.GetString(1);
        var name = reader.GetString(2);
        var nameOverridden = reader.GetInt64(3) != 0;
        var position = reader.GetInt64(4);
        var pinned = reader.GetInt64(5) != 0;
        var deleted = reader.GetInt64(6) != 0;
        var createdAt = reader.GetInt64(7);
        var updatedAt = reader.GetInt64(8);
        reader.Close();

        var roots = ReadProjectRoots(conn, id);
        bool anyAvailable = roots.Any(r => Directory.Exists(r.RootPath));
        return new ProjectRecord(
            id, hostId, name, nameOverridden, position, pinned, deleted,
            createdAt, updatedAt, roots, anyAvailable ? "available" : "missing");
    }

    private static List<ProjectRootRecord> ReadProjectRoots(SqliteConnection conn, string projectId)
    {
        var list = new List<ProjectRootRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT root_path, position, is_primary
            FROM project_roots
            WHERE project_id=$id
            ORDER BY position, root_path;
            """;
        cmd.Parameters.AddWithValue("$id", projectId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ProjectRootRecord(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt64(2) != 0));
        }
        return list;
    }

    private static string ResolveUniqueProjectName(SqliteConnection conn, string selfId, string wanted, long nowMs)
    {
        bool IsTaken(string candidate)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT 1 FROM projects
                WHERE host_id='local' AND deleted=0 AND name=$name AND project_id<>$self
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$name", candidate);
            cmd.Parameters.AddWithValue("$self", selfId);
            return cmd.ExecuteScalar() is not null;
        }

        if (!IsTaken(wanted)) return wanted;
        for (int i = 2; i < 1000; i++)
        {
            var candidate = $"{wanted} ({i})";
            if (!IsTaken(candidate)) return candidate;
        }
        return $"{wanted}-{nowMs}";
    }

    private static string EnsureTaskRow(SqliteConnection conn, JsonElement? req)
    {
        var taskId = GetTrimmedString(req, "taskId") ?? GetTrimmedString(req, "id");
        if (taskId is null)
            throw HostRpcException.InvalidParams("taskId is required");

        if (ReadTaskMeta(conn, taskId) is not null)
            return taskId;

        var now = NowMs();
        var workspacePath = GetTrimmedString(req, "workspacePath") ?? string.Empty;
        var workspaceIdentity = GetTrimmedString(req, "workspaceIdentity");
        var workspaceKey = workspaceIdentity ?? workspacePath;
        var title = GetTrimmedString(req, "title") ?? taskId;
        var mode = GetTrimmedString(req, "mode") ?? "build";
        var createdAt = GetInt64(req, "createdAt") ?? now;
        var worktreeRoot = GetTrimmedString(req, "worktreeRoot");
        var rootPath = GetTrimmedString(req, "cwd") ?? worktreeRoot;
        var projectId = GetTrimmedString(req, "projectId");

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO tasks(
              workspace_key, workspace_path, workspace_identity, task_id, title,
              task_status, provider, mode, created_at, updated_at,
              pinned, archived, deleted, title_overridden, meta_json,
              worktree_root, root_path, host_id, project_id)
            VALUES(
              $wk, $wp, $wi, $tid, $title,
              'idle', NULL, $mode, $created, $now,
              0, 0, 0, 0, '{}',
              $wt, $rp, 'local', $pid);
            """;
        cmd.Parameters.AddWithValue("$wk", workspaceKey);
        cmd.Parameters.AddWithValue("$wp", workspacePath);
        cmd.Parameters.AddWithValue("$wi", (object?)workspaceIdentity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tid", taskId);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$mode", mode);
        cmd.Parameters.AddWithValue("$created", createdAt);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$wt", (object?)worktreeRoot ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rp", (object?)rootPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pid", (object?)projectId ?? DBNull.Value);
        cmd.ExecuteNonQuery();

        return taskId;
    }

    private static TaskMetaRecord? ReadTaskMeta(SqliteConnection conn, string taskId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT task_id, title, workspace_path, workspace_identity, task_status, provider,
                   mode, created_at, updated_at, pinned, archived, deleted, project_id, host_id,
                   title_overridden
            FROM tasks
            WHERE task_id=$id
            ORDER BY updated_at DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", taskId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadTaskRow(reader) : null;
    }

    private static TaskMetaRecord ReadTaskRow(SqliteDataReader reader) => new(
        TaskId: reader.GetString(0),
        Title: reader.GetString(1),
        WorkspacePath: reader.GetString(2),
        WorkspaceIdentity: reader.IsDBNull(3) ? null : reader.GetString(3),
        Status: reader.IsDBNull(4) || string.IsNullOrEmpty(reader.GetString(4)) ? "idle" : reader.GetString(4),
        Provider: reader.IsDBNull(5) ? null : reader.GetString(5),
        Mode: reader.IsDBNull(6) || string.IsNullOrEmpty(reader.GetString(6)) ? "build" : reader.GetString(6),
        CreatedAt: reader.GetInt64(7),
        UpdatedAt: reader.GetInt64(8),
        Pinned: reader.GetInt64(9) != 0,
        Archived: reader.GetInt64(10) != 0,
        Deleted: reader.GetInt64(11) != 0,
        ProjectId: reader.IsDBNull(12) ? null : reader.GetString(12),
        HostId: reader.IsDBNull(13) || string.IsNullOrEmpty(reader.GetString(13)) ? "local" : reader.GetString(13),
        TitleOverridden: reader.GetInt64(14) != 0);

    private static string? NormalizeRootInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        while (s.Length > 1 && (s.EndsWith('/') || s.EndsWith('\\')))
        {
            if (s.Length == 3 && char.IsAsciiLetter(s[0]) && s[1] == ':')
                break;
            s = s[..^1];
        }
        return s;
    }

    internal static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    internal static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    internal static string? GetTrimmedString(JsonElement? obj, string prop)
    {
        if (obj is not { ValueKind: JsonValueKind.Object } o) return null;
        if (!o.TryGetProperty(prop, out var val) || val.ValueKind != JsonValueKind.String) return null;
        var s = val.GetString()?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    internal static bool? GetBool(JsonElement? obj, string prop)
    {
        if (obj is not { ValueKind: JsonValueKind.Object } o) return null;
        if (!o.TryGetProperty(prop, out var val)) return null;
        return val.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    internal static long? GetInt64(JsonElement? obj, string prop)
    {
        if (obj is not { ValueKind: JsonValueKind.Object } o) return null;
        if (!o.TryGetProperty(prop, out var val) || val.ValueKind != JsonValueKind.Number) return null;
        return val.TryGetInt64(out var n) ? n : null;
    }
}
